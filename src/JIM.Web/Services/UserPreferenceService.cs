// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Text.Json;
using Microsoft.JSInterop;

namespace JIM.Web.Services;

/// <summary>
/// Service for managing user preferences stored in browser localStorage.
/// </summary>
public interface IUserPreferenceService
{
    /// <summary>
    /// Gets the user's preferred rows per page setting for pagination controls.
    /// </summary>
    /// <returns>The preferred page size, or the default (10) if not set or invalid.</returns>
    Task<int> GetRowsPerPageAsync();

    /// <summary>
    /// Sets the user's preferred rows per page setting for pagination controls.
    /// </summary>
    /// <param name="rowsPerPage">The page size to store. Must be a valid option (10, 25, 50, or 100).</param>
    Task SetRowsPerPageAsync(int rowsPerPage);

    /// <summary>
    /// Gets the expanded state for a navigation menu group.
    /// </summary>
    /// <param name="groupName">The name of the nav group (e.g., "users", "groups", "admin").</param>
    /// <returns>True if the group was previously expanded, false otherwise.</returns>
    Task<bool> GetNavGroupExpandedAsync(string groupName);

    /// <summary>
    /// Sets the expanded state for a navigation menu group.
    /// </summary>
    /// <param name="groupName">The name of the nav group (e.g., "users", "groups", "admin").</param>
    /// <param name="expanded">Whether the group is expanded.</param>
    Task SetNavGroupExpandedAsync(string groupName, bool expanded);

    /// <summary>
    /// Gets the user's dark mode preference.
    /// </summary>
    /// <returns>True if the user chose dark mode, false if light mode, null if no preference saved (use system default).</returns>
    Task<bool?> GetDarkModeAsync();

    /// <summary>
    /// Sets the user's dark mode preference.
    /// </summary>
    /// <param name="isDarkMode">Whether dark mode is enabled.</param>
    Task SetDarkModeAsync(bool isDarkMode);

    /// <summary>
    /// Gets the user's drawer pinned preference.
    /// </summary>
    /// <returns>True if the user pinned the drawer, false if unpinned, null if no preference saved (use screen size default).</returns>
    Task<bool?> GetDrawerPinnedAsync();

    /// <summary>
    /// Sets the user's drawer pinned preference.
    /// </summary>
    /// <param name="isPinned">Whether the drawer is pinned open.</param>
    Task SetDrawerPinnedAsync(bool isPinned);

    /// <summary>
    /// Gets the user's preferred MVA (multi-valued attribute) view mode for a specific attribute.
    /// </summary>
    /// <param name="attributeName">The attribute name (e.g., "Static Members").</param>
    /// <returns>"table", "chipset", or "list"; null if no preference (use rendering hint default).</returns>
    Task<string?> GetMvaViewModeAsync(string attributeName);

    /// <summary>
    /// Sets the user's preferred MVA view mode for a specific attribute.
    /// </summary>
    /// <param name="attributeName">The attribute name.</param>
    /// <param name="viewMode">"table", "chipset", or "list".</param>
    Task SetMvaViewModeAsync(string attributeName, string viewMode);

    /// <summary>
    /// Gets the user's preferred MVO detail view mode (form or table).
    /// </summary>
    /// <returns>"form" or "table"; null if no preference (default to form).</returns>
    Task<string?> GetMvoDetailViewModeAsync();

    /// <summary>
    /// Sets the user's preferred MVO detail view mode.
    /// </summary>
    /// <param name="viewMode">"form" or "table".</param>
    Task SetMvoDetailViewModeAsync(string viewMode);

    /// <summary>
    /// Gets the user's preferred table density setting.
    /// </summary>
    /// <returns>True if the user prefers dense rows, false for normal spacing, null if no preference (tables default to dense).</returns>
    Task<bool?> GetTableDenseAsync();

    /// <summary>
    /// Sets the user's preferred table density setting.
    /// </summary>
    /// <param name="isDense">Whether dense rows are enabled.</param>
    Task SetTableDenseAsync(bool isDense);

