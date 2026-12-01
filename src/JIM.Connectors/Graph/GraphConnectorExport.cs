// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using JIM.Connectors.Resources;
using JIM.Models.Localisation;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using JIM.Utilities;
using Serilog;

namespace JIM.Connectors.Graph;

/// <summary>
/// Writes Pending Exports to Microsoft Entra ID through <c>$batch</c>, twenty requests a call. Each Pending Export's
/// create, update or delete goes in the first round; what can only follow it (a new user's manager, members beyond the
/// twenty a create carries, removals) goes in later rounds, batched across every Pending Export alike.
/// </summary>
/// <remarks>
/// <para>
/// JIM records one result per Pending Export and sends a failed one again whole, so every step is safe to send again: a
/// member already present counts as added, and a member, manager or object already gone counts as removed or deleted.
/// </para>
/// <para>
/// Graph is eventually consistent: an object created moments earlier, often by the same export (a group nested in the
/// next, a manager), can be refused as not found when another write refers to it. Such a write is sent again after 2, 5
/// and 10 seconds, as a Delta Import reads a changed object again, and only then reported as a Missing Dependency for
/// JIM to send again on a later export. A refused create made nothing, so sending it again cannot make a second object.
/// </para>
/// <para>
/// A Create JIM sends again whose object already carries a Graph id (an earlier send succeeded, and a confirming import
/// did not yet see it) first reads that id: if Graph holds the object, the Create becomes an update of it, since a
/// security group has no unique name and a second <c>POST</c> would make a second group. Only once Graph still cannot
/// find it after the same waits does the Create go ahead.
/// </para>
/// <para>
/// A create that succeeded reports its new id whatever its follow-ups did. Failing it would have JIM send the create
/// again and make a second object; a follow-up left unwritten is found by the confirming import, which stages it again.
/// </para>
/// </remarks>
internal sealed class GraphConnectorExport
{
    private readonly GraphHttpClient _client;
    private readonly ILogger _logger;

    /// <summary>How long to wait before each time a write refused for a reference Graph cannot find yet is sent again.</summary>
    internal static readonly TimeSpan[] MissingReferenceRetryDelays = GraphConnectorImport.NotFoundRetryDelays;

    public GraphConnectorExport(GraphHttpClient client, ILogger logger)
    {
        _client = client;
        _logger = logger;
    }

    /// <summary>Writes the Pending Exports and returns one result for each, in the same order.</summary>
    /// <param name="cancellationToken">
    /// Observed only before anything is sent. Once the first batch is on its way the rest of the call completes, since
    /// a later step may be the one that finishes an earlier one.
    /// </param>
    public async Task<List<ConnectedSystemExportResult>> ExportAsync(IList<PendingExport> pendingExports, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var states = pendingExports.Select(GraphExportState.Plan).ToList();
        var steps = new List<GraphExportStep>();
        foreach (var state in states.Where(s => s.Failure == null))
            steps.AddRange(await FirstStepsAsync(state));

        var batches = 0;
        while (steps.Count > 0)
        {
            var next = new List<GraphExportStep>();
            foreach (var chunk in steps.Chunk(GraphHttpClient.MaximumBatchSize))
            {
                batches++;
                var responses = await _client.SendBatchAsync(chunk.Select(s => s.Request).ToList(), CancellationToken.None);
                for (var i = 0; i < chunk.Length; i++)
                    next.AddRange(await HandleAsync(chunk[i], responses[i]));
            }

            // A step sent again (Attempt above zero) waits for replication first; the longest wait due covers them all.
            var retryAttempt = next.Count == 0 ? 0 : next.Max(s => s.Attempt);
            if (retryAttempt > 0)
            {
                var delay = MissingReferenceRetryDelays[retryAttempt - 1];
                _logger.Information("Microsoft Graph export: {Count} write(s) refer to objects Graph cannot find yet. Sending them again in {Delay}.",
                    next.Count(s => s.Attempt > 0), delay);
                await _client.DelayAsync(delay, CancellationToken.None);
            }

            steps = next;
        }

        var results = states.Select(Result).ToList();
        _logger.Information("Microsoft Graph export: {Total} Pending Export(s) in {Batches} batch(es): {Succeeded} succeeded, {Failed} failed.",
            results.Count, batches, results.Count(r => r.Success), results.Count(r => !r.Success));
        return results;
    }

