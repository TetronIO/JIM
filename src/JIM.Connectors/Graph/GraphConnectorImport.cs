// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Globalization;
using System.Net;
using System.Text.Json;
using JIM.Connectors.Resources;
using JIM.Models.Activities;
using JIM.Models.Enums;
using JIM.Models.Interfaces;
using JIM.Models.Localisation;
using JIM.Models.Staging;
using JIM.Utilities;
using Serilog;

namespace JIM.Connectors.Graph;

/// <summary>
/// Reads Microsoft Entra ID users and groups, a page at a time, for a Full Import or a Delta Import. Held for the length
/// of the run, so what is learned once (the token's permissions, a Delta Import's changes) is learned once.
/// </summary>
/// <remarks>
/// <para>
/// A page of groups is completed before it is returned: each group's members (and owners) are read in full through
/// <c>$batch</c>, so a group is never staged with part of its membership, which JIM would read as removals.
/// </para>
/// <para>
/// A Delta Import reads each Object Type's delta round to learn which objects changed or were removed, then reads each
/// changed object again for its current state. JIM stages a changed object whole, reading an attribute it does not
/// carry as one with no values, and a round carries only what changed of a relationship (<c>members@delta</c> lists the
/// members added and removed), so its own payload cannot be staged. Reading again also keeps one path for staging an
/// object, whichever run reads it. The whole round is read before any object is, so each object is read once however
/// many times the round reports it, and as it stands after the round's link was issued.
/// </para>
/// <para>
/// Graph reports a change once, and the read that follows can be answered from before it (replication delay), which
/// would lose the change until the next Full Import. Each read is therefore compared with what the round reported of
/// the object (<see cref="GraphReportedChange"/>). An object whose read disagrees is held back and read again once
/// every other change has been staged, with pauses while it still disagrees; one that never agrees is staged as last
/// read and named in the persisted state, so the next Delta Import reads it again whether or not Graph reports it
/// again. Which of the read and the report is the later cannot be known, since the object may have changed again
/// since the round was read, so the report's values are never staged in place of the read's.
/// </para>
/// </remarks>
internal sealed class GraphConnectorImport
{
    /// <summary>Graph's largest page for users and groups.</summary>
    public const int MaximumPageSize = 999;