    /// <summary>
    /// Gets the expanded state for an attribute category panel on the MVO detail page.
    /// </summary>
    /// <param name="objectTypeId">The Metaverse Object Type ID (stable across renames).</param>
    /// <param name="categoryName">The category name (e.g., "Identity", "Contact").</param>
    /// <returns>True if expanded, false if collapsed, null if no preference (default to expanded).</returns>
    Task<bool?> GetCategoryExpandedAsync(int objectTypeId, string categoryName);

    /// <summary>
    /// Sets the expanded state for an attribute category panel on the MVO detail page.
    /// </summary>
    /// <param name="objectTypeId">The Metaverse Object Type ID (stable across renames).</param>
    /// <param name="categoryName">The category name (e.g., "Identity", "Contact").</param>
    /// <param name="expanded">Whether the category panel is expanded.</param>
    Task SetCategoryExpandedAsync(int objectTypeId, string categoryName, bool expanded);

    /// <summary>
    /// Gets whether an optional Connector Space column is shown for a Connected System.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System whose Connector Space list is being shown.</param>
    /// <param name="column">The optional column.</param>
    /// <returns>False only when the column has been hidden; true otherwise, including when no choice is stored.</returns>
    Task<bool> GetConnectorSpaceColumnVisibleAsync(int connectedSystemId, ConnectorSpaceColumn column);

    /// <summary>
    /// Sets whether an optional Connector Space column is shown for a Connected System.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System whose Connector Space list is being shown.</param>
    /// <param name="column">The optional column.</param>
    /// <param name="visible">Whether the column is shown.</param>
    Task SetConnectorSpaceColumnVisibleAsync(int connectedSystemId, ConnectorSpaceColumn column, bool visible);

    /// <summary>
    /// Gets the user's preferred causality visualisation view.
    /// </summary>
    /// <returns>"lineage" or "timeline"; null if no preference (the causality panel decides).</returns>
    Task<string?> GetCausalityViewAsync();

    /// <summary>
    /// Sets the user's preferred causality visualisation view.
    /// </summary>
    /// <param name="view">"lineage" or "timeline".</param>
    Task SetCausalityViewAsync(string view);

    /// <summary>
    /// Gets the user's preferred grouping for the Metaverse Object Inspect view's attribute table (#399).
    /// </summary>
    /// <returns>"none", "source" or "category"; null if no preference (default to "none").</returns>
    Task<string?> GetMvoInspectGroupByAsync();

    /// <summary>
    /// Sets the user's preferred grouping for the Inspect view's attribute table.
    /// </summary>
    /// <param name="groupBy">"none", "source" or "category".</param>
    Task SetMvoInspectGroupByAsync(string groupBy);

    /// <summary>
    /// Gets whether the user has collapsed the Service Health panel on the Operations page.
    /// </summary>
    /// <returns>True if collapsed, false if expanded, null if no preference (default to expanded).</returns>
    Task<bool?> GetServiceHealthCollapsedAsync();

    /// <summary>
    /// Sets whether the Service Health panel on the Operations page is collapsed.
    /// </summary>
    /// <param name="collapsed">Whether the panel is collapsed.</param>
    Task SetServiceHealthCollapsedAsync(bool collapsed);

    /// <summary>
    /// Gets the certificate expiry notices the user has dismissed, each named by its dismiss key.
    /// </summary>
    /// <returns>The keys; empty when nothing is stored or the stored value cannot be read.</returns>
    Task<IReadOnlyList<string>> GetDismissedCertificateNoticesAsync();

    /// <summary>
    /// Sets the certificate expiry notices the user has dismissed, replacing what was stored.
    /// </summary>
    /// <param name="keys">The dismiss keys to keep.</param>
    Task SetDismissedCertificateNoticesAsync(IReadOnlyCollection<string> keys);
}

/// <summary>
/// Implementation of <see cref="IUserPreferenceService"/> using browser localStorage via JavaScript interop.
/// </summary>
public class UserPreferenceService : IUserPreferenceService
{
    private readonly IJSRuntime _jsRuntime;
    private const string RowsPerPageKey = "rowsPerPage";
    private const string DarkModeKey = "darkMode";
    private const string DrawerPinnedKey = "drawerPinned";
    private const string MvoDetailViewModeKey = "mvoDetailViewMode";
    private const string MvoInspectGroupByKey = "mvoInspectGroupBy";
    private const string TableDenseKey = "tableDense";
    private const string CausalityViewKey = "causalityView";
    private const string ServiceHealthCollapsedKey = "serviceHealthCollapsed";
    private const string DismissedCertificateNoticesKey = "dismissedCertificateNotices";
    private const int DefaultRowsPerPage = 10;

