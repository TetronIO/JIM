// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Resources;
using JIM.Application.Localisation;
using JIM.Application.Utilities;
using JIM.Connectors;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Security;
using JIM.Models.Security.DTOs;
using JIM.Utilities;
using Serilog;

namespace JIM.Application.Servers;

public class SecurityServer
{
    private JimApplication Application { get; }

    internal SecurityServer(JimApplication application)
    {
        Application = application;
    }

    public async Task<List<Role>> GetRolesAsync()
    {
        return await Application.Repository.Security.GetRolesAsync();
    }

    public async Task<List<RoleHeader>> GetRoleHeadersAsync()
    {
        return await Application.Repository.Security.GetRoleHeadersAsync();
    }

    public async Task<Role?> GetRoleAsync(string roleName)
    {
        return await Application.Repository.Security.GetRoleAsync(roleName);
    }

    public async Task<Role?> GetRoleByIdAsync(int roleId)
    {
        return await Application.Repository.Security.GetRoleByIdAsync(roleId);
    }

    public async Task<List<Role>> GetMetaverseObjectRolesAsync(MetaverseObject metaverseObject)
    {
        return await Application.Repository.Security.GetMetaverseObjectRolesAsync(metaverseObject.Id);
    }

    public async Task<List<Role>> GetMetaverseObjectRolesAsync(Guid metaverseObjectId)
    {
        return await Application.Repository.Security.GetMetaverseObjectRolesAsync(metaverseObjectId);
    }

    public async Task<bool> IsObjectInRoleAsync(MetaverseObject metaverseObject, string roleName)
    {
        return await Application.Repository.Security.IsObjectInRoleAsync(metaverseObject.Id, roleName);
    }

    public async Task<List<MetaverseObject>> GetRoleMembersAsync(int roleId)
    {
        return await Application.Repository.Security.GetRoleMembersAsync(roleId);
    }

    #region Roles

    /// <summary>
    /// Creates a new Role definition. Used by seeding today (<see cref="SeedingServer.SeedBuiltInRolesAsync"/>);
    /// admin-editable Role creation arrives with #612 and will reuse this method.
    /// </summary>
    public async Task<Role> CreateRoleAsync(Role role, MetaverseObject? initiatedBy = null, string? changeReason = null, Guid? parentActivityId = null)
    {
        return await CreateRoleCoreAsync(role, changeReason, parentActivityId,
            activity => CreateRoleActivityAsync(activity, initiatedBy),
            r => SetRoleCreated(r, initiatedBy));
    }

    /// <summary>
    /// Creates a new Role definition. API-key initiator overload.
    /// </summary>
    public async Task<Role> CreateRoleAsync(Role role, ApiKey initiatedByApiKey, string? changeReason = null, Guid? parentActivityId = null)
    {
        return await CreateRoleCoreAsync(role, changeReason, parentActivityId,
            activity => Application.Activities.CreateActivityAsync(activity, initiatedByApiKey),
            r => AuditHelper.SetCreated(r, initiatedByApiKey));
    }

