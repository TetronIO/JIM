// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Activities;

/// <summary>
/// Maps every <see cref="ActivityTargetType"/> to its <see cref="ActivityTargetCategory"/> so the Activities list
/// quick-filter can expand a category into a target-type filter. The map must partition the full enum: a unit test
/// fails the build of any new target type that is not categorised here.
/// </summary>
public static class ActivityTargetTypeCategories
{
    private static readonly Dictionary<ActivityTargetType, ActivityTargetCategory> Map = new()
    {
        { ActivityTargetType.ConnectedSystem, ActivityTargetCategory.Configuration },
        { ActivityTargetType.SynchronisationRule, ActivityTargetCategory.Configuration },
        { ActivityTargetType.ObjectMatchingRule, ActivityTargetCategory.Configuration },
        { ActivityTargetType.MetaverseAttribute, ActivityTargetCategory.Configuration },
        { ActivityTargetType.MetaverseObjectType, ActivityTargetCategory.Configuration },
        { ActivityTargetType.ServiceSetting, ActivityTargetCategory.Configuration },
        { ActivityTargetType.Schedule, ActivityTargetCategory.Configuration },
        { ActivityTargetType.TrustedCertificate, ActivityTargetCategory.Configuration },
        { ActivityTargetType.ApiKey, ActivityTargetCategory.Configuration },
        { ActivityTargetType.Role, ActivityTargetCategory.Configuration },
        { ActivityTargetType.PredefinedSearch, ActivityTargetCategory.Configuration },
        { ActivityTargetType.ConnectorDefinition, ActivityTargetCategory.Configuration },
        // Example Data Sets and Templates are admin-managed configuration; their change history is captured like any
        // other configuration object. A template's data-generation *runs* are a separate operational concern, recorded
        // under the distinct DataGeneration target type (System), so the Configuration filter shows template edits
        // without being polluted by generation runs.
        { ActivityTargetType.ExampleDataSet, ActivityTargetCategory.Configuration },
        { ActivityTargetType.ExampleDataTemplate, ActivityTargetCategory.Configuration },
        { ActivityTargetType.MetaverseObject, ActivityTargetCategory.IdentityData },
        // An administrator setting an account's password changes that account, not JIM's configuration, so it
        // belongs beside the Metaverse Object rather than in the Configuration filter.
        { ActivityTargetType.ConnectedSystemObject, ActivityTargetCategory.IdentityData },
        { ActivityTargetType.PasswordSynchronisation, ActivityTargetCategory.PasswordSynchronisation },
        // Making an account an Exchange recipient changes the account, as setting its password does, but carries no
        // credential, so it sits with identity data rather than in a category of its own (#2021).
        { ActivityTargetType.ExchangeRecipient, ActivityTargetCategory.IdentityData },
        // A SCIM client writing Users and Groups into a Connected System's store changes identity data, not JIM's
        // configuration.
        { ActivityTargetType.ScimRequests, ActivityTargetCategory.IdentityData },
        { ActivityTargetType.ConnectedSystemRunProfile, ActivityTargetCategory.SyncRuns },
        { ActivityTargetType.TemporalScopeReconciliation, ActivityTargetCategory.SyncRuns },
        { ActivityTargetType.MetaverseObjectHousekeeping, ActivityTargetCategory.SyncRuns },
        // Pausing and resuming is about runs, and the Sync Runs filter is where an administrator looks for what
        // happened to them (#1619).
        { ActivityTargetType.Synchronisation, ActivityTargetCategory.SyncRuns },
        { ActivityTargetType.HistoryRetentionCleanup, ActivityTargetCategory.System },
        { ActivityTargetType.System, ActivityTargetCategory.System },
        { ActivityTargetType.SystemInitialisation, ActivityTargetCategory.System },
        { ActivityTargetType.DataGeneration, ActivityTargetCategory.System },
        { ActivityTargetType.NotSet, ActivityTargetCategory.System },
        { ActivityTargetType.Authentication, ActivityTargetCategory.Security }
    };

    /// <summary>
    /// Gets the category a target type belongs to. Throws for a target type missing from the map, so an
    /// uncategorised new enum member fails fast (and is caught by the exhaustiveness unit test).
    /// </summary>
    public static ActivityTargetCategory GetCategory(ActivityTargetType targetType)
    {
        if (Map.TryGetValue(targetType, out var category))
            return category;
        throw new ArgumentOutOfRangeException(nameof(targetType), targetType,
            $"ActivityTargetType '{targetType}' has no category; add it to {nameof(ActivityTargetTypeCategories)}.");
    }

    /// <summary>
    /// Gets all target types belonging to a category, for expanding a category quick-filter into a target-type filter.
    /// </summary>
    public static IReadOnlyCollection<ActivityTargetType> GetTargetTypes(ActivityTargetCategory category)
    {
        return Map.Where(pair => pair.Value == category).Select(pair => pair.Key).ToList();
    }
}
