// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Data.Repositories;
using JIM.Models.Core;
using JIM.Models.Utility;
using Microsoft.EntityFrameworkCore;

namespace JIM.PostgresData.Repositories;

public class TrustedCertificateRepository : ITrustedCertificateRepository
{
    private PostgresDataRepository Repository { get; }

    internal TrustedCertificateRepository(PostgresDataRepository dataRepository)
    {
        Repository = dataRepository;
    }

    public async Task<List<TrustedCertificate>> GetAllAsync()
    {
        return await Repository.Database.TrustedCertificates
            .OrderBy(c => c.Name)
            .ToListAsync();
    }

    public async Task<List<TrustedCertificate>> GetEnabledAsync()
    {
        return await Repository.Database.TrustedCertificates
            .Where(c => c.IsEnabled)
            .OrderBy(c => c.Name)
            .ToListAsync();
    }

    public async Task<TrustedCertificate?> GetByIdAsync(Guid id)
    {
        return await Repository.Database.TrustedCertificates
            .FindAsync(id);
    }

    public async Task<TrustedCertificate?> GetByThumbprintAsync(string thumbprint)
    {
        return await Repository.Database.TrustedCertificates
            .OrderBy(c => c.Id)
            .FirstOrDefaultAsync(c => c.Thumbprint == thumbprint);
    }

    public async Task<TrustedCertificate> CreateAsync(TrustedCertificate certificate)
    {
        if (certificate.Id == Guid.Empty)
            certificate.Id = TimeOrderedIds.New();

        Repository.Database.TrustedCertificates.Add(certificate);
        await Repository.Database.SaveChangesAsync();
        return certificate;
    }

    public async Task UpdateAsync(TrustedCertificate certificate)
    {
        var existing = await Repository.Database.TrustedCertificates
            .AsTracking()
            .SingleOrDefaultAsync(c => c.Id == certificate.Id);

        if (existing == null)
            throw new InvalidOperationException($"Certificate with ID {certificate.Id} not found.");

        // Update only editable fields
        existing.Name = certificate.Name;
        existing.Notes = certificate.Notes;
        existing.IsEnabled = certificate.IsEnabled;
        existing.TrustedFor = certificate.TrustedFor;

        // Copy the audit stamp too: callers (JIM.Web) query with NoTracking, so the instance the application layer
        // stamped is detached and these values would otherwise be silently dropped when this method re-loads the
        // tracked row.
        existing.LastUpdated = certificate.LastUpdated;
        existing.LastUpdatedByType = certificate.LastUpdatedByType;
        existing.LastUpdatedById = certificate.LastUpdatedById;
        existing.LastUpdatedByName = certificate.LastUpdatedByName;

        await Repository.Database.SaveChangesAsync();
    }

    public async Task DeleteAsync(Guid id)
    {
        var certificate = await Repository.Database.TrustedCertificates
            .AsTracking()
            .SingleOrDefaultAsync(c => c.Id == id);

        if (certificate == null)
            throw new InvalidOperationException($"Certificate with ID {id} not found.");

        Repository.Database.TrustedCertificates.Remove(certificate);
        await Repository.Database.SaveChangesAsync();
    }

    public async Task<bool> ExistsByThumbprintAsync(string thumbprint)
    {
        return await Repository.Database.TrustedCertificates
            .AnyAsync(c => c.Thumbprint == thumbprint);
    }

    public async Task SetFingerprintSha256Async(Guid id, string fingerprintSha256)
    {
        await Repository.Database.TrustedCertificates
            .Where(c => c.Id == id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(c => c.FingerprintSha256, fingerprintSha256));
    }
}