    /// <summary>
    /// Valid page sizes that match MudBlazor's MudTablePager default options.
    /// </summary>
    private static readonly int[] ValidPageSizes = [10, 25, 50, 100];

    public UserPreferenceService(IJSRuntime jsRuntime)
    {
        _jsRuntime = jsRuntime ?? throw new ArgumentNullException(nameof(jsRuntime));
    }

    /// <inheritdoc />
    public async Task<int> GetRowsPerPageAsync()
    {
        try
        {
            var value = await _jsRuntime.InvokeAsync<string?>("jimPreferences.get", RowsPerPageKey);
            if (int.TryParse(value, out var rowsPerPage) && ValidPageSizes.Contains(rowsPerPage))
            {
                return rowsPerPage;
            }
        }
        catch (JSDisconnectedException)
        {
            // Circuit disconnected, return default
        }
        catch (InvalidOperationException)
        {
            // JS interop not available (e.g., during prerendering), return default
        }

        return DefaultRowsPerPage;
    }

    /// <inheritdoc />
    public async Task SetRowsPerPageAsync(int rowsPerPage)
    {
        if (!ValidPageSizes.Contains(rowsPerPage))
            return; // Ignore invalid values

        try
        {
            await _jsRuntime.InvokeVoidAsync("jimPreferences.set", RowsPerPageKey, rowsPerPage.ToString());
        }
        catch (JSDisconnectedException)
        {
            // Circuit disconnected, ignore
        }
        catch (InvalidOperationException)
        {
            // JS interop not available (e.g., during prerendering), ignore
        }
    }

    /// <inheritdoc />
    public async Task<bool> GetNavGroupExpandedAsync(string groupName)
    {
        if (string.IsNullOrEmpty(groupName))
            return false;

        try
        {
            var key = $"navGroup_{groupName}";
            var value = await _jsRuntime.InvokeAsync<string?>("jimPreferences.get", key);
            return value == "true";
        }
        catch (JSDisconnectedException)
        {
            // Circuit disconnected, return default
        }
        catch (InvalidOperationException)
        {
            // JS interop not available (e.g., during prerendering), return default
        }

        return false;
    }

    /// <inheritdoc />
    public async Task SetNavGroupExpandedAsync(string groupName, bool expanded)
    {
        if (string.IsNullOrEmpty(groupName))
            return;

        try
        {
            var key = $"navGroup_{groupName}";
            await _jsRuntime.InvokeVoidAsync("jimPreferences.set", key, expanded ? "true" : "false");
        }
        catch (JSDisconnectedException)
        {
            // Circuit disconnected, ignore
        }
        catch (InvalidOperationException)
        {
            // JS interop not available (e.g., during prerendering), ignore
        }
    }

    /// <inheritdoc />
    public async Task<bool?> GetDarkModeAsync()
    {
        try
        {
            var value = await _jsRuntime.InvokeAsync<string?>("jimPreferences.get", DarkModeKey);
            return value switch
            {
                "true" => true,
                "false" => false,
                _ => null // No preference saved - use system default
            };
        }
        catch (JSDisconnectedException)
        {
            // Circuit disconnected, return default
        }
        catch (InvalidOperationException)
        {
            // JS interop not available (e.g., during prerendering), return default
        }

        return null;
    }

    /// <inheritdoc />
    public async Task SetDarkModeAsync(bool isDarkMode)
    {
        try
        {
            await _jsRuntime.InvokeVoidAsync("jimPreferences.set", DarkModeKey, isDarkMode ? "true" : "false");
        }
        catch (JSDisconnectedException)
        {
            // Circuit disconnected, ignore
        }
        catch (InvalidOperationException)
        {
            // JS interop not available (e.g., during prerendering), ignore
        }
    }