    /// <summary>A Pending Export's first step, or, for an update that changes no property, its follow-ups straight away.</summary>
    private async Task<List<GraphExportStep>> FirstStepsAsync(GraphExportState state)
    {
        switch (state.PendingExport.ChangeType)
        {
            case PendingExportChangeType.Create when state.PreviouslyCreatedId != null:
                return [new GraphExportStep(state, GraphExportStepKind.FindPreviouslyCreated,
                    new GraphBatchRequest(HttpMethod.Get, $"/{state.Collection}/{Uri.EscapeDataString(state.PreviouslyCreatedId)}?$select=id"))];

            case PendingExportChangeType.Create:
                return [CreateStep(state)];

            // An export Synchronisation Rule deprovisioning with Disable (#2085). Only a user can be disabled.
            case PendingExportChangeType.Disable when state.IsUser:
                return [new GraphExportStep(state, GraphExportStepKind.Disable,
                    new GraphBatchRequest(HttpMethod.Patch, ObjectPath(state), new JsonObject { ["accountEnabled"] = false }))];

            case PendingExportChangeType.Disable:
                state.Failure = ConnectedSystemExportResult.Failed(GraphText.Of(nameof(GraphConnectorMessages.Export_GroupCannotBeDisabled)),
                    ConnectedSystemExportErrorType.RejectedByConnectedSystem);
                return [];

            case PendingExportChangeType.Delete:
                return [new GraphExportStep(state, GraphExportStepKind.Delete, new GraphBatchRequest(HttpMethod.Delete, ObjectPath(state)))];

            default:
                return state.Properties.Count > 0
                    ? [new GraphExportStep(state, GraphExportStepKind.Update, new GraphBatchRequest(HttpMethod.Patch, ObjectPath(state), state.Properties.DeepClone()))]
                    : await FollowUpsAsync(state);
        }
    }

    private GraphExportStep CreateStep(GraphExportState state) =>
        new(state, GraphExportStepKind.Create, new GraphBatchRequest(HttpMethod.Post, $"/{state.Collection}", CreateBody(state)));

    /// <summary>
    /// What a Create sent again does once Graph has answered whether an earlier send made the object: update it if so;
    /// create it once Graph still cannot find it after the waits; otherwise report why it could not tell.
    /// </summary>
    private async Task<List<GraphExportStep>> HandlePreviouslyCreatedAsync(GraphExportStep step, GraphBatchResponse response)
    {
        var state = step.State;
        if (response.IsSuccess)
        {
            _logger.Information("Microsoft Graph export: the {ObjectType} {Id} a Create was sent again for already exists; updating it rather than creating another.",
                Singular(state), LogSanitiser.Sanitise(state.PreviouslyCreatedId));
            state.Id = state.PreviouslyCreatedId;
            state.Created = true;
            foreach (var property in GraphSchemaCatalogue.CreateOnlyProperties)
                state.Properties.Remove(property);
            return state.Properties.Count > 0
                ? [new GraphExportStep(state, GraphExportStepKind.Update, new GraphBatchRequest(HttpMethod.Patch, ObjectPath(state), state.Properties.DeepClone()))]
                : await FollowUpsAsync(state);
        }

        if (response.StatusCode == HttpStatusCode.NotFound)
            return step.Attempt < MissingReferenceRetryDelays.Length ? [Again(step)] : [CreateStep(state)];

        state.Failure = GraphExportErrorClassifier.Classify(response,
            GraphText.Of(state.IsUser ? nameof(GraphConnectorMessages.Action_ReadEarlierCreatedUser) : nameof(GraphConnectorMessages.Action_ReadEarlierCreatedGroup)));
        return [];
    }

    /// <summary>
    /// A create's body: its properties, a new user's password, and a new group's first twenty members and owners, which
    /// Graph takes on the create itself.
    /// </summary>
    private JsonObject CreateBody(GraphExportState state)
    {
        var body = (JsonObject)state.Properties.DeepClone();
        if (state.IsUser)
        {
            body["passwordProfile"] = new JsonObject
            {
                ["password"] = GraphPasswordGenerator.Generate(),
                ["forceChangePasswordNextSignIn"] = true
            };
            return body;
        }

        foreach (var (relationship, additions) in new[] { GraphSchemaCatalogue.Members, GraphSchemaCatalogue.Owners }
                     .Select(r => (Relationship: r, Additions: state.Additions.GetValueOrDefault(r)))
                     .Where(r => r.Additions is { Count: > 0 }))
        {
            var pending = additions!;
            var bound = pending.Take(GraphHttpClient.MaximumBatchSize).ToList();
            body[$"{relationship}@odata.bind"] = new JsonArray(bound.Select(id => (JsonNode)JsonValue.Create(ReferenceUrl(id))).ToArray());
            pending.RemoveRange(0, bound.Count);
        }

        return body;
    }

