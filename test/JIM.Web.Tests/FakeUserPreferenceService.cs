// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Collections.Generic;
using System.Threading.Tasks;
using JIM.Web.Services;

namespace JIM.Web.Tests;

/// <summary>
/// In-memory <see cref="IUserPreferenceService"/> stand-in for bUnit component tests. Records the
/// causality preference writes so tests can assert persistence without JS interop.
/// </summary>
public sealed class FakeUserPreferenceService : IUserPreferenceService
{
    /// <summary>
    /// The causality view value returned by <see cref="GetCausalityViewAsync"/>.
    /// </summary>
    public string? StoredCausalityView { get; set; }

    /// <summary>
    /// Every value passed to <see cref="SetCausalityViewAsync"/>, in call order.
    /// </summary>
    public List<string> CausalityViewWrites { get; } = [];

    public Task<int> GetRowsPerPageAsync() => Task.FromResult(10);

    public Task SetRowsPerPageAsync(int rowsPerPage) => Task.CompletedTask;

    public Task<bool> GetNavGroupExpandedAsync(string groupName) => Task.FromResult(false);

    public Task SetNavGroupExpandedAsync(string groupName, bool expanded) => Task.CompletedTask;

    public Task<bool?> GetDarkModeAsync() => Task.FromResult<bool?>(null);

    public Task SetDarkModeAsync(bool isDarkMode) => Task.CompletedTask;

    public Task<bool?> GetDrawerPinnedAsync() => Task.FromResult<bool?>(null);

    public Task SetDrawerPinnedAsync(bool isPinned) => Task.CompletedTask;

    public Task<string?> GetMvaViewModeAsync(string attributeName) => Task.FromResult<string?>(null);

    public Task SetMvaViewModeAsync(string attributeName, string viewMode) => Task.CompletedTask;

    public Task<string?> GetMvoDetailViewModeAsync() => Task.FromResult<string?>(null);

    public Task SetMvoDetailViewModeAsync(string viewMode) => Task.CompletedTask;

    /// <summary>The Inspect view "Group by" value returned by <see cref="GetMvoInspectGroupByAsync"/>.</summary>
    public string? StoredMvoInspectGroupBy { get; set; }

    /// <summary>Every value passed to <see cref="SetMvoInspectGroupByAsync"/>, in call order.</summary>
    public List<string> MvoInspectGroupByWrites { get; } = [];

    public Task<string?> GetMvoInspectGroupByAsync() => Task.FromResult(StoredMvoInspectGroupBy);

    public Task SetMvoInspectGroupByAsync(string groupBy)
    {
        MvoInspectGroupByWrites.Add(groupBy);
        StoredMvoInspectGroupBy = groupBy;
        return Task.CompletedTask;
    }

    /// <summary>
    /// What <see cref="GetTableDenseAsync"/> returns. A test that needs the read to stay pending (to see what a
    /// component shows before the preference arrives) assigns an incomplete task here before rendering.
    /// </summary>
    public Task<bool?> TableDenseRead { get; set; } = Task.FromResult<bool?>(null);

    public Task<bool?> GetTableDenseAsync() => TableDenseRead;

    public Task SetTableDenseAsync(bool isDense) => Task.CompletedTask;

    public Task<bool?> GetCategoryExpandedAsync(int objectTypeId, string categoryName) => Task.FromResult<bool?>(null);

    public Task SetCategoryExpandedAsync(int objectTypeId, string categoryName, bool expanded) => Task.CompletedTask;

    public Task<bool> GetConnectorSpaceColumnVisibleAsync(int connectedSystemId, ConnectorSpaceColumn column) => Task.FromResult(true);

    public Task SetConnectorSpaceColumnVisibleAsync(int connectedSystemId, ConnectorSpaceColumn column, bool visible) => Task.CompletedTask;

    public Task<string?> GetCausalityViewAsync() => Task.FromResult(StoredCausalityView);

    public Task SetCausalityViewAsync(string view)
    {
        CausalityViewWrites.Add(view);
        StoredCausalityView = view;
        return Task.CompletedTask;
    }

    public Task<bool?> GetServiceHealthCollapsedAsync() => Task.FromResult<bool?>(null);

    public Task SetServiceHealthCollapsedAsync(bool collapsed) => Task.CompletedTask;

    /// <summary>The certificate notices this browser has dismissed, as the banner last saved them.</summary>
    public List<string> DismissedCertificateNotices { get; set; } = [];

    public Task<IReadOnlyList<string>> GetDismissedCertificateNoticesAsync() =>
        Task.FromResult<IReadOnlyList<string>>(DismissedCertificateNotices.ToList());

    public Task SetDismissedCertificateNoticesAsync(IReadOnlyCollection<string> keys)
    {
        DismissedCertificateNotices = keys.ToList();
        return Task.CompletedTask;
    }
}