    /// <inheritdoc />
    public async Task<bool?> GetDrawerPinnedAsync()
    {
        try
        {
            var value = await _jsRuntime.InvokeAsync<string?>("jimPreferences.get", DrawerPinnedKey);
            return value switch
            {
                "true" => true,
                "false" => false,
                _ => null // No preference saved - use screen size default
            };
        }
        catch (JSDisconnectedException)
        {
            // Circuit disconnected, return default
        }
        catch (InvalidOperationException)
        {
            // JS interop not available (e.g., during prerendering), return default
        }

        return null;
    }

    /// <inheritdoc />
    public async Task SetDrawerPinnedAsync(bool isPinned)
    {
        try
        {
            await _jsRuntime.InvokeVoidAsync("jimPreferences.set", DrawerPinnedKey, isPinned ? "true" : "false");
        }
        catch (JSDisconnectedException)
        {
            // Circuit disconnected, ignore
        }
        catch (InvalidOperationException)
        {
            // JS interop not available (e.g., during prerendering), ignore
        }
    }

    /// <summary>
    /// Valid MVA view mode values.
    /// </summary>
    private static readonly string[] ValidMvaViewModes = ["table", "chipset", "list"];

    /// <inheritdoc />
    public async Task<string?> GetMvaViewModeAsync(string attributeName)
    {
        if (string.IsNullOrEmpty(attributeName))
            return null;

        try
        {
            var key = $"mvaViewMode_{attributeName}";
            var value = await _jsRuntime.InvokeAsync<string?>("jimPreferences.get", key);
            if (value != null && ValidMvaViewModes.Contains(value))
                return value;
        }
        catch (JSDisconnectedException)
        {
            // Circuit disconnected, return default
        }
        catch (InvalidOperationException)
        {
            // JS interop not available (e.g., during prerendering), return default
        }

        return null;
    }

    /// <inheritdoc />
    public async Task SetMvaViewModeAsync(string attributeName, string viewMode)
    {
        if (string.IsNullOrEmpty(attributeName))
            return;

        if (!ValidMvaViewModes.Contains(viewMode))
            return;

        try
        {
            var key = $"mvaViewMode_{attributeName}";
            await _jsRuntime.InvokeVoidAsync("jimPreferences.set", key, viewMode);
        }
        catch (JSDisconnectedException)
        {
            // Circuit disconnected, ignore
        }
        catch (InvalidOperationException)
        {
            // JS interop not available (e.g., during prerendering), ignore
        }
    }

    /// <summary>
    /// Valid MVO detail view mode values.
    /// </summary>
    private static readonly string[] ValidMvoDetailViewModes = ["form", "tabs", "table"];

    /// <inheritdoc />
    public async Task<string?> GetMvoDetailViewModeAsync()
    {
        try
        {
            var value = await _jsRuntime.InvokeAsync<string?>("jimPreferences.get", MvoDetailViewModeKey);
            if (value != null && ValidMvoDetailViewModes.Contains(value))
                return value;
        }
        catch (JSDisconnectedException)
        {
            // Circuit disconnected, return default
        }
        catch (InvalidOperationException)
        {
            // JS interop not available (e.g., during prerendering), return default
        }

        return null;
    }

    /// <inheritdoc />
    public async Task SetMvoDetailViewModeAsync(string viewMode)
    {
        if (!ValidMvoDetailViewModes.Contains(viewMode))
            return;

        try
        {
            await _jsRuntime.InvokeVoidAsync("jimPreferences.set", MvoDetailViewModeKey, viewMode);
        }
        catch (JSDisconnectedException)
        {
            // Circuit disconnected, ignore
        }
        catch (InvalidOperationException)
        {
            // JS interop not available (e.g., during prerendering), ignore
        }
    }

    /// <summary>
    /// Valid Inspect view "Group by" values.
    /// </summary>
    private static readonly string[] ValidMvoInspectGroupByValues = ["none", "source", "category"];

    /// <inheritdoc />
    public async Task<string?> GetMvoInspectGroupByAsync()
    {
        try
        {
            var value = await _jsRuntime.InvokeAsync<string?>("jimPreferences.get", MvoInspectGroupByKey);
            if (value != null && ValidMvoInspectGroupByValues.Contains(value))
                return value;
        }
        catch (JSDisconnectedException)
        {
            // Circuit disconnected, return default
        }
        catch (InvalidOperationException)
        {
            // JS interop not available (e.g., during prerendering), return default
        }

        return null;
    }