    private async Task<List<GraphExportStep>> HandleAsync(GraphExportStep step, GraphBatchResponse response)
    {
        var state = step.State;
        switch (step.Kind)
        {
            case GraphExportStepKind.Create:
                if (!response.IsSuccess)
                {
                    // Only a create that binds members or owners refers to anything; a 404 on any other is not a missing reference.
                    var bindsReferences = step.Request.Body is JsonObject body && body.Any(p => p.Key.EndsWith("@odata.bind", StringComparison.Ordinal));
                    if (bindsReferences && CanSendAgain(step, response))
                        return [Again(step)];

                    state.Failure = GraphExportErrorClassifier.Classify(response, GraphText.Of(state.IsUser ? nameof(GraphConnectorMessages.Action_CreateUser) : nameof(GraphConnectorMessages.Action_CreateGroup)));
                    if (bindsReferences && GraphExportErrorClassifier.IsMissingReference(response))
                        state.Failure.ErrorType = ConnectedSystemExportErrorType.MissingDependency;
                    return [];
                }

                state.Id = response.Body is { ValueKind: JsonValueKind.Object } created && created.TryGetProperty("id", out var id) ? id.GetString() : null;
                if (string.IsNullOrWhiteSpace(state.Id))
                {
                    state.Failure = ConnectedSystemExportResult.Failed(GraphText.Of(state.IsUser ? nameof(GraphConnectorMessages.Export_CreatedUserWithoutId) : nameof(GraphConnectorMessages.Export_CreatedGroupWithoutId)));
                    return [];
                }

                state.Created = true;
                return await FollowUpsAsync(state);

            case GraphExportStepKind.Update:
                if (!response.IsSuccess)
                {
                    state.Failure = GraphExportErrorClassifier.Classify(response, GraphText.Of(state.IsUser ? nameof(GraphConnectorMessages.Action_UpdateUser) : nameof(GraphConnectorMessages.Action_UpdateGroup)));
                    return [];
                }

                return await FollowUpsAsync(state);

            case GraphExportStepKind.Delete or GraphExportStepKind.Disable:
                if (response.IsSuccess || response.StatusCode == HttpStatusCode.NotFound)
                {
                    state.SetsAccountEnabledState |= step.Kind == GraphExportStepKind.Disable && response.IsSuccess;
                    return [];
                }

                state.Failure = GraphExportErrorClassifier.Classify(response, step.Kind != GraphExportStepKind.Delete
                    ? GraphText.Of(nameof(GraphConnectorMessages.Action_DisableUser))
                    : GraphText.Of(state.IsUser ? nameof(GraphConnectorMessages.Action_DeleteUser) : nameof(GraphConnectorMessages.Action_DeleteGroup)));
                return [];

            case GraphExportStepKind.RemoveManager or GraphExportStepKind.RemoveReference:
                if (!response.IsSuccess && !GraphExportErrorClassifier.IsAlreadyAbsent(response))
                    state.FollowUpFailures.Add(GraphExportErrorClassifier.Classify(response, Describe(step)));
                return [];

            case GraphExportStepKind.SetManager:
                if (response.IsSuccess)
                    return [];
                if (CanSendAgain(step, response))
                    return [Again(step)];
                state.FollowUpFailures.Add(MissingOrClassified(response, step));
                return [];

            case GraphExportStepKind.AddReferences:
                return HandleAddReferences(step, response);

            case GraphExportStepKind.FindPreviouslyCreated:
                return await HandlePreviouslyCreatedAsync(step, response);

            default:
                throw new InvalidOperationException($"Unhandled Microsoft Graph export step {step.Kind}.");
        }
    }

    /// <summary>
    /// Graph adds a <c>PATCH</c>'s members all or none: one already present or not yet there refuses them all, and the
    /// answer does not say which. Such a refusal is sent again one member at a time, so the rest are added and only the
    /// one at fault is reported.
    /// </summary>
    private List<GraphExportStep> HandleAddReferences(GraphExportStep step, GraphBatchResponse response)
    {
        if (response.IsSuccess || GraphExportErrorClassifier.IsAlreadyPresent(response) && step.References!.Count == 1)
            return [];

        if (step.References!.Count > 1 && response.Status == (int)HttpStatusCode.BadRequest)
            return step.References.Select(reference => AddOne(step.State, step.Relationship!, reference)).ToList();

        if (CanSendAgain(step, response))
            return [Again(step)];

        step.State.FollowUpFailures.Add(MissingOrClassified(response, step));
        return [];
    }

