// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using JIM.Models.Tasking;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace JIM.PostgresData.Repositories;

/// <summary>
/// The Synchronisation Pause row and the "runs under way" count (#1619). The pause row exists only while synchronisation
/// is paused, so every method here is either a primary-key read, a single atomic statement, or an insert that the fixed
/// key and its check constraint make race-safe.
/// </summary>
public partial class TaskingRepository
{
    public async Task<SynchronisationPause?> GetSynchronisationPauseAsync()
    {
        return await Repository.Database.SynchronisationPauses
            .AsNoTracking()
            .SingleOrDefaultAsync(p => p.Id == SynchronisationPause.SingletonId);
    }

    public async Task<bool> TryCreateSynchronisationPauseAsync(SynchronisationPause pause)
    {
        ArgumentNullException.ThrowIfNull(pause);

        pause.Id = SynchronisationPause.SingletonId;
        try
        {
            Repository.Database.SynchronisationPauses.Add(pause);
            await Repository.Database.SaveChangesAsync();
            return true;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Someone else paused first. The row is theirs and is left exactly as it was.
            return false;
        }
        finally
        {
            // The other methods here are set-based, so a tracked instance would go stale; and after a refused insert
            // it would still be waiting to be inserted, which the next SaveChanges on this context would retry.
            Repository.Database.Entry(pause).State = EntityState.Detached;
        }
    }

    public async Task<SynchronisationPause?> DeleteSynchronisationPauseAsync()
    {
        // One statement, so two concurrent resumes cannot both receive the row: the loser's DELETE matches nothing.
        // The SQL is deliberately not composed any further, so EF runs it as written.
        var deleted = await Repository.Database.SynchronisationPauses
            .FromSqlRaw("DELETE FROM \"SynchronisationPauses\" RETURNING *")
            .AsNoTracking()
            .ToListAsync();
        return deleted.SingleOrDefault();
    }

    public async Task<bool> IncrementSkippedScheduleRunsAsync()
    {
        var updated = await Repository.Database.SynchronisationPauses
            .Where(p => p.Id == SynchronisationPause.SingletonId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.SkippedScheduleRuns, p => p.SkippedScheduleRuns + 1));
        return updated > 0;
    }

    public async Task<bool> IncrementRunsStartedByAdministratorsAsync()
    {
        var updated = await Repository.Database.SynchronisationPauses
            .Where(p => p.Id == SynchronisationPause.SingletonId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.RunsStartedByAdministrators, p => p.RunsStartedByAdministrators + 1));
        return updated > 0;
    }

    public async Task<int> GetSynchronisationRunsUnderWayCountAsync()
    {
        // SynchronisationWork.CountedTaskTypes is the single source of truth; the discriminator values come from the
        // EF model (the Worker Task hierarchy is table-per-hierarchy), so a type added to that set is counted here
        // without this query changing.
        var discriminators = SynchronisationWork.CountedTaskTypes
            .Select(type => Repository.Database.Model.FindEntityType(type)?.GetDiscriminatorValue() as string
                ?? throw new InvalidOperationException(
                    $"{type.Name} has no discriminator value in the EF model; it cannot be counted as synchronisation work."))
            .ToList();

        return await Repository.Database.WorkerTasks
            .AsNoTracking()
            .CountAsync(t => discriminators.Contains(EF.Property<string>(t, "Discriminator")));
    }
}