    /// <inheritdoc />
    public async Task SetMvoInspectGroupByAsync(string groupBy)
    {
        if (!ValidMvoInspectGroupByValues.Contains(groupBy))
            return;

        try
        {
            await _jsRuntime.InvokeVoidAsync("jimPreferences.set", MvoInspectGroupByKey, groupBy);
        }
        catch (JSDisconnectedException)
        {
            // Circuit disconnected, ignore
        }
        catch (InvalidOperationException)
        {
            // JS interop not available (e.g., during prerendering), ignore
        }
    }

    /// <inheritdoc />
    public async Task<bool?> GetTableDenseAsync()
    {
        try
        {
            var value = await _jsRuntime.InvokeAsync<string?>("jimPreferences.get", TableDenseKey);
            return value switch
            {
                "true" => true,
                "false" => false,
                _ => null // No preference saved; callers default to dense
            };
        }
        catch (JSDisconnectedException)
        {
            // Circuit disconnected, return default
        }
        catch (InvalidOperationException)
        {
            // JS interop not available (e.g., during prerendering), return default
        }

        return null;
    }

    /// <inheritdoc />
    public async Task SetTableDenseAsync(bool isDense)
    {
        try
        {
            await _jsRuntime.InvokeVoidAsync("jimPreferences.set", TableDenseKey, isDense ? "true" : "false");
        }
        catch (JSDisconnectedException)
        {
            // Circuit disconnected, ignore
        }
        catch (InvalidOperationException)
        {
            // JS interop not available (e.g., during prerendering), ignore
        }
    }

    /// <inheritdoc />
    public async Task<bool?> GetCategoryExpandedAsync(int objectTypeId, string categoryName)
    {
        if (string.IsNullOrEmpty(categoryName))
            return null;

        try
        {
            var key = $"categoryExpanded_{objectTypeId}_{categoryName}";
            var value = await _jsRuntime.InvokeAsync<string?>("jimPreferences.get", key);
            return value switch
            {
                "true" => true,
                "false" => false,
                _ => null
            };
        }
        catch (JSDisconnectedException)
        {
            // Circuit disconnected, return default
        }
        catch (InvalidOperationException)
        {
            // JS interop not available (e.g., during prerendering), return default
        }

        return null;
    }

    /// <inheritdoc />
    public async Task SetCategoryExpandedAsync(int objectTypeId, string categoryName, bool expanded)
    {
        if (string.IsNullOrEmpty(categoryName))
            return;

        try
        {
            var key = $"categoryExpanded_{objectTypeId}_{categoryName}";
            await _jsRuntime.InvokeVoidAsync("jimPreferences.set", key, expanded ? "true" : "false");
        }
        catch (JSDisconnectedException)
        {
            // Circuit disconnected, ignore
        }
        catch (InvalidOperationException)
        {
            // JS interop not available (e.g., during prerendering), ignore
        }
    }

    // Scoped to the Connected System, because which identifier an administrator reads differs by Connector: for an
    // LDAP directory it is the DN, for a SCIM service the external ID.
    private static string ConnectorSpaceColumnVisibleKey(int connectedSystemId, ConnectorSpaceColumn column) =>
        $"connectorSpaceColumnVisible_{connectedSystemId}_{column}";

    /// <inheritdoc />
    public async Task<bool> GetConnectorSpaceColumnVisibleAsync(int connectedSystemId, ConnectorSpaceColumn column)
    {
        try
        {
            var value = await _jsRuntime.InvokeAsync<string?>("jimPreferences.get", ConnectorSpaceColumnVisibleKey(connectedSystemId, column));

            // Hidden only by an explicit choice: anything else, including a value this version cannot read, shows
            // the column rather than losing it from view.
            return value != "false";
        }
        catch (JSDisconnectedException)
        {
            // Circuit disconnected, return default
        }
        catch (InvalidOperationException)
        {
            // JS interop not available (e.g., during prerendering), return default
        }

        return true;
    }

