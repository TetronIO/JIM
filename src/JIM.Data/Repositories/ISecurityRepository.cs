// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using JIM.Models.Security;
using JIM.Models.Security.DTOs;
namespace JIM.Data.Repositories;

public interface ISecurityRepository
{
    /// <summary>
    /// Creates a new Role definition.
    /// </summary>
    public Task<Role> CreateRoleAsync(Role role);

    public Task<List<Role>> GetRolesAsync();

    /// <summary>
    /// Returns lightweight role headers for list views, with static member counts
    /// aggregated directly in SQL.
    /// </summary>
    public Task<List<RoleHeader>> GetRoleHeadersAsync();

    public Task<Role?> GetRoleAsync(string roleName);

    public Task<Role?> GetRoleByIdAsync(int roleId);

    public Task<bool> IsObjectInRoleAsync(Guid userId, string roleName);

    public Task<List<Role>> GetMetaverseObjectRolesAsync(Guid metaverseObjectId);

    public Task AddObjectToRoleAsync(Guid userId, string roleName);

    /// <summary>
    /// Waits for, then holds, the lock the initial administrator is created and given its role under, so two sign-ins at
    /// once do each only once (#3447). Every JIM instance using the database shares it. Look again for the User once it
    /// is held: another sign-in may have created it meanwhile.
    /// </summary>
    /// <returns>The lock, released when disposed.</returns>
    public Task<IAsyncDisposable> AcquireInitialAdministratorLockAsync();

    public Task AddObjectToRoleByIdAsync(Guid objectId, int roleId);

    public Task RemoveObjectFromRoleAsync(Guid objectId, int roleId);

    public Task<List<MetaverseObject>> GetRoleMembersAsync(int roleId);
}