    /// <summary>
    /// How long to wait before reading again an object a delta round reported as changed but Graph cannot yet find.
    /// Replication delay typically clears within seconds.
    /// </summary>
    internal static readonly TimeSpan[] NotFoundRetryDelays = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)];

    /// <summary>
    /// How long to wait before reading again an object whose read still disagrees with the change a delta round
    /// reported of it, once every other change has been staged.
    /// </summary>
    internal static readonly TimeSpan[] ReadAgainDelays = NotFoundRetryDelays;

    /// <summary>
    /// How many objects whose read disagrees with their change a run holds back to read again, and so how many it can
    /// name for the next Delta Import. Bounds what the run waits for and what it persists; any more are staged as read.
    /// </summary>
    internal const int MaximumReadAgain = 200;

    private const string UserType = "#microsoft.graph.user";
    private const string GroupType = "#microsoft.graph.group";

    private readonly GraphHttpClient _client;
    private readonly ILogger _logger;
    private readonly Dictionary<string, string> _deltaLinks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<GraphChange>> _changes = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(GraphImportTarget Target, GraphChange Change)> _held = [];
    private readonly Dictionary<string, List<string>> _readAgain = new(StringComparer.OrdinalIgnoreCase);
    private List<ConnectedSystemImportObject>? _heldAsReadAgain;
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;
    private GraphImportPlan? _plan;

    // The objects JIM named to read on a Delta Import whether or not the round reports them, by Object Type: each has an
    // export awaiting confirmation (#3224). Never persisted: JIM names them afresh for every run.
    private readonly IReadOnlyDictionary<string, IReadOnlyList<string>>? _awaitingConfirmation;

    public GraphConnectorImport(GraphHttpClient client, ILogger logger, IReadOnlyDictionary<string, IReadOnlyList<string>>? awaitingConfirmation)
        : this(client, logger)
    {
        _awaitingConfirmation = awaitingConfirmation;
    }

    public GraphConnectorImport(GraphHttpClient client, ILogger logger)
    {
        _client = client;
        _logger = logger;
    }

    public async Task<ConnectedSystemImportResult> ImportPageAsync(
        ConnectedSystem connectedSystem,
        ConnectedSystemRunProfile runProfile,
        string? persistedConnectorData,
        GraphImportPosition position,
        IConnectorProgress progress,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var firstPage = _plan == null;
        _plan ??= await PlanAsync(connectedSystem, runProfile, persistedConnectorData, progress, cancellationToken);

        var result = _plan.ReadsEverything
            ? await ReadEverythingPageAsync(_plan, runProfile, position, progress, cancellationToken)
            : await ReadChangesPageAsync(_plan, runProfile, position, progress, cancellationToken);

        // Every page says whether the run reads every object, so JIM detects deletions by absence where it does (#2720).
        result.CompleteRead = _plan.ReadsEverything;

        // JIM keeps the first warning a run produces, so everything the run has to say is said on its first page.
        if (firstPage && _plan.Warnings.Count > 0)
        {
            result.WarningMessageDetail = _plan.Warnings.Aggregate(GraphText.Joined);
            result.WarningErrorType = _plan.FellBack ? ActivityRunProfileExecutionItemErrorType.DeltaImportFallbackToFullImport : null;
        }

        return result;
    }

    /// <summary>
    /// Settles, before any object is returned, how the run reads: JIM holds a run to the answer its first page gives
    /// about reading every object. A Delta Import whose changes cannot be read for any Object Type reads every object of
    /// every type.
    /// </summary>
    private async Task<GraphImportPlan> PlanAsync(ConnectedSystem connectedSystem, ConnectedSystemRunProfile runProfile, string? persistedConnectorData,
        IConnectorProgress progress, CancellationToken cancellationToken)
    {
        await progress.EnterPhaseAsync(GraphConnectorPhases.Prepare, GraphText.Of(nameof(GraphConnectorMessages.Import_Preparing)));
        var roles = GraphAccessToken.ReadRoles(await _client.GetAccessTokenAsync(cancellationToken));
        var targets = GraphImportTarget.For(connectedSystem, GraphPermissions.CanReadHiddenMembership(roles));

        if (runProfile.RunType != ConnectedSystemRunType.DeltaImport)
            return new GraphImportPlan(targets, ReadsEverything: true, FellBack: false, []);

        var fallback = await ReadAllChangesAsync(targets, GraphImportState.Read(persistedConnectorData, _logger), progress, cancellationToken);
        if (fallback == null)
            return new GraphImportPlan(targets, ReadsEverything: false, FellBack: false, []);

        _logger.Warning("Microsoft Graph Delta Import: {Reason} Reading every object instead.", fallback.ToEnglish());
        _deltaLinks.Clear();
        _changes.Clear();
        return new GraphImportPlan(targets, ReadsEverything: true, FellBack: true, [GraphText.Of(nameof(GraphConnectorMessages.Import_FellBack), fallback)]);
    }

    #region Reading every object

    private async Task<ConnectedSystemImportResult> ReadEverythingPageAsync(GraphImportPlan plan, ConnectedSystemRunProfile runProfile,
        GraphImportPosition position, IConnectorProgress progress, CancellationToken cancellationToken)
    {
        var result = new ConnectedSystemImportResult();
        if (position.TargetIndex >= plan.Targets.Count)
            return Finish(result, plan);

        var target = plan.Targets[position.TargetIndex];
        if (position.NextLink == null)
        {
            await progress.EnterPhaseAsync(GraphConnectorPhases.Prepare, GraphText.Of(nameof(GraphConnectorMessages.Import_PreparingCollection), GraphText.Collection(target.IsUser)));
            _deltaLinks[target.Name] = await TakeDeltaBaselineAsync(target, cancellationToken);
        }

        await progress.EnterPhaseAsync(GraphConnectorPhases.Fetch, GraphText.Of(nameof(GraphConnectorMessages.Import_FetchingCollection), GraphText.Collection(target.IsUser)));
        var url = position.NextLink ?? FirstPageUrl(target, runProfile.PageSize);
        var page = await _client.SendJsonAsync<GraphCollectionPage<JsonElement>>(HttpMethod.Get, url, null, null, cancellationToken)
                   ?? new GraphCollectionPage<JsonElement>();

        // A Full Import asserts the object exists; JIM decides whether that is a create or an update.
        var staged = page.Value.Select(o => Stage(o, target, ObjectChangeType.Added)).ToList();
        if (target.Members || target.Owners)
            await ReadRelationshipsAsync(staged, target, cancellationToken);

        result.ImportObjects.AddRange(staged.Select(s => s.ImportObject));
        await progress.ReportObjectsReadAsync(result.ImportObjects.Count);

        if (page.NextLink != null)
            result.PaginationTokens.Add(new GraphImportPosition(position.TargetIndex, page.NextLink).ToToken());
        else if (position.TargetIndex + 1 < plan.Targets.Count)
            result.PaginationTokens.Add(new GraphImportPosition(position.TargetIndex + 1, null).ToToken());
        else
            Finish(result, plan);

        _logger.Debug("Microsoft Graph import: staged {Count} {ObjectType} object(s).", result.ImportObjects.Count, target.Name);
        return result;
    }

    private static string FirstPageUrl(GraphImportTarget target, int pageSize)
    {
        var top = Math.Clamp(pageSize, 1, MaximumPageSize);
        var url = $"{target.Collection}?$select={string.Join(',', target.Select)}&$top={top.ToString(CultureInfo.InvariantCulture)}";
        return target.Manager ? $"{url}&$expand=manager($select=id)" : url;
    }

    /// <summary>
    /// The delta link the next Delta Import starts from, taken before this Object Type is read so a change made while
    /// it is being read is read again next time rather than missed. <c>$deltatoken=latest</c> returns the link without
    /// returning the tenant's objects.
    /// </summary>
    private async Task<string> TakeDeltaBaselineAsync(GraphImportTarget target, CancellationToken cancellationToken)
    {
        var url = $"{target.Collection}/delta?$select={string.Join(',', target.DeltaSelect)}&$deltatoken=latest";
        var page = await _client.SendJsonAsync<GraphCollectionPage<JsonElement>>(HttpMethod.Get, url, null, null, cancellationToken);
        return page?.DeltaLink
               ?? throw new GraphRequestException($"Microsoft Graph did not return a delta link for {target.Collection}, so a later Delta Import would have nothing to start from.", HttpStatusCode.BadGateway);
    }

    #endregion

    #region Reading changes

    /// <summary>
    /// Reads every Object Type's delta round, recording which objects changed and which were removed, and the links the
    /// next Delta Import starts from.
    /// </summary>
    /// <returns>Why the changes cannot be read, so the run must read every object instead; null when they were read.</returns>
    private async Task<JimMessage?> ReadAllChangesAsync(List<GraphImportTarget> targets, GraphImportState? state, IConnectorProgress progress, CancellationToken cancellationToken)
    {
        // Everything that can be checked without reading a round is checked first, so a run that must read everything
        // does not read a round it then discards.
        foreach (var target in targets)
        {
            if (state == null || !state.DeltaLinks.ContainsKey(target.Name))
                return GraphText.Of(nameof(GraphConnectorMessages.Import_NoDeltaLink), GraphText.Collection(target.IsUser));

            if (!state.Signatures.TryGetValue(target.Name, out var signature) || signature != target.Signature)
                return GraphText.Of(nameof(GraphConnectorMessages.Import_SelectionChanged), GraphText.Collection(target.IsUser));
        }

        foreach (var target in targets)
        {
            var readAgain = state!.ReadAgain.GetValueOrDefault(target.Name) ?? [];
            if (await ReadChangesAsync(target, state.DeltaLinks[target.Name], readAgain, AwaitingConfirmation(target), progress, cancellationToken) is { } refused)
                return refused;
        }

        return null;
    }

    /// <summary>
    /// Reads one Object Type's delta round to its end. Each object's last appearance in the round decides whether it
    /// was removed: one removed and restored within the round is read as it now stands. What the round reported of each
    /// changed object is kept to compare its read with.
    /// </summary>
    /// <param name="readAgain">Objects the last run could not settle, read again whether or not the round reports them.</param>
    /// <param name="awaitingConfirmation">Objects JIM named because an export to them awaits confirmation (#3224), read
    /// the same way: Graph reports a change once, so nothing else brings one back that then read as it did before.</param>
    /// <returns>Why the round cannot be read; null when it was.</returns>
    private async Task<JimMessage?> ReadChangesAsync(GraphImportTarget target, string deltaLink, List<string> readAgain, IReadOnlyList<string> awaitingConfirmation,
        IConnectorProgress progress, CancellationToken cancellationToken)
    {
        await progress.EnterPhaseAsync(GraphConnectorPhases.Prepare, GraphText.Of(nameof(GraphConnectorMessages.Import_ReadingChanges), GraphText.Collection(target.IsUser)));
        var changes = new Dictionary<string, GraphChange>(StringComparer.OrdinalIgnoreCase);
        var url = deltaLink;
        var pageNumber = 0;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (++pageNumber > 1)
                    await progress.ReportAsync(GraphText.Of(nameof(GraphConnectorMessages.Import_ReadingChangesPage), GraphText.Collection(target.IsUser), pageNumber));

                var page = await _client.SendJsonAsync<GraphCollectionPage<JsonElement>>(HttpMethod.Get, url, null, null, cancellationToken)
                           ?? throw new GraphRequestException($"Microsoft Graph returned nothing for a page of changes to {target.Collection}.", HttpStatusCode.BadGateway);

                foreach (var (entry, id) in page.Value.Select(e => (Entry: e, Id: ReadId(e))).Where(e => e.Id != null))
                {
                    // Removed then re-added, so the dictionary's order is each object's last appearance.
                    changes.Remove(id!, out var change);
                    change ??= new GraphChange(id!);
                    change.Removed = entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("@removed", out _);

                    // What was reported of an object before it was removed says nothing of it once it is restored.
                    if (change.Removed)
                        change.Reported = null;
                    else
                    {
                        change.Reported ??= new GraphReportedChange(target.Compared.Count);
                        change.Reported.Add(entry, target.Compared);
                        AddRelated(change.Reported, entry, target);
                    }
                    changes[id!] = change;
                }

                if (page.NextLink != null)
                {
                    url = page.NextLink;
                    continue;
                }

                _deltaLinks[target.Name] = page.DeltaLink
                    ?? throw new GraphRequestException($"Microsoft Graph ended the changes to {target.Collection} without a delta link, so the next Delta Import would have nothing to start from.", HttpStatusCode.BadGateway);
                break;
            }
        }
        catch (GraphRequestException ex) when (IsDeltaLinkRefused(ex))
        {
            _logger.Warning(ex, "Microsoft Graph refused the delta link for {Collection}.", target.Collection);
            return GraphText.Of(nameof(GraphConnectorMessages.Import_DeltaLinkRefused), GraphText.Collection(target.IsUser), ex.ErrorCode ?? $"HTTP {(int)ex.StatusCode}");
        }

        // An object the round itself reports is read once, as reported; so is one named for both reasons.
        var reported = changes.Count;
        foreach (var id in readAgain.Where(id => !changes.ContainsKey(id)))
            changes[id] = new GraphChange(id) { CarriedOver = true };
        var carriedOver = changes.Count - reported;
        foreach (var id in awaitingConfirmation.Where(id => !changes.ContainsKey(id)))
            changes[id] = new GraphChange(id) { CarriedOver = true };
        var awaited = changes.Count - reported - carriedOver;

        _changes[target.Name] = changes.Values.ToList();
        _logger.Information("Microsoft Graph Delta Import: {Changed} {Collection} changed and {Removed} removed.",
            changes.Values.Count(c => c is { Removed: false, CarriedOver: false }), target.Collection, changes.Values.Count(c => c.Removed));
        if (carriedOver > 0)
            _logger.Information("Microsoft Graph Delta Import: reading {Count} {Collection} again that the last run read differently from the change Graph reported of them.",
                carriedOver, target.Collection);
        if (awaited > 0)
            _logger.Information("Microsoft Graph Delta Import: reading {Count} {Collection} the round did not report, because an export to them awaits confirmation.",
                awaited, target.Collection);
        return null;
    }

    /// <summary>
    /// The objects of one Object Type JIM named to read because an export to them awaits confirmation (#3224), or none.
    /// </summary>
    private IReadOnlyList<string> AwaitingConfirmation(GraphImportTarget target)
    {
        if (_awaitingConfirmation == null)
            return [];

        // Looked up by name without regard to case, as every other per-type record of the run is.
        foreach (var (objectType, ids) in _awaitingConfirmation)
        {
            if (string.Equals(objectType, target.Name, StringComparison.OrdinalIgnoreCase))
                return ids;
        }

        return [];
    }

    /// <summary>
    /// Whether Graph refused a delta link because it can no longer read changes from it: <c>410 Gone</c> after maintenance
    /// on the tenant, or one of the codes it uses for a link that has expired.
    /// </summary>
    private static bool IsDeltaLinkRefused(GraphRequestException ex) =>
        ex.StatusCode == HttpStatusCode.Gone
        || ex.ErrorCode is { } code && (code.Equals("syncStateNotFound", StringComparison.OrdinalIgnoreCase)
                                        || code.Equals("syncStateInvalid", StringComparison.OrdinalIgnoreCase)
                                        || code.Equals("resyncRequired", StringComparison.OrdinalIgnoreCase));

    private async Task<ConnectedSystemImportResult> ReadChangesPageAsync(GraphImportPlan plan, ConnectedSystemRunProfile runProfile,
        GraphImportPosition position, IConnectorProgress progress, CancellationToken cancellationToken)
    {
        var result = new ConnectedSystemImportResult();
        var pageSize = Math.Clamp(runProfile.PageSize, 1, MaximumPageSize);
        var (targetIndex, staged) = NextChange(plan, position.TargetIndex, position.ChangesStaged);
        if (targetIndex >= plan.Targets.Count)
            return _held.Count > 0 ? await ReadAgainPageAsync(result, plan, pageSize, staged, progress, cancellationToken) : Finish(result, plan);

        var target = plan.Targets[targetIndex];
        var changes = _changes[target.Name];
        var page = changes.Skip(staged).Take(pageSize).ToList();
        await progress.EnterPhaseAsync(GraphConnectorPhases.Fetch, GraphText.Of(nameof(GraphConnectorMessages.Import_FetchingChanged), GraphText.Collection(target.IsUser)));

        result.ImportObjects.AddRange(page.Where(c => c.Removed).Select(c => Deletion(target, c.Id)));
        var read = await ReadCurrentStateAsync(target, page.Where(c => c is { Removed: false, CarriedOver: false }).Select(c => c.Id).ToList(), mustExist: true, cancellationToken);
        read = HoldThoseThatDisagree(target, read, page, Disagreements);

        // An object the last run could not settle, or one with an export awaiting confirmation (#3224), was not reported
        // by this round. If Graph cannot find it, that is neither a failure nor a deletion to stage: the removal of one
        // that is gone is on its way in a later round, and one Graph has yet to show is read again by the next run.
        read.AddRange(await ReadCurrentStateAsync(target, page.Where(c => c is { Removed: false, CarriedOver: true }).Select(c => c.Id).ToList(), mustExist: false, cancellationToken));
        if (target.Members || target.Owners)
        {
            await ReadRelationshipsAsync(read, target, cancellationToken);
            read = HoldThoseThatDisagree(target, read, page, RelationshipDisagreements);
        }

        result.ImportObjects.AddRange(read.Select(s => s.ImportObject));
        await progress.ReportObjectsReadAsync(result.ImportObjects.Count);

        // Objects held back are read again once every other change has been staged, which is also the longest the run
        // can leave them without waiting.
        var next = NextChange(plan, targetIndex, staged + page.Count);
        if (next.TargetIndex < plan.Targets.Count || _held.Count > 0)
            result.PaginationTokens.Add(new GraphImportPosition(next.TargetIndex, null, next.ChangesStaged).ToToken());
        else
            Finish(result, plan);

        _logger.Debug("Microsoft Graph Delta Import: staged {Count} changed {ObjectType} object(s).", result.ImportObjects.Count, target.Name);
        return result;
    }

    /// <summary>
    /// Takes out of a page's reads those that disagree with what the round reported of the object, holding them to be
    /// read again at the end of the run. Once <see cref="MaximumReadAgain"/> are held, any more are staged as read.
    /// </summary>
    /// <returns>The reads to stage now.</returns>
    /// <param name="disagreementsOf">What of a read is compared: the object itself, or the relationships read after it.</param>
    private List<StagedObject> HoldThoseThatDisagree(GraphImportTarget target, List<StagedObject> read, List<GraphChange> page,
        Func<GraphImportTarget, GraphChange, StagedObject, List<string>> disagreementsOf)
    {
        var changes = page.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        var agreeing = new List<StagedObject>(read.Count);
        var properties = new SortedSet<string>(StringComparer.Ordinal);
        var held = 0;
        var stagedAsRead = 0;
        foreach (var staged in read)
        {
            if (staged.Id == null || !changes.TryGetValue(staged.Id, out var change)
                                  || disagreementsOf(target, change, staged) is not { Count: > 0 } disagreements)
            {
                agreeing.Add(staged);
                continue;
            }

            properties.UnionWith(disagreements);
            if (_held.Count < MaximumReadAgain)
            {
                _held.Add((target, change));
                held++;
            }
            else
            {
                agreeing.Add(staged);
                stagedAsRead++;
            }
        }

        if (held > 0)
            _logger.Information("Microsoft Graph Delta Import: the read of {Count} changed {Collection} disagrees with the change Graph reported of them ({Properties}). " +
                                "Reading them again once the run's other changes are staged.", held, target.Collection, string.Join(", ", properties));
        if (stagedAsRead > 0)
            _logger.Warning("Microsoft Graph Delta Import: the read of {Count} more changed {Collection} disagrees with the change Graph reported of them ({Properties}), " +
                            "and the run already holds the {Maximum} it reads again. They are staged as read; if they then differ from Entra ID, a Full Import reads them.",
                stagedAsRead, target.Collection, string.Join(", ", properties), MaximumReadAgain);
        return agreeing;
    }

    /// <summary>
    /// Adds what an entry reported of the relationships the run reads: who was added to each and who removed. An object
    /// of a type JIM does not import is never in what is read of a relationship, so one added is not expected there.
    /// </summary>
    private static void AddRelated(GraphReportedChange reported, JsonElement entry, GraphImportTarget target)
    {
        if (entry.ValueKind != JsonValueKind.Object)
            return;

        foreach (var (relationship, imported) in Relationships(target))
        {
            if (!entry.TryGetProperty(relationship + "@delta", out var changes) || changes.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var related in changes.EnumerateArray())
            {
                if (ReadId(related) is not { } id)
                    continue;

                var removed = related.TryGetProperty("@removed", out _);
                if (removed || imported.Contains(ReadString(related, "@odata.type")))
                    reported.AddRelated(relationship, id, added: !removed);
            }
        }
    }

    /// <summary>The relationships a target reads, each with the types of object JIM imports from it.</summary>
    private static IEnumerable<(string Relationship, string[] Imported)> Relationships(GraphImportTarget target)
    {
        if (target.Manager)
            yield return (GraphSchemaCatalogue.Manager, [UserType]);
        if (target.Members)
            yield return (GraphSchemaCatalogue.Members, [UserType, GroupType]);
        if (target.Owners)
            yield return (GraphSchemaCatalogue.Owners, [UserType]);
    }

    /// <summary>
    /// What an object as read holds differently from how the round reported it: its properties and, read with them, its
    /// manager. None for an object this round did not report.
    /// </summary>
    private static List<string> Disagreements(GraphImportTarget target, GraphChange change, StagedObject staged)
    {
        if (change.Reported is not { } reported)
            return [];

        var disagreements = reported.Disagreements(staged.Source, target.Compared);
        if (target.Manager && reported.DisagreesOn(GraphSchemaCatalogue.Manager, References(staged, GraphSchemaCatalogue.Manager)))
            disagreements.Add(GraphSchemaCatalogue.Manager);
        return disagreements;
    }

    /// <summary>
    /// Which of a group's members and owners, read by requests of their own, disagree with what the round reported of
    /// them. One that could not be read is not compared: JIM keeps what it holds of it.
    /// </summary>
    private static List<string> RelationshipDisagreements(GraphImportTarget target, GraphChange change, StagedObject staged)
    {
        var disagreements = new List<string>();
        if (change.Reported is not { } reported)
            return disagreements;

        foreach (var (relationship, _) in Relationships(target).Where(r => r.Relationship != GraphSchemaCatalogue.Manager))
        {
            var unreadable = staged.ImportObject.AttributeValueErrors?.Any(e => e.AttributeName == relationship) == true;
            if (!unreadable && reported.DisagreesOn(relationship, References(staged, relationship)))
                disagreements.Add(relationship);
        }

        return disagreements;
    }

    private static List<string> References(StagedObject staged, string name) =>
        staged.ImportObject.Attributes.FirstOrDefault(a => a.Name == name)?.ReferenceValues ?? [];

    /// <summary>
    /// The run's last pages: the objects held back because their read disagreed with their change, read again and paged
    /// out like any others.
    /// </summary>
    private async Task<ConnectedSystemImportResult> ReadAgainPageAsync(ConnectedSystemImportResult result, GraphImportPlan plan, int pageSize, int staged,
        IConnectorProgress progress, CancellationToken cancellationToken)
    {
        _heldAsReadAgain ??= await ReadHeldAgainAsync(plan, progress, cancellationToken);
        result.ImportObjects.AddRange(_heldAsReadAgain.Skip(staged).Take(pageSize));
        await progress.ReportObjectsReadAsync(result.ImportObjects.Count);

        if (staged + result.ImportObjects.Count < _heldAsReadAgain.Count)
            result.PaginationTokens.Add(new GraphImportPosition(plan.Targets.Count, null, staged + result.ImportObjects.Count).ToToken());
        else
            Finish(result, plan);

        return result;
    }

    /// <summary>
    /// Reads every held object again, pausing and reading once more while any still disagrees with its change. Those
    /// that never agree are staged as last read and named for the next Delta Import to read again.
    /// </summary>
    private async Task<List<ConnectedSystemImportObject>> ReadHeldAgainAsync(GraphImportPlan plan, IConnectorProgress progress, CancellationToken cancellationToken)
    {
        var objects = new List<ConnectedSystemImportObject>(_held.Count);
        foreach (var target in plan.Targets)
        {
            var held = _held.Where(h => h.Target == target).ToDictionary(h => h.Change.Id, h => h.Change, StringComparer.OrdinalIgnoreCase);
            if (held.Count == 0)
                continue;

            await progress.EnterPhaseAsync(GraphConnectorPhases.Fetch, GraphText.Of(nameof(GraphConnectorMessages.Import_FetchingChanged), GraphText.Collection(target.IsUser)));
            var settled = new List<StagedObject>(held.Count);
            var outstanding = held.Keys.ToList();
            for (var attempt = 0; ; attempt++)
            {
                var read = await ReadCurrentStateAsync(target, outstanding, mustExist: true, cancellationToken);
                var lastRead = attempt >= ReadAgainDelays.Length;
                var disagreeing = new List<StagedObject>();
                var agreeing = new List<StagedObject>();
                foreach (var staged in read)
                {
                    var disagrees = staged.Id != null && held.TryGetValue(staged.Id, out var change) && Disagreements(target, change, staged).Count > 0;
                    (disagrees ? disagreeing : agreeing).Add(staged);
                }

                // A relationship is read once its object agrees, and on the last read whatever the object holds, since
                // it is then staged as read.
                if (target.Members || target.Owners)
                {
                    await ReadRelationshipsAsync(lastRead ? read : agreeing, target, cancellationToken);
                    foreach (var staged in agreeing)
                    {
                        var disagrees = staged.Id != null && held.TryGetValue(staged.Id, out var change) && RelationshipDisagreements(target, change, staged).Count > 0;
                        (disagrees ? disagreeing : settled).Add(staged);
                    }
                }
                else
                {
                    settled.AddRange(agreeing);
                }

                if (disagreeing.Count == 0)
                    break;

                if (lastRead)
                {
                    settled.AddRange(disagreeing);
                    NameToReadAgain(target, disagreeing.Select(s => s.Id!));
                    _logger.Warning("Microsoft Graph Delta Import: the read of {Count} changed {Collection} still disagrees with the change Graph reported of them. " +
                                    "They are staged as read, and the next Delta Import reads them again.", disagreeing.Count, target.Collection);
                    break;
                }

                _logger.Information("Microsoft Graph Delta Import: the read of {Count} changed {Collection} still disagrees with the change Graph reported of them. Reading them again in {Delay}.",
                    disagreeing.Count, target.Collection, ReadAgainDelays[attempt]);
                await _client.DelayAsync(ReadAgainDelays[attempt], cancellationToken);
                outstanding = disagreeing.Select(s => s.Id!).ToList();
            }

            objects.AddRange(settled.Select(s => s.ImportObject));
        }

        return objects;
    }

    /// <summary>Where the next change to stage is, passing over Object Types with none left; past the last type when none remain.</summary>
    private (int TargetIndex, int ChangesStaged) NextChange(GraphImportPlan plan, int targetIndex, int staged)
    {
        while (targetIndex < plan.Targets.Count && staged >= _changes[plan.Targets[targetIndex].Name].Count)
            (targetIndex, staged) = (targetIndex + 1, 0);

        return (targetIndex, staged);
    }

    /// <summary>
    /// Reads changed objects again for their current state, twenty a <c>$batch</c>, as a Full Import reads them. An object
    /// Graph cannot find yet (replication delay) is read again after a pause; one it still cannot find fails the run.
    /// Staged as deleted it could delete an object that exists, and left out its change would be lost when the link
    /// advanced. Failing keeps the old link, and the next run either reads it or is told it was removed.
    /// </summary>
    /// <param name="mustExist">
    /// False for objects this round did not report, read because the last run named them or because an export to them
    /// awaits confirmation: one Graph cannot find is left out, neither read again nor a failure.
    /// </param>
    private async Task<List<StagedObject>> ReadCurrentStateAsync(GraphImportTarget target, List<string> ids, bool mustExist, CancellationToken cancellationToken)
    {
        var staged = new List<StagedObject>(ids.Count);
        var outstanding = ids;
        for (var attempt = 0; outstanding.Count > 0; attempt++)
        {
            var notFound = new List<string>();
            foreach (var chunk in outstanding.Chunk(GraphHttpClient.MaximumBatchSize))
            {
                var responses = await _client.SendBatchAsync(chunk.Select(id => new GraphBatchRequest(HttpMethod.Get, ObjectUrl(target, id))).ToList(), cancellationToken);
                for (var i = 0; i < chunk.Length; i++)
                {
                    var response = responses[i];
                    if (response is { IsSuccess: true, Body: { } body })
                        staged.Add(Stage(body, target, ObjectChangeType.Updated));
                    else if (response.StatusCode == HttpStatusCode.NotFound)
                        notFound.Add(chunk[i]);
                    else
                        throw new GraphRequestException(
                            $"Microsoft Graph reported a change to {target.Name} {LogSanitiser.Sanitise(chunk[i])}, but reading it failed " +
                            $"({(response.Status == 0 ? response.Error : $"HTTP {response.Status}")}). The run stops so the change is read again by the next Delta Import.",
                            response.Status == 0 ? HttpStatusCode.ServiceUnavailable : response.StatusCode);
                }
            }

            if (notFound.Count == 0)
                break;

            if (!mustExist)
            {
                _logger.Information("Microsoft Graph Delta Import: {Count} {Collection} the round did not report cannot be found, so they are left out of " +
                                    "this run. Graph reports the removal of one that is gone in a later round.", notFound.Count, target.Collection);
                break;
            }

            if (attempt >= NotFoundRetryDelays.Length)
                throw new GraphRequestException(
                    $"Microsoft Graph reported changes to {notFound.Count:N0} {target.Collection} it then could not find: " +
                    $"{string.Join(", ", notFound.Take(5).Select(id => LogSanitiser.Sanitise(id)))}{(notFound.Count > 5 ? ", ..." : "")}. " +
                    "The run stops rather than stage them as deleted or lose their changes, and the next Delta Import reads them again; " +
                    "if this persists, run a Full Import.",
                    HttpStatusCode.NotFound);

            _logger.Information("Microsoft Graph Delta Import: {Count} changed {Collection} cannot be found yet. Reading them again in {Delay}.",
                notFound.Count, target.Collection, NotFoundRetryDelays[attempt]);
            await _client.DelayAsync(NotFoundRetryDelays[attempt], cancellationToken);
            outstanding = notFound;
        }

        return staged;
    }

    private static string ObjectUrl(GraphImportTarget target, string id)
    {
        var url = $"/{target.Collection}/{Uri.EscapeDataString(id)}?$select={string.Join(',', target.Select)}";
        return target.Manager ? $"{url}&$expand=manager($select=id)" : url;
    }

    private static ConnectedSystemImportObject Deletion(GraphImportTarget target, string id) => new()
    {
        ObjectType = target.Name,
        ChangeType = ObjectChangeType.Deleted,
        Attributes = [new ConnectedSystemImportObjectAttribute { Name = GraphSchemaCatalogue.Id, Type = Models.Core.AttributeDataType.Text, StringValues = [id] }]
    };

    #endregion

    /// <summary>The run's last page: the links and what they were taken to track, for the next Delta Import.</summary>
    private ConnectedSystemImportResult Finish(ConnectedSystemImportResult result, GraphImportPlan plan)
    {
        result.PersistedConnectorData = new GraphImportState
        {
            DeltaLinks = new Dictionary<string, string>(_deltaLinks, StringComparer.OrdinalIgnoreCase),
            CapturedAt = _startedAt,
            Signatures = plan.Targets.ToDictionary(t => t.Name, t => t.Signature, StringComparer.OrdinalIgnoreCase),
            ReadAgain = new Dictionary<string, List<string>>(_readAgain, StringComparer.OrdinalIgnoreCase)
        }.Serialise();
        return result;
    }

    private StagedObject Stage(JsonElement graphObject, GraphImportTarget target, ObjectChangeType changeType)
    {
        var read = GraphObjectReader.Read(graphObject, target.Attributes);
        var importObject = new ConnectedSystemImportObject
        {
            ObjectType = target.Name,
            ChangeType = changeType,
            Attributes = read.Attributes
        };

        importObject.Attributes.Add(new ConnectedSystemImportObjectAttribute
        {
            Name = GraphSchemaCatalogue.SourceOfAuthority,
            Type = Models.Core.AttributeDataType.Text,
            StringValues = [GraphSourceOfAuthority.Derive(graphObject, target.IsUser)]
        });

        if (target.Manager && graphObject.TryGetProperty(GraphSchemaCatalogue.Manager, out var manager) && ReadId(manager) is { } managerId)
            importObject.Attributes.Add(Reference(GraphSchemaCatalogue.Manager, [managerId]));

        // Each value that could not be converted is reported, and JIM leaves its attribute as it already held it (#2066).
        foreach (var unreadable in read.UnreadableValues)
            importObject.AddAttributeValueError(unreadable.AttributeName, unreadable.Value, unreadable.Reason);

        var hiddenMembership = string.Equals(ReadString(graphObject, GraphSchemaCatalogue.Visibility), GraphSchemaCatalogue.HiddenMembership, StringComparison.OrdinalIgnoreCase);
        return new StagedObject(read.Id, importObject, hiddenMembership, graphObject);
    }

    /// <summary>
    /// Reads each group's members and owners in full, twenty requests a <c>$batch</c>, following a large group's further
    /// pages on their own. A group whose relationship cannot be read is reported against that attribute, so JIM keeps
    /// the membership it holds rather than read a partial one as removals.
    /// <para>
    /// A group just made can be listed, reported and read while a replica that has not yet received it answers 404 for
    /// its members. Such a relationship is asked for again after a wait, and a group whose relationship still answers
    /// 404 is named for the next Delta Import to read again: Graph reports a new group once, and does not report one a
    /// Full Import listed at all, so nothing else would bring its members into JIM before the next Full Import.
    /// </para>
    /// </summary>
    private async Task ReadRelationshipsAsync(List<StagedObject> groups, GraphImportTarget target, CancellationToken cancellationToken)
    {
        // A hidden membership is not asked for without the permission to read it: Graph's documentation does not say what
        // it answers, and an empty list would read as a group with no members.
        var hiddenFromUs = target.Members && !target.ReadsHiddenMembership;
        foreach (var group in groups.Where(g => hiddenFromUs && g.HiddenMembership))
            ReportUnreadableRelationship(group, GraphSchemaCatalogue.Members,
                $"Its membership is hidden, and reading a hidden membership needs the {GraphPermissions.MemberReadHidden} application permission, which the app registration has not been granted.");

        var requests = groups
            .Where(g => g.Id != null)
            .SelectMany(g => new[]
            {
                target.Members && !(hiddenFromUs && g.HiddenMembership) ? (Group: g, Relationship: GraphSchemaCatalogue.Members) : default,
                target.Owners ? (Group: g, Relationship: GraphSchemaCatalogue.Owners) : default
            })
            .Where(r => r.Group != null)
            .ToList();

        for (var attempt = 0; requests.Count > 0; attempt++)
        {
            var notFound = new List<(StagedObject Group, string Relationship)>();
            foreach (var chunk in requests.Chunk(GraphHttpClient.MaximumBatchSize))
            {
                var responses = await _client.SendBatchAsync(
                    chunk.Select(r => new GraphBatchRequest(HttpMethod.Get, $"/groups/{Uri.EscapeDataString(r.Group.Id!)}/{r.Relationship}?$select=id&$top={MaximumPageSize}")).ToList(),
                    cancellationToken);

                for (var i = 0; i < chunk.Length; i++)
                {
                    if (responses[i].StatusCode == HttpStatusCode.NotFound && attempt < NotFoundRetryDelays.Length)
                        notFound.Add(chunk[i]);
                    else
                        await StageRelationshipAsync(chunk[i].Group, chunk[i].Relationship, responses[i], target, cancellationToken);
                }
            }

            if (notFound.Count == 0)
                break;

            _logger.Information("Microsoft Graph import: Graph answered 404 for {Count} relationship(s) of {Collection} it had just returned. Asking again in {Delay}.",
                notFound.Count, target.Collection, NotFoundRetryDelays[attempt]);
            await _client.DelayAsync(NotFoundRetryDelays[attempt], cancellationToken);
            requests = notFound;
        }
    }

    /// <summary>Names objects for the next Delta Import to read again, whatever Graph's changes then report.</summary>
    private void NameToReadAgain(GraphImportTarget target, IEnumerable<string> ids)
    {
        if (!_readAgain.TryGetValue(target.Name, out var named))
            _readAgain[target.Name] = named = [];

        named.AddRange(ids.Where(id => !named.Contains(id, StringComparer.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToList());
    }

    private async Task StageRelationshipAsync(StagedObject group, string relationship, GraphBatchResponse response, GraphImportTarget target,
        CancellationToken cancellationToken)
    {
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            // Still 404 after every wait, for a group Graph had just returned.
            _logger.Warning("Microsoft Graph import: Graph still answers 404 for the {Relationship} of group {GroupId}, which it had just returned. " +
                            "The next Delta Import reads the group again.", relationship, LogSanitiser.Sanitise(group.Id));
            NameToReadAgain(target, [group.Id!]);
            ReportUnreadableRelationship(group, relationship,
                $"Microsoft Graph answered HTTP 404 when asked for the group's {relationship}, as it can for a group just created. The next Delta Import reads the group again.");
            return;
        }

        if (!response.IsSuccess)
        {
            ReportUnreadableRelationship(group, relationship, response.Status == 0
                ? response.Error!
                : $"Microsoft Graph answered HTTP {response.Status} when asked for the group's {relationship}.");
            return;
        }

        var ids = new List<string>();
        var allowed = relationship == GraphSchemaCatalogue.Members ? new[] { UserType, GroupType } : [UserType];
        var page = response.Body?.Deserialize<GraphCollectionPage<JsonElement>>();
        try
        {
            while (page != null)
            {
                // Members JIM does not import (devices, contacts, service principals) are left out: a reference to them
                // could never resolve, and exports change membership one member at a time, so leaving them out never
                // removes them.
                ids.AddRange(page.Value.Where(m => allowed.Contains(ReadString(m, "@odata.type"))).Select(ReadId).Where(id => id != null)!);
                page = page.NextLink == null
                    ? null
                    : await _client.SendJsonAsync<GraphCollectionPage<JsonElement>>(HttpMethod.Get, page.NextLink, null, null, cancellationToken);
            }
        }
        catch (GraphRequestException ex)
        {
            _logger.Warning(ex, "Microsoft Graph import: could not read every {Relationship} of group {GroupId}.", relationship, LogSanitiser.Sanitise(group.Id));
            ReportUnreadableRelationship(group, relationship, LogSanitiser.Sanitise(ex.Message) ?? "");
            return;
        }

        if (ids.Count > 0)
            group.ImportObject.Attributes.Add(Reference(relationship, ids));
    }

    private static void ReportUnreadableRelationship(StagedObject group, string relationship, string reason) =>
        group.ImportObject.AddAttributeValueError(relationship, null,
            $"The group's {relationship} could not be read, so JIM keeps the {relationship} it already holds. {reason}");

    private static ConnectedSystemImportObjectAttribute Reference(string name, List<string> ids) =>
        new() { Name = name, Type = Models.Core.AttributeDataType.Reference, ReferenceValues = ids };

    private static string? ReadId(JsonElement element) => ReadString(element, GraphSchemaCatalogue.Id);

    private static string? ReadString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <param name="Source">The object as Graph answered, for comparing with the change a delta round reported of it.</param>
    private sealed record StagedObject(string? Id, ConnectedSystemImportObject ImportObject, bool HiddenMembership, JsonElement Source);

    /// <summary>An object a Delta Import reads: one a delta round reported, or one the last run named to read again.</summary>
    private sealed class GraphChange(string id)
    {
        public string Id { get; } = id;

        /// <summary>Whether the object's last appearance in the round was its removal.</summary>
        public bool Removed { get; set; }

        /// <summary>What the round reported of the object; null when it was removed, or was not reported by this round.</summary>
        public GraphReportedChange? Reported { get; set; }

        /// <summary>Whether the last run named the object to read again and this round did not report it.</summary>
        public bool CarriedOver { get; init; }
    }

    /// <summary>How the run reads, settled before its first page.</summary>
    /// <param name="FellBack">A Delta Import reading every object because it could not read the changes.</param>
    private sealed record GraphImportPlan(List<GraphImportTarget> Targets, bool ReadsEverything, bool FellBack, List<JimMessage> Warnings);
}