    /// <summary>Whether a refusal is for a reference Graph cannot find yet, and the step has waits left.</summary>
    private static bool CanSendAgain(GraphExportStep step, GraphBatchResponse response) =>
        GraphExportErrorClassifier.IsMissingReference(response) && step.Attempt < MissingReferenceRetryDelays.Length;

    private static GraphExportStep Again(GraphExportStep step) => step with { Attempt = step.Attempt + 1 };

    private static ConnectedSystemExportResult MissingOrClassified(GraphBatchResponse response, GraphExportStep step)
    {
        var classified = GraphExportErrorClassifier.Classify(response, Describe(step));
        if (GraphExportErrorClassifier.IsMissingReference(response))
            classified.ErrorType = ConnectedSystemExportErrorType.MissingDependency;
        return classified;
    }

    /// <summary>
    /// What follows a Pending Export's first step once the object's id is known: the manager, members and owners to add
    /// (members twenty a request, owners one at a time) and every removal.
    /// </summary>
    private async Task<List<GraphExportStep>> FollowUpsAsync(GraphExportState state)
    {
        var steps = new List<GraphExportStep>();
        if (state.Manager is { } manager)
        {
            steps.Add(manager.Length == 0
                ? new GraphExportStep(state, GraphExportStepKind.RemoveManager, new GraphBatchRequest(HttpMethod.Delete, $"{ObjectPath(state)}/manager/$ref"))
                : new GraphExportStep(state, GraphExportStepKind.SetManager,
                    new GraphBatchRequest(HttpMethod.Put, $"{ObjectPath(state)}/manager/$ref", new JsonObject { ["@odata.id"] = new Uri(_client.Cloud.ApiBaseUrl, $"users/{Uri.EscapeDataString(manager)}").ToString() }),
                    References: [manager]));
        }

        foreach (var relationship in state.RemoveAll)
        {
            var keep = state.Additions.GetValueOrDefault(relationship) ?? [];
            var held = await ReadRelationshipAsync(state, relationship);
            if (held == null)
                continue;

            var removals = state.Removals.TryGetValue(relationship, out var existing) ? existing : state.Removals[relationship] = [];
            removals.AddRange(held.Where(id => !keep.Contains(id, StringComparer.OrdinalIgnoreCase) && !removals.Contains(id, StringComparer.OrdinalIgnoreCase)));
        }

        foreach (var (relationship, additions) in state.Additions)
        {
            if (relationship == GraphSchemaCatalogue.Members)
            {
                steps.AddRange(additions.Chunk(GraphHttpClient.MaximumBatchSize).Select(chunk => new GraphExportStep(state, GraphExportStepKind.AddReferences,
                    new GraphBatchRequest(HttpMethod.Patch, ObjectPath(state),
                        new JsonObject { ["members@odata.bind"] = new JsonArray(chunk.Select(id => (JsonNode)JsonValue.Create(ReferenceUrl(id))).ToArray()) }),
                    relationship, chunk)));
            }
            else
            {
                steps.AddRange(additions.Select(id => AddOne(state, relationship, id)));
            }
        }

        foreach (var (relationship, removals) in state.Removals)
        {
            steps.AddRange(removals.Select(id => new GraphExportStep(state, GraphExportStepKind.RemoveReference,
                new GraphBatchRequest(HttpMethod.Delete, $"{ObjectPath(state)}/{relationship}/{Uri.EscapeDataString(id)}/$ref"), relationship, [id])));
        }

        // Each follow-up is built once: a create's second round, or an update's, never repeats them.
        state.Additions.Clear();
        state.Removals.Clear();
        state.RemoveAll.Clear();
        return steps;
    }

    private GraphExportStep AddOne(GraphExportState state, string relationship, string reference) =>
        new(state, GraphExportStepKind.AddReferences,
            new GraphBatchRequest(HttpMethod.Post, $"{ObjectPath(state)}/{relationship}/$ref", new JsonObject { ["@odata.id"] = ReferenceUrl(reference) }),
            relationship, [reference]);