    private async Task<Role> CreateRoleCoreAsync(Role role, string? changeReason, Guid? parentActivityId,
        Func<Activity, Task> createActivityAsync, Action<Role> setCreated)
    {
        var activity = new Activity
        {
            TargetName = role.Name,
            TargetType = ActivityTargetType.Role,
            TargetOperationType = ActivityTargetOperationType.Create,
            MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.RoleCreating), role.Name),
            ParentActivityId = parentActivityId
        };
        await createActivityAsync(activity);

        try
        {
            setCreated(role);
            Log.Information("Creating Role '{Name}'", LogSanitiser.Sanitise(role.Name));
            var result = await Application.Repository.Security.CreateRoleAsync(role);

            await CaptureRoleConfigurationChangeAsync(activity, result.Id, changeReason);
            activity.MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.RoleCreated), role.Name);
            await Application.Activities.CompleteActivityAsync(activity);

            return result;
        }
        catch (Exception ex)
        {
            await Application.Activities.FailActivityWithErrorAsync(activity, ex);
            throw;
        }
    }

    /// <summary>
    /// Adds a Metaverse Object as a static member of a Role, identified by the Role's name. The auditable question
    /// for a membership change is "who was in this Role and when", so the Activity targets the Role, not the member.
    /// </summary>
    public async Task AddObjectToRoleAsync(MetaverseObject metaverseObject, string roleName, MetaverseObject? initiatedBy = null, string? changeReason = null)
    {
        await AddObjectToRoleCoreAsync(metaverseObject, roleName, changeReason,
            activity => CreateRoleActivityAsync(activity, initiatedBy));
    }

    /// <summary>
    /// Adds a Metaverse Object as a static member of a Role, identified by the Role's name. API-key initiator overload.
    /// </summary>
    public async Task AddObjectToRoleAsync(MetaverseObject metaverseObject, string roleName, ApiKey initiatedByApiKey, string? changeReason = null)
    {
        await AddObjectToRoleCoreAsync(metaverseObject, roleName, changeReason,
            activity => Application.Activities.CreateActivityAsync(activity, initiatedByApiKey));
    }

    private async Task AddObjectToRoleCoreAsync(MetaverseObject metaverseObject, string roleName, string? changeReason,
        Func<Activity, Task> createActivityAsync)
    {
        var memberName = metaverseObject.NameOrId;

        var activity = new Activity
        {
            TargetName = roleName,
            TargetType = ActivityTargetType.Role,
            TargetOperationType = ActivityTargetOperationType.Update,
            MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.RoleAddingMember), memberName, roleName)
        };
        await createActivityAsync(activity);

        try
        {
            Log.Information("Adding '{MemberName}' to Role '{RoleName}'", LogSanitiser.Sanitise(memberName), LogSanitiser.Sanitise(roleName));
            await Application.Repository.Security.AddObjectToRoleAsync(metaverseObject.Id, roleName);

            // The membership mutator is keyed by name, but configuration-change capture is int-keyed, so the Role
            // must be resolved by name after the change to recover its id.
            var role = await Application.Repository.Security.GetRoleAsync(roleName);
            if (role != null)
                await CaptureRoleConfigurationChangeAsync(activity, role.Id, changeReason);

            activity.MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.RoleMemberAdded), memberName, roleName);
            await Application.Activities.CompleteActivityAsync(activity);
        }
        catch (Exception ex)
        {
            await Application.Activities.FailActivityWithErrorAsync(activity, ex);
            throw;
        }
    }

    /// <summary>
    /// Adds a Metaverse Object as a static member of a Role, identified by the Role's id.
    /// </summary>
    public async Task AddObjectToRoleByIdAsync(Guid objectId, int roleId, MetaverseObject? initiatedBy = null, string? changeReason = null)
    {
        await AddObjectToRoleByIdCoreAsync(objectId, roleId, changeReason,
            activity => CreateRoleActivityAsync(activity, initiatedBy));
    }

    /// <summary>
    /// Adds a Metaverse Object as a static member of a Role, identified by the Role's id. API-key initiator overload.
    /// </summary>
    public async Task AddObjectToRoleByIdAsync(Guid objectId, int roleId, ApiKey initiatedByApiKey, string? changeReason = null)
    {
        await AddObjectToRoleByIdCoreAsync(objectId, roleId, changeReason,
            activity => Application.Activities.CreateActivityAsync(activity, initiatedByApiKey));
    }

    private async Task AddObjectToRoleByIdCoreAsync(Guid objectId, int roleId, string? changeReason, Func<Activity, Task> createActivityAsync)
    {
        var roleName = await ResolveRoleNameAsync(roleId);
        var memberName = await ResolveMemberNameAsync(objectId);

        var activity = new Activity
        {
            TargetName = roleName,
            TargetType = ActivityTargetType.Role,
            TargetOperationType = ActivityTargetOperationType.Update,
            MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.RoleAddingMember), memberName, roleName)
        };
        await createActivityAsync(activity);

        try
        {
            Log.Information("Adding '{MemberName}' to Role '{RoleName}' (ID: {RoleId})", LogSanitiser.Sanitise(memberName), LogSanitiser.Sanitise(roleName), roleId);
            await Application.Repository.Security.AddObjectToRoleByIdAsync(objectId, roleId);

            await CaptureRoleConfigurationChangeAsync(activity, roleId, changeReason);
            activity.MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.RoleMemberAdded), memberName, roleName);
            await Application.Activities.CompleteActivityAsync(activity);
        }
        catch (Exception ex)
        {
            await Application.Activities.FailActivityWithErrorAsync(activity, ex);
            throw;
        }
    }

    /// <summary>
    /// Removes a Metaverse Object as a static member of a Role.
    /// </summary>
    public async Task RemoveObjectFromRoleAsync(Guid objectId, int roleId, MetaverseObject? initiatedBy = null, string? changeReason = null)
    {
        await RemoveObjectFromRoleCoreAsync(objectId, roleId, changeReason,
            activity => CreateRoleActivityAsync(activity, initiatedBy));
    }

    /// <summary>
    /// Removes a Metaverse Object as a static member of a Role. API-key initiator overload.
    /// </summary>
    public async Task RemoveObjectFromRoleAsync(Guid objectId, int roleId, ApiKey initiatedByApiKey, string? changeReason = null)
    {
        await RemoveObjectFromRoleCoreAsync(objectId, roleId, changeReason,
            activity => Application.Activities.CreateActivityAsync(activity, initiatedByApiKey));
    }

    private async Task RemoveObjectFromRoleCoreAsync(Guid objectId, int roleId, string? changeReason, Func<Activity, Task> createActivityAsync)
    {
        var roleName = await ResolveRoleNameAsync(roleId);
        var memberName = await ResolveMemberNameAsync(objectId);

        var activity = new Activity
        {
            TargetName = roleName,
            TargetType = ActivityTargetType.Role,
            TargetOperationType = ActivityTargetOperationType.Update,
            MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.RoleRemovingMember), memberName, roleName)
        };
        await createActivityAsync(activity);

        try
        {
            Log.Information("Removing '{MemberName}' from Role '{RoleName}' (ID: {RoleId})", LogSanitiser.Sanitise(memberName), LogSanitiser.Sanitise(roleName), roleId);
            await Application.Repository.Security.RemoveObjectFromRoleAsync(objectId, roleId);

            await CaptureRoleConfigurationChangeAsync(activity, roleId, changeReason);
            activity.MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.RoleMemberRemoved), memberName, roleName);
            await Application.Activities.CompleteActivityAsync(activity);
        }
        catch (Exception ex)
        {
            await Application.Activities.FailActivityWithErrorAsync(activity, ex);
            throw;
        }
    }

    /// <summary>
    /// Resolves a Role's name for use in an Activity's target/message, falling back to a placeholder when the Role
    /// cannot be found (the subsequent repository mutation call still surfaces the real failure via its own
    /// exception, which fails the Activity).
    /// </summary>
    private async Task<string> ResolveRoleNameAsync(int roleId)
    {
        var role = await Application.Repository.Security.GetRoleByIdAsync(roleId);
        return role?.Name ?? $"Unknown (ID: {roleId})";
    }

    /// <summary>
    /// Resolves a Metaverse Object's display name for use in a Role membership Activity's message, falling back to a
    /// placeholder when the object cannot be found. See <see cref="ResolveRoleNameAsync"/> for why a fallback (not a
    /// thrown exception) is used here.
    /// </summary>
    private async Task<string> ResolveMemberNameAsync(Guid objectId)
    {
        var member = await Application.Metaverse.GetMetaverseObjectAsync(objectId);
        return member?.NameOrId ?? $"Unknown (ID: {objectId})";
    }

    /// <summary>
    /// Creates the audit Activity for a Role change attributed to <paramref name="initiatedBy"/>, or to the System
    /// principal when no user is supplied. Role creation happens exclusively through seeding today, and a membership
    /// change can originate from the AuthServer initial-admin bootstrap/retention path, neither of which has a
    /// distinct initiator to attribute the change to; the same rationale as <c>CreateApiKeyActivityAsync</c> below.
    /// </summary>
    private Task CreateRoleActivityAsync(Activity activity, MetaverseObject? initiatedBy) =>
        initiatedBy == null
            ? Application.Activities.CreateSystemActivityAsync(activity)
            : Application.Activities.CreateActivityAsync(activity, initiatedBy);

    /// <summary>
    /// Stamps Created audit fields for a Role, falling back to system attribution when no user is supplied. See
    /// <see cref="CreateRoleActivityAsync"/> for why the fallback is needed here.
    /// </summary>
    private static void SetRoleCreated(Role role, MetaverseObject? initiatedBy)
    {
        if (initiatedBy == null)
            AuditHelper.SetCreatedBySystem(role);
        else
            AuditHelper.SetCreated(role, initiatedBy);
    }

    /// <summary>
    /// Captures a versioned, metadata-only configuration snapshot of a Role (its definition and static membership)
    /// onto its audit Activity via the shared ConfigurationChangeCaptureService. The Role is reloaded so the snapshot
    /// reflects persisted truth, including current membership; call it after the change has been persisted. Shared
    /// by Role definition creation and Role membership changes, since both are configuration changes to the same
    /// Role.
    /// </summary>
    private async Task CaptureRoleConfigurationChangeAsync(Activity activity, int roleId, string? changeReason)
    {
        await Application.ConfigurationChangeCapture.CaptureChangeAsync(activity, changeReason,
            ActivityTargetType.Role, roleId,
            async hashKey =>
            {
                var persisted = await Application.Repository.Security.GetRoleByIdAsync(roleId);
                return persisted == null ? null : Application.ConfigurationSnapshots.CreateSnapshot(persisted, hashKey);
            },
            $"Role {roleId}");
    }

    /// <summary>
    /// Records a System-attributed Create Activity and version-1 baseline snapshot for a built-in Role, grouped under
    /// the seeding pass's parent Activity. Used to restore the built-in Roles' baselines after a factory reset, which
    /// truncates the Activities table but preserves the built-in Roles (so their creation baseline is otherwise lost);
    /// see <see cref="SeedingServer.RebaselineBuiltInConfigurationAsync"/>. A missing Role is a safe no-op via the
    /// capture guard (the snapshot builder returns null).
    /// </summary>
    internal async Task RecordSeededRoleBaselineAsync(int roleId, string roleName, Guid parentActivityId)
    {
        var activity = new Activity
        {
            TargetName = roleName,
            TargetType = ActivityTargetType.Role,
            TargetOperationType = ActivityTargetOperationType.Create,
            ParentActivityId = parentActivityId,
            MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.CreatedBuiltInRole), roleName)
        };
        await Application.Activities.CreateSystemActivityAsync(activity);

        try
        {
            await CaptureRoleConfigurationChangeAsync(activity, roleId, "Built-in Role created automatically by JIM.");
            await Application.Activities.CompleteActivityAsync(activity);
        }
        catch (Exception ex)
        {
            await Application.Activities.FailActivityWithErrorAsync(activity, ex);
            throw;
        }
    }

    #endregion

    #region API Keys

    /// <summary>
    /// Gets all API keys.
    /// </summary>
    public async Task<List<ApiKey>> GetApiKeysAsync()
    {
        return await Application.Repository.ApiKeys.GetAllAsync();
    }

    /// <summary>
    /// Gets an API key by its ID.
    /// </summary>
    public async Task<ApiKey?> GetApiKeyAsync(Guid id)
    {
        return await Application.Repository.ApiKeys.GetByIdAsync(id);
    }

    /// <summary>
    /// Finds the API key a secret belongs to, whichever algorithm its stored hash was made with. Used for
    /// authentication.
    /// </summary>
    /// <returns>The key, or null when no key has this secret.</returns>
    /// <exception cref="InvalidOperationException">More than one key has this secret, so neither can be trusted.</exception>
    public async Task<ApiKey?> FindApiKeyAsync(string secret)
    {
        var matches = await Application.Repository.ApiKeys.GetByHashesAsync(ApiKeyMaterial.CandidateHashes(secret));
        return matches.Count switch
        {
            0 => null,
            1 => matches[0],
            // A random 256-bit secret cannot collide by chance, so two matches mean something stored one secret
            // twice. Authenticating as either would be a guess, so refuse and name the keys for the administrator.
            _ => throw new InvalidOperationException(
                $"{matches.Count} API keys have the same secret ({string.Join(", ", matches.Select(k => k.KeyPrefix))}); delete all but one.")
        };
    }

    /// <summary>
    /// Rewrites an API key's stored hash with <see cref="ApiKeyMaterial.CurrentHashAlgorithm"/> when it was made with an
    /// older algorithm, using the secret the key was just presented with. Called after the key authenticates, so keys
    /// move to the current algorithm as they are used, without being reissued.
    /// </summary>
    /// <param name="apiKey">The key, as found by <see cref="FindApiKeyAsync"/>.</param>
    /// <param name="secret">The secret it was presented with.</param>
    /// <returns>Whether the stored hash was rewritten; false when it was already current, or another request rewrote it
    /// first.</returns>
    /// <exception cref="ArgumentException">The secret is not this key's.</exception>
    public async Task<bool> UpgradeApiKeyHashAsync(ApiKey apiKey, string secret)
    {
        if (!ApiKeyMaterial.NeedsRehash(apiKey.KeyHash))
            return false;

        // Never write a hash the key was not found by: that would replace a working credential with another secret's.
        if (!ApiKeyMaterial.CandidateHashes(secret).Contains(apiKey.KeyHash, StringComparer.Ordinal))
            throw new ArgumentException("The secret is not this API key's.", nameof(secret));

        var newHash = ApiKeyMaterial.Hash(secret);
        if (!await Application.Repository.ApiKeys.UpgradeKeyHashAsync(apiKey.Id, apiKey.KeyHash, newHash))
            return false;

        Log.Information("UpgradeApiKeyHashAsync: Moved API key (prefix: {KeyPrefix}) from {OldAlgorithm} to {NewAlgorithm}.",
            apiKey.KeyPrefix, ApiKeyMaterial.AlgorithmOf(apiKey.KeyHash), ApiKeyMaterial.CurrentHashAlgorithm);
        apiKey.KeyHash = newHash;
        return true;
    }

    /// <summary>
    /// How long the infrastructure API key works after JIM creates or renews it.
    /// </summary>
    public static readonly TimeSpan InfrastructureApiKeyLifetime = TimeSpan.FromHours(24);

    /// <summary>
    /// Makes sure the infrastructure API key named by the JIM_INFRASTRUCTURE_API_KEY environment variable can be used,
    /// called at every JIM.Web startup. Creates the key with the Administrator role when none has this secret, and
    /// renews its expiry when it has expired, so that restarting JIM always restores a working recovery key (for
    /// example after a Factory Reset removed every administrator). A key an administrator disabled stays disabled,
    /// and a key that has not yet expired, or never expires, is left as it is.
    /// </summary>
    /// <param name="secret">The key's secret, the environment variable's value.</param>
    public async Task<InfrastructureApiKeyOutcome> EnsureInfrastructureApiKeyAsync(string secret)
    {
        var existingKey = await FindApiKeyAsync(secret);
        if (existingKey != null)
        {
            await UpgradeApiKeyHashAsync(existingKey, secret);

            if (!existingKey.IsEnabled)
                return InfrastructureApiKeyOutcome.Disabled;

            if (existingKey.ExpiresAt == null || existingKey.ExpiresAt > DateTime.UtcNow)
                return InfrastructureApiKeyOutcome.Unchanged;

            existingKey.ExpiresAt = DateTime.UtcNow.Add(InfrastructureApiKeyLifetime);
            await UpdateApiKeyAsync(existingKey, changeReason: "Renewed at startup from the JIM_INFRASTRUCTURE_API_KEY environment variable");
            return InfrastructureApiKeyOutcome.Renewed;
        }

        var adminRole = await GetRoleAsync(Constants.BuiltInRoles.Administrator);
        if (adminRole == null)
            return InfrastructureApiKeyOutcome.AdministratorRoleMissing;

        var apiKey = new ApiKey
        {
            // random-id: an API key's id; kept unguessable, as nothing about a credential should be inferable
            Id = Guid.NewGuid(),
            Name = "Infrastructure Key",
            Description = "Auto-created from the JIM_INFRASTRUCTURE_API_KEY environment variable. It works for 24 hours, and restarting JIM renews it once it has expired.",
            KeyHash = ApiKeyMaterial.Hash(secret),
            KeyPrefix = secret[..12],
            ExpiresAt = DateTime.UtcNow.Add(InfrastructureApiKeyLifetime),
            IsEnabled = true,
            IsInfrastructureKey = true,
            Roles = [adminRole]
        };
        await CreateApiKeyAsync(apiKey);
        return InfrastructureApiKeyOutcome.Created;
    }

    /// <summary>
    /// How long a SCIM client's key works when no expiry is asked for.
    /// </summary>
    public static readonly TimeSpan ScopedApiKeyDefaultLifetime = TimeSpan.FromDays(365);

    /// <summary>
    /// The longest a SCIM client's key may work. A scoped key always expires, so a leaked secret has a bounded life.
    /// </summary>
    public static readonly TimeSpan ScopedApiKeyMaximumLifetime = TimeSpan.FromDays(730);

    /// <summary>
    /// How many keys a Connected System may have that can be used at once: two, so a SCIM client's key can be
    /// rotated with an overlap, and no more, so a forgotten key cannot linger beside its replacement.
    /// </summary>
    public const int MaximumActiveScopedApiKeys = 2;

    /// <summary>
    /// The keys scoped to a Connected System's SCIM 2.0 Service Provider endpoint, usable or not, so an administrator
    /// can see each one's expiry and last use and tell when an old key has gone quiet after a rotation.
    /// </summary>
    public async Task<List<ApiKey>> GetScimServiceProviderKeysAsync(int connectedSystemId)
    {
        return await Application.Repository.ApiKeys.GetByScopeConnectedSystemAsync(connectedSystemId);
    }

    /// <summary>
    /// Mints a key for a SCIM client to call the SCIM 2.0 Service Provider endpoint of one Connected System. The key
    /// carries no roles, so it opens nothing else in JIM, and always expires.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System, which must use the SCIM 2.0 Service Provider Connector.</param>
    /// <param name="name">The key's name.</param>
    /// <param name="description">The key's description, if any.</param>
    /// <param name="expiresAt">When the key stops working; a year from now when null, and at most two years.</param>
    /// <param name="initiatedBy">Who is minting it.</param>
    /// <param name="changeReason">Why, for the configuration change history.</param>
    /// <exception cref="ArgumentException">The Connected System does not exist or uses another Connector, or the expiry is in the past or beyond two years.</exception>
    /// <exception cref="InvalidOperationException">The Connected System already has two keys that can be used.</exception>
    public async Task<CreatedApiKey> CreateScimServiceProviderKeyAsync(int connectedSystemId, string name, string? description,
        DateTime? expiresAt, MetaverseObject? initiatedBy, string? changeReason = null)
    {
        var (apiKey, secret) = await PrepareScimServiceProviderKeyAsync(connectedSystemId, name, description, expiresAt);
        var created = await CreateApiKeyCoreAsync(apiKey, changeReason,
            activity => CreateApiKeyActivityAsync(activity, initiatedBy),
            key => SetApiKeyCreated(key, initiatedBy));
        return new CreatedApiKey(created, secret);
    }

    /// <summary>
    /// Mints a key for a SCIM client to call the SCIM 2.0 Service Provider endpoint of one Connected System.
    /// API-key initiator overload; see the other overload for the rules.
    /// </summary>
    public async Task<CreatedApiKey> CreateScimServiceProviderKeyAsync(int connectedSystemId, string name, string? description,
        DateTime? expiresAt, ApiKey initiatedByApiKey, string? changeReason = null)
    {
        var (apiKey, secret) = await PrepareScimServiceProviderKeyAsync(connectedSystemId, name, description, expiresAt);
        var created = await CreateApiKeyCoreAsync(apiKey, changeReason,
            activity => Application.Activities.CreateActivityAsync(activity, initiatedByApiKey),
            key => AuditHelper.SetCreated(key, initiatedByApiKey));
        return new CreatedApiKey(created, secret);
    }

    private async Task<(ApiKey Key, string Secret)> PrepareScimServiceProviderKeyAsync(int connectedSystemId, string name,
        string? description, DateTime? expiresAt)
    {
        var connectedSystem = await Application.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId)
            ?? throw new ArgumentException($"Connected System {connectedSystemId} was not found.", nameof(connectedSystemId));
        if (connectedSystem.ConnectorDefinition?.Name != ConnectorConstants.ScimServiceProviderConnectorName)
            throw new ArgumentException(
                $"Connected System '{connectedSystem.Name}' does not use the {ConnectorConstants.ScimServiceProviderConnectorName}, so it has no SCIM endpoint to call.",
                nameof(connectedSystemId));

        var now = DateTime.UtcNow;
        var expiry = expiresAt ?? now.Add(ScopedApiKeyDefaultLifetime);
        ValidateScopedKeyExpiry(expiry, now);
        await EnsureRoomForActiveScopedKeyAsync(connectedSystemId, now, excludingId: null);

        var (secret, keyPrefix) = ApiKeyMaterial.Generate();
        var apiKey = new ApiKey
        {
            // random-id: an API key's id; kept unguessable, as nothing about a credential should be inferable
            Id = Guid.NewGuid(),
            Name = name,
            Description = description,
            KeyHash = ApiKeyMaterial.Hash(secret),
            KeyPrefix = keyPrefix,
            ExpiresAt = expiry,
            IsEnabled = true,
            Scope = ApiKeyScope.ScimServiceProvider,
            ScopeConnectedSystemId = connectedSystemId
        };
        return (apiKey, secret);
    }

    private static void ValidateScopedKeyExpiry(DateTime? expiresAt, DateTime now)
    {
        if (expiresAt == null)
            throw new ArgumentException("A SCIM client's key must expire.", nameof(expiresAt));
        if (expiresAt <= now)
            throw new ArgumentException("A SCIM client's key cannot expire in the past.", nameof(expiresAt));
        if (expiresAt > now.Add(ScopedApiKeyMaximumLifetime))
            throw new ArgumentException(
                $"A SCIM client's key can work for at most {ScopedApiKeyMaximumLifetime.TotalDays:0} days.", nameof(expiresAt));
    }

    private async Task EnsureRoomForActiveScopedKeyAsync(int connectedSystemId, DateTime now, Guid? excludingId)
    {
        if (await Application.Repository.ApiKeys.CountActiveScopedKeysAsync(connectedSystemId, now, excludingId) >= MaximumActiveScopedApiKeys)
            throw new InvalidOperationException(
                "This Connected System already has two keys that can be used. Disable or delete one before adding another.");
    }

    /// <summary>
    /// Refuses a scope on the generic create path: a scoped key is minted only by
    /// <see cref="CreateScimServiceProviderKeyAsync(int, string, string?, DateTime?, MetaverseObject?, string?)"/>,
    /// which enforces its rules.
    /// </summary>
    private static void RefuseScope(ApiKey apiKey)
    {
        if (apiKey.Scope != ApiKeyScope.None || apiKey.ScopeConnectedSystemId != null)
            throw new ArgumentException("A scoped API key can only be created for its purpose, such as a SCIM client's key.", nameof(apiKey));
    }

    /// <summary>
    /// Checks an update against the key as stored: no key's scope can change, and a scoped key keeps no roles, always
    /// expires within the cap, and cannot become a third key that can be used on its Connected System.
    /// </summary>
    private async Task ValidateApiKeyUpdateAsync(ApiKey apiKey)
    {
        var stored = await Application.Repository.ApiKeys.GetByIdAsync(apiKey.Id)
            ?? throw new ArgumentException($"API key not found: {apiKey.Id}", nameof(apiKey));

        if (apiKey.Scope != stored.Scope || apiKey.ScopeConnectedSystemId != stored.ScopeConnectedSystemId)
            throw new ArgumentException("An API key's scope cannot be changed.", nameof(apiKey));

        if (stored.ScopeConnectedSystemId is not { } connectedSystemId)
            return;

        if (apiKey.Roles.Count > 0)
            throw new ArgumentException("A SCIM client's key cannot be given roles.", nameof(apiKey));

        var now = DateTime.UtcNow;
        // An expiry left as it was is not re-checked, so an expired key can still be renamed or disabled.
        if (apiKey.ExpiresAt != stored.ExpiresAt)
            ValidateScopedKeyExpiry(apiKey.ExpiresAt, now);

        if (apiKey.IsEnabled && apiKey.ExpiresAt > now)
            await EnsureRoomForActiveScopedKeyAsync(connectedSystemId, now, excludingId: apiKey.Id);
    }

    /// <summary>
    /// Creates a new API key.
    /// </summary>
    public async Task<ApiKey> CreateApiKeyAsync(ApiKey apiKey, MetaverseObject? initiatedBy = null, string? changeReason = null)
    {
        RefuseScope(apiKey);
        return await CreateApiKeyCoreAsync(apiKey, changeReason,
            activity => CreateApiKeyActivityAsync(activity, initiatedBy),
            key => SetApiKeyCreated(key, initiatedBy));
    }

    /// <summary>
    /// Creates a new API key. API-key initiator overload.
    /// </summary>
    public async Task<ApiKey> CreateApiKeyAsync(ApiKey apiKey, ApiKey initiatedByApiKey, string? changeReason = null)
    {
        RefuseScope(apiKey);
        return await CreateApiKeyCoreAsync(apiKey, changeReason,
            activity => Application.Activities.CreateActivityAsync(activity, initiatedByApiKey),
            key => AuditHelper.SetCreated(key, initiatedByApiKey));
    }

    private async Task<ApiKey> CreateApiKeyCoreAsync(ApiKey apiKey, string? changeReason,
        Func<Activity, Task> createActivityAsync, Action<ApiKey> setCreated)
    {
        var activity = new Activity
        {
            TargetName = apiKey.Name,
            TargetType = ActivityTargetType.ApiKey,
            TargetOperationType = ActivityTargetOperationType.Create,
            MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.ApiKeyCreating), apiKey.Name)
        };
        await createActivityAsync(activity);

        try
        {
            setCreated(apiKey);
            Log.Information("Creating API key '{Name}' (ID: {Id})", LogSanitiser.Sanitise(apiKey.Name), apiKey.Id);
            var result = await Application.Repository.ApiKeys.CreateAsync(apiKey);

            await CaptureConfigurationChangeAsync(activity, result.Id, changeReason);
            activity.MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.ApiKeyCreated), apiKey.Name);
            await Application.Activities.CompleteActivityAsync(activity);

            return result;
        }
        catch (Exception ex)
        {
            await Application.Activities.FailActivityWithErrorAsync(activity, ex);
            throw;
        }
    }

    /// <summary>
    /// Updates an existing API key.
    /// </summary>
    public async Task<ApiKey> UpdateApiKeyAsync(ApiKey apiKey, MetaverseObject? initiatedBy = null, string? changeReason = null)
    {
        return await UpdateApiKeyCoreAsync(apiKey, changeReason,
            activity => CreateApiKeyActivityAsync(activity, initiatedBy),
            key => SetApiKeyUpdated(key, initiatedBy));
    }

    /// <summary>
    /// Updates an existing API key. API-key initiator overload.
    /// </summary>
    public async Task<ApiKey> UpdateApiKeyAsync(ApiKey apiKey, ApiKey initiatedByApiKey, string? changeReason = null)
    {
        return await UpdateApiKeyCoreAsync(apiKey, changeReason,
            activity => Application.Activities.CreateActivityAsync(activity, initiatedByApiKey),
            key => AuditHelper.SetUpdated(key, initiatedByApiKey));
    }

    private async Task<ApiKey> UpdateApiKeyCoreAsync(ApiKey apiKey, string? changeReason,
        Func<Activity, Task> createActivityAsync, Action<ApiKey> setUpdated)
    {
        await ValidateApiKeyUpdateAsync(apiKey);

        var activity = new Activity
        {
            TargetName = apiKey.Name,
            TargetType = ActivityTargetType.ApiKey,
            TargetOperationType = ActivityTargetOperationType.Update,
            MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.ApiKeyUpdating), apiKey.Name)
        };
        await createActivityAsync(activity);

        try
        {
            setUpdated(apiKey);
            Log.Information("Updating API key '{Name}' (ID: {Id})", LogSanitiser.Sanitise(apiKey.Name), apiKey.Id);
            var result = await Application.Repository.ApiKeys.UpdateAsync(apiKey);

            await CaptureConfigurationChangeAsync(activity, result.Id, changeReason);
            activity.MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.ApiKeyUpdated), apiKey.Name);
            await Application.Activities.CompleteActivityAsync(activity);

            return result;
        }
        catch (Exception ex)
        {
            await Application.Activities.FailActivityWithErrorAsync(activity, ex);
            throw;
        }
    }

    /// <summary>
    /// Deletes an API key.
    /// </summary>
    public async Task DeleteApiKeyAsync(Guid id, MetaverseObject? initiatedBy = null, string? changeReason = null)
    {
        await DeleteApiKeyCoreAsync(id, changeReason,
            activity => CreateApiKeyActivityAsync(activity, initiatedBy));
    }

    /// <summary>
    /// Deletes an API key. API-key initiator overload.
    /// </summary>
    public async Task DeleteApiKeyAsync(Guid id, ApiKey initiatedByApiKey, string? changeReason = null)
    {
        await DeleteApiKeyCoreAsync(id, changeReason,
            activity => Application.Activities.CreateActivityAsync(activity, initiatedByApiKey));
    }

    private async Task DeleteApiKeyCoreAsync(Guid id, string? changeReason, Func<Activity, Task> createActivityAsync)
    {
        var apiKey = await Application.Repository.ApiKeys.GetByIdAsync(id);
        var apiKeyName = apiKey?.Name ?? $"Unknown (ID: {id})";

        var activity = new Activity
        {
            TargetName = apiKeyName,
            TargetType = ActivityTargetType.ApiKey,
            TargetOperationType = ActivityTargetOperationType.Delete,
            MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.ApiKeyDeleting), apiKeyName)
        };
        await createActivityAsync(activity);

        try
        {
            if (apiKey != null)
            {
                Log.Information("Deleting API key '{Name}' (ID: {Id})", LogSanitiser.Sanitise(apiKey.Name), id);
                await CaptureConfigurationDeletionAsync(activity, apiKey, changeReason);
            }

            await Application.Repository.ApiKeys.DeleteAsync(id);

            activity.MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.ApiKeyDeleted), apiKeyName);
            await Application.Activities.CompleteActivityAsync(activity);
        }
        catch (Exception ex)
        {
            await Application.Activities.FailActivityWithErrorAsync(activity, ex);
            throw;
        }
    }

    /// <summary>
    /// Records usage of an API key (updates last used timestamp and IP). Deliberately records no Activity and
    /// captures no configuration snapshot: usage tracking is operational state, not a configuration change.
    /// </summary>
    public async Task RecordApiKeyUsageAsync(Guid id, string? ipAddress)
    {
        await Application.Repository.ApiKeys.RecordUsageAsync(id, ipAddress);
    }

    /// <summary>
    /// Creates the audit Activity for an API Key change attributed to <paramref name="initiatedBy"/>, or to the
    /// System principal when no user is supplied. Unlike the Trusted Certificate and other Phase 4 configuration
    /// types, API Keys are genuinely created with no principal available in one supported path (the JIM.Web
    /// bootstrap creates the infrastructure key before any session exists), so the null case must fall back to a
    /// system-attributed Activity rather than attempt (and fail) to attribute it to an absent user.
    /// </summary>
    private Task CreateApiKeyActivityAsync(Activity activity, MetaverseObject? initiatedBy) =>
        initiatedBy == null
            ? Application.Activities.CreateSystemActivityAsync(activity)
            : Application.Activities.CreateActivityAsync(activity, initiatedBy);

    /// <summary>
    /// Stamps Created audit fields for an API Key, falling back to system attribution when no user is supplied. See
    /// <see cref="CreateApiKeyActivityAsync"/> for why the fallback is needed here.
    /// </summary>
    private static void SetApiKeyCreated(ApiKey apiKey, MetaverseObject? initiatedBy)
    {
        if (initiatedBy == null)
            AuditHelper.SetCreatedBySystem(apiKey);
        else
            AuditHelper.SetCreated(apiKey, initiatedBy);
    }

    /// <summary>
    /// Stamps LastUpdated audit fields for an API Key, falling back to system attribution when no user is supplied.
    /// See <see cref="CreateApiKeyActivityAsync"/> for why the fallback is needed here.
    /// </summary>
    private static void SetApiKeyUpdated(ApiKey apiKey, MetaverseObject? initiatedBy)
    {
        if (initiatedBy == null)
            AuditHelper.SetUpdatedBySystem(apiKey);
        else
            AuditHelper.SetUpdated(apiKey, initiatedBy);
    }

    /// <summary>
    /// Captures a versioned, metadata-only configuration snapshot of an API Key onto its audit Activity via the
    /// shared ConfigurationChangeCaptureService (which owns the toggle, dedupe-guard, versioning and best-effort
    /// behaviours). The key is reloaded so the snapshot reflects persisted truth, including its Role assignments;
    /// call it after the change has been persisted.
    /// </summary>
    private async Task CaptureConfigurationChangeAsync(Activity activity, Guid apiKeyId, string? changeReason)
    {
        await Application.ConfigurationChangeCapture.CaptureChangeAsync(activity, changeReason,
            ActivityTargetType.ApiKey, apiKeyId,
            async hashKey =>
            {
                var persisted = await Application.Repository.ApiKeys.GetByIdAsync(apiKeyId);
                return persisted == null ? null : Application.ConfigurationSnapshots.CreateSnapshot(persisted, hashKey);
            },
            $"API Key {apiKeyId}");
    }

    /// <summary>
    /// Captures a tombstone snapshot of an API Key onto its delete Activity, before the key is removed. Matching the
    /// other configuration types' deletion behaviour, this does not set <see cref="Activity.ApiKeyId"/> or a
    /// version: the key is deleted before the Activity completes, so the Activity is left unlinked and the snapshot
    /// is surfaced via the Activity itself rather than the object's history.
    /// </summary>
    private async Task CaptureConfigurationDeletionAsync(Activity activity, ApiKey apiKey, string? changeReason)
    {
        await Application.ConfigurationChangeCapture.CaptureDeletionAsync(activity, changeReason,
            hashKey => Task.FromResult<ConfigurationSnapshot?>(Application.ConfigurationSnapshots.CreateSnapshot(apiKey, hashKey)),
            $"API Key {apiKey.Id}");
    }

    #endregion
}