    /// <inheritdoc />
    public async Task SetConnectorSpaceColumnVisibleAsync(int connectedSystemId, ConnectorSpaceColumn column, bool visible)
    {
        try
        {
            await _jsRuntime.InvokeVoidAsync("jimPreferences.set", ConnectorSpaceColumnVisibleKey(connectedSystemId, column), visible ? "true" : "false");
        }
        catch (JSDisconnectedException)
        {
            // Circuit disconnected, ignore
        }
        catch (InvalidOperationException)
        {
            // JS interop not available (e.g., during prerendering), ignore
        }
    }

    /// <summary>
    /// Valid causality view values. Every view <c>CausalityViewPreference.ToKey</c> can produce must
    /// be listed: the whitelist silently drops anything else on both read and write, which is how a
    /// Lineage selection failed to survive navigation when the view shipped without its entry (#1495).
    /// The retired Flow and Graph views' keys are deliberately absent, so a value stored before
    /// their retirement reads as null and the panel falls back to its default.
    /// </summary>
    private static readonly string[] ValidCausalityViews = ["timeline", "lineage"];

    /// <inheritdoc />
    public async Task<string?> GetCausalityViewAsync()
    {
        try
        {
            var value = await _jsRuntime.InvokeAsync<string?>("jimPreferences.get", CausalityViewKey);
            if (value != null && ValidCausalityViews.Contains(value))
                return value;
        }
        catch (JSDisconnectedException)
        {
            // Circuit disconnected, return default
        }
        catch (InvalidOperationException)
        {
            // JS interop not available (e.g., during prerendering), return default
        }

        return null;
    }

    /// <inheritdoc />
    public async Task SetCausalityViewAsync(string view)
    {
        if (!ValidCausalityViews.Contains(view))
            return;

        try
        {
            await _jsRuntime.InvokeVoidAsync("jimPreferences.set", CausalityViewKey, view);
        }
        catch (JSDisconnectedException)
        {
            // Circuit disconnected, ignore
        }
        catch (InvalidOperationException)
        {
            // JS interop not available (e.g., during prerendering), ignore
        }
    }

    /// <inheritdoc />
    public async Task<bool?> GetServiceHealthCollapsedAsync()
    {
        try
        {
            var value = await _jsRuntime.InvokeAsync<string?>("jimPreferences.get", ServiceHealthCollapsedKey);
            return value switch
            {
                "true" => true,
                "false" => false,
                _ => null // No preference saved - default to expanded
            };
        }
        catch (JSDisconnectedException)
        {
            // Circuit disconnected, return default
        }
        catch (InvalidOperationException)
        {
            // JS interop not available (e.g., during prerendering), return default
        }

        return null;
    }

    /// <inheritdoc />
    public async Task SetServiceHealthCollapsedAsync(bool collapsed)
    {
        try
        {
            await _jsRuntime.InvokeVoidAsync("jimPreferences.set", ServiceHealthCollapsedKey, collapsed ? "true" : "false");
        }
        catch (JSDisconnectedException)
        {
            // Circuit disconnected, ignore
        }
        catch (InvalidOperationException)
        {
            // JS interop not available (e.g., during prerendering), ignore
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> GetDismissedCertificateNoticesAsync()
    {
        try
        {
            var value = await _jsRuntime.InvokeAsync<string?>("jimPreferences.get", DismissedCertificateNoticesKey);
            if (!string.IsNullOrEmpty(value))
                return JsonSerializer.Deserialize<List<string>>(value)?.Where(k => !string.IsNullOrEmpty(k)).ToList() ?? [];
        }
        catch (JsonException)
        {
            // Not a list we wrote; treat as nothing dismissed
        }
        catch (JSDisconnectedException)
        {
            // Circuit disconnected, return default
        }
        catch (InvalidOperationException)
        {
            // JS interop not available (e.g., during prerendering), return default
        }

        return [];
    }

    /// <inheritdoc />
    public async Task SetDismissedCertificateNoticesAsync(IReadOnlyCollection<string> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);

        try
        {
            await _jsRuntime.InvokeVoidAsync("jimPreferences.set", DismissedCertificateNoticesKey, JsonSerializer.Serialize(keys));
        }
        catch (JSDisconnectedException)
        {
            // Circuit disconnected, ignore
        }
        catch (InvalidOperationException)
        {
            // JS interop not available (e.g., during prerendering), ignore
        }
    }
}