    /// <summary>
    /// Every member or owner Graph holds, for a change that removes them all: Graph has no request that empties a
    /// relationship, so each is removed in turn. Read now rather than from what JIM holds, which for a large group is
    /// loaded only in part and names members by JIM's own ids.
    /// </summary>
    private async Task<List<string>?> ReadRelationshipAsync(GraphExportState state, string relationship)
    {
        var ids = new List<string>();
        string? url = $"{ObjectPath(state).TrimStart('/')}/{relationship}?$select=id&$top={GraphConnectorImport.MaximumPageSize.ToString(CultureInfo.InvariantCulture)}";
        try
        {
            while (url != null)
            {
                var page = await _client.SendJsonAsync<GraphCollectionPage<JsonElement>>(HttpMethod.Get, url, null, null, CancellationToken.None);
                ids.AddRange((page?.Value ?? []).Select(v => v.ValueKind == JsonValueKind.Object && v.TryGetProperty("id", out var id) ? id.GetString() : null)
                    .Where(id => id != null)!);
                url = page?.NextLink;
            }

            return ids;
        }
        catch (GraphRequestException ex)
        {
            _logger.Warning(ex, "Microsoft Graph export: could not read the {Relationship} of group {GroupId} to remove them all.", relationship, LogSanitiser.Sanitise(state.Id));
            state.FollowUpFailures.Add(ConnectedSystemExportResult.Failed(
                GraphText.Of(relationship == GraphSchemaCatalogue.Owners ? nameof(GraphConnectorMessages.Export_CannotListOwners) : nameof(GraphConnectorMessages.Export_CannotListMembers), ex.Message),
                ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ? ConnectedSystemExportErrorType.AccessDenied : ConnectedSystemExportErrorType.General));
            return null;
        }
    }

    private ConnectedSystemExportResult Result(GraphExportState state)
    {
        if (state.Failure != null)
            return state.Failure;

        if (state.Created)
        {
            foreach (var failure in state.FollowUpFailures)
            {
                _logger.Warning("Microsoft Graph export: created {ObjectType} {Id}, but a follow-up failed and is left for the confirming import to stage again: {Error}",
                    Singular(state), LogSanitiser.Sanitise(state.Id), LogSanitiser.Sanitise(failure.ErrorMessage));
            }

            var created = ConnectedSystemExportResult.Succeeded(state.Id);
            created.SetsAccountEnabledState = state.SetsAccountEnabledState;
            return created;
        }

        if (state.FollowUpFailures.Count > 0)
        {
            var first = state.FollowUpFailures[0];
            var more = state.FollowUpFailures.Count - 1;
            return ConnectedSystemExportResult.Failed(
                more == 0 ? FirstFailure(first) : GraphText.Of(state.IsUser ? nameof(GraphConnectorMessages.Export_MoreUserChangesFailed) : nameof(GraphConnectorMessages.Export_MoreGroupChangesFailed), FirstFailure(first), more),
                first.ErrorType ?? ConnectedSystemExportErrorType.General);
        }

        var succeeded = ConnectedSystemExportResult.Succeeded();
        succeeded.SetsAccountEnabledState = state.SetsAccountEnabledState;
        return succeeded;
    }

    private static string ObjectPath(GraphExportState state) => $"/{state.Collection}/{Uri.EscapeDataString(state.Id!)}";

    private string ReferenceUrl(string id) => new Uri(_client.Cloud.ApiBaseUrl, $"directoryObjects/{Uri.EscapeDataString(id)}").ToString();

    private static string Singular(GraphExportState state) => state.IsUser ? "user" : "group";

    /// <summary>The first follow-up that failed, as its message: its own where it has one, else its text as it is.</summary>
    private static JimMessage FirstFailure(ConnectedSystemExportResult first) =>
        first.ErrorMessageDetail ?? GraphText.Verbatim(first.ErrorMessage ?? string.Empty);

    private static JimMessage Describe(GraphExportStep step)
    {
        var owners = step.Relationship == GraphSchemaCatalogue.Owners;
        return step.Kind switch
        {
            GraphExportStepKind.SetManager => GraphText.Of(nameof(GraphConnectorMessages.Action_SetManager), LogSanitiser.Sanitise(step.References?[0]) ?? string.Empty),
            GraphExportStepKind.RemoveManager => GraphText.Of(nameof(GraphConnectorMessages.Action_RemoveManager)),
            GraphExportStepKind.AddReferences => step.References!.Count == 1
                ? GraphText.Of(owners ? nameof(GraphConnectorMessages.Action_AddOwner) : nameof(GraphConnectorMessages.Action_AddMember), LogSanitiser.Sanitise(step.References[0]) ?? string.Empty)
                : GraphText.Of(owners ? nameof(GraphConnectorMessages.Action_AddOwners) : nameof(GraphConnectorMessages.Action_AddMembers), step.References.Count.ToString(CultureInfo.InvariantCulture)),
            GraphExportStepKind.RemoveReference => GraphText.Of(owners ? nameof(GraphConnectorMessages.Action_RemoveOwner) : nameof(GraphConnectorMessages.Action_RemoveMember),
                LogSanitiser.Sanitise(step.References?[0]) ?? string.Empty),
            _ => GraphText.Verbatim(step.Kind.ToString())
        };
    }
}
