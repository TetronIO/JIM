// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Localisation;
using JIM.Application.Resources;
using JIM.Connectors;
using JIM.Models.Localisation;
using JIM.Models.Activities;
using JIM.Models.Connectors;
using JIM.Models.Core;
using JIM.Models.Core.DTOs;
using JIM.Models.Interfaces;
using JIM.Models.Security;
using JIM.Models.Staging;
using JIM.Application.Utilities;
using JIM.Models.Utility;
using JIM.Utilities;
using Serilog;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace JIM.Application.Servers;

/// <summary>
/// Provides services for managing trusted certificates in the JIM certificate store.
/// </summary>
public class CertificateServer : ICertificateProvider
{
    private JimApplication Application { get; }

    /// <summary>
    /// Opens the TLS handshake that looks at what a server presents. Settable so the trust path can be tested
    /// without standing up a TLS server.
    /// </summary>
    internal IServerCertificateReader ServerCertificateReader { get; set; } = new ServerCertificateReader();

    /// <summary>
    /// Creates the connector that knows where a Connected System connects. Settable for the same reason.
    /// </summary>
    internal IConnectorFactory ConnectorFactory { get; set; } = new ConnectorFactory();

    internal CertificateServer(JimApplication application)
    {
        Application = application;
    }

    /// <summary>
    /// Gets all trusted certificates.
    /// </summary>
    public async Task<List<TrustedCertificate>> GetAllAsync()
    {
        return await Application.Repository.TrustedCertificates.GetAllAsync();
    }

    /// <summary>
    /// Gets all enabled trusted certificates.
    /// </summary>
    public async Task<List<TrustedCertificate>> GetEnabledAsync()
    {
        return await Application.Repository.TrustedCertificates.GetEnabledAsync();
    }

    /// <summary>
    /// Gets a trusted certificate by its ID.
    /// </summary>
    public async Task<TrustedCertificate?> GetByIdAsync(Guid id)
    {
        return await Application.Repository.TrustedCertificates.GetByIdAsync(id);
    }

    /// <summary>
    /// Adds a certificate from uploaded data (PEM or DER encoded).
    /// </summary>
    /// <param name="trustedFor">What the certificate vouches for. Connectors when not given.</param>
    public async Task<TrustedCertificate> AddFromDataAsync(string name, byte[] certificateData, MetaverseObject? initiatedBy = null, string? notes = null, string? changeReason = null,
        CertificateTrustPurpose trustedFor = CertificateTrustPurpose.Connectors)
    {
        return await AddFromDataCoreAsync(name, certificateData, notes, changeReason, trustedFor,
            activity => Application.Activities.CreateActivityAsync(activity, initiatedBy),
            certificate => AuditHelper.SetCreated(certificate, initiatedBy));
    }

    /// <summary>
    /// Adds a certificate from uploaded data (PEM or DER encoded). API-key initiator overload.
    /// </summary>
    /// <param name="trustedFor">What the certificate vouches for. Connectors when not given.</param>
    public async Task<TrustedCertificate> AddFromDataAsync(string name, byte[] certificateData, ApiKey initiatedByApiKey, string? notes = null, string? changeReason = null,
        CertificateTrustPurpose trustedFor = CertificateTrustPurpose.Connectors)
    {
        return await AddFromDataCoreAsync(name, certificateData, notes, changeReason, trustedFor,
            activity => Application.Activities.CreateActivityAsync(activity, initiatedByApiKey),
            certificate => AuditHelper.SetCreated(certificate, initiatedByApiKey));
    }

    private async Task<TrustedCertificate> AddFromDataCoreAsync(string name, byte[] certificateData, string? notes, string? changeReason,
        CertificateTrustPurpose trustedFor, Func<Activity, Task> createActivityAsync, Action<TrustedCertificate> setCreated)
    {
        RequirePurpose(trustedFor);

        var activity = new Activity
        {
            TargetName = name,
            TargetType = ActivityTargetType.TrustedCertificate,
            TargetOperationType = ActivityTargetOperationType.Create,
            MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.CertAddingUploaded))
        };
        await createActivityAsync(activity);

        try
        {
            var x509Cert = ParseCertificate(certificateData);
            var thumbprint = x509Cert.Thumbprint;

            if (await Application.Repository.TrustedCertificates.ExistsByThumbprintAsync(thumbprint))
                throw LocalisedExceptions.InvalidOperation(ServerMessage.Create(nameof(ServerMessages.CertificateThumbprintExists), thumbprint));

            var certificate = new TrustedCertificate
            {
                Id = TimeOrderedIds.New(),
                Name = name,
                Thumbprint = thumbprint,
                FingerprintSha256 = CertificateFingerprint.Sha256(x509Cert),
                Subject = x509Cert.Subject,
                Issuer = x509Cert.Issuer,
                SerialNumber = x509Cert.SerialNumber,
                ValidFrom = x509Cert.NotBefore.ToUniversalTime(),
                ValidTo = x509Cert.NotAfter.ToUniversalTime(),
                SourceType = CertificateSourceType.Uploaded,
                CertificateData = certificateData,
                FilePath = null,
                IsEnabled = true,
                TrustedFor = trustedFor,
                Notes = notes
            };

            setCreated(certificate);
            Log.Information("Adding trusted certificate '{Name}' (Thumbprint: {Thumbprint}) from uploaded data", name, thumbprint);
            var result = await Application.Repository.TrustedCertificates.CreateAsync(certificate);

            await CaptureConfigurationChangeAsync(activity, result.Id, changeReason);
            activity.MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.CertificateAdded), name, x509Cert.Subject);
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
    /// Adds a certificate from a file path in the connector-files mount.
    /// </summary>
    /// <param name="trustedFor">What the certificate vouches for. Connectors when not given.</param>
    public async Task<TrustedCertificate> AddFromFilePathAsync(string name, string filePath, MetaverseObject? initiatedBy = null, string? notes = null, string? changeReason = null,
        CertificateTrustPurpose trustedFor = CertificateTrustPurpose.Connectors)
    {
        return await AddFromFilePathCoreAsync(name, filePath, notes, changeReason, trustedFor,
            activity => Application.Activities.CreateActivityAsync(activity, initiatedBy),
            certificate => AuditHelper.SetCreated(certificate, initiatedBy));
    }

    /// <summary>
    /// Adds a certificate from a file path in the connector-files mount. API-key initiator overload.
    /// </summary>
    /// <param name="trustedFor">What the certificate vouches for. Connectors when not given.</param>
    public async Task<TrustedCertificate> AddFromFilePathAsync(string name, string filePath, ApiKey initiatedByApiKey, string? notes = null, string? changeReason = null,
        CertificateTrustPurpose trustedFor = CertificateTrustPurpose.Connectors)
    {
        return await AddFromFilePathCoreAsync(name, filePath, notes, changeReason, trustedFor,
            activity => Application.Activities.CreateActivityAsync(activity, initiatedByApiKey),
            certificate => AuditHelper.SetCreated(certificate, initiatedByApiKey));
    }

    private async Task<TrustedCertificate> AddFromFilePathCoreAsync(string name, string filePath, string? notes, string? changeReason,
        CertificateTrustPurpose trustedFor, Func<Activity, Task> createActivityAsync, Action<TrustedCertificate> setCreated)
    {
        RequirePurpose(trustedFor);

        var activity = new Activity
        {
            TargetName = name,
            TargetType = ActivityTargetType.TrustedCertificate,
            TargetOperationType = ActivityTargetOperationType.Create,
            MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.CertAddingFromFile), filePath)
        };
        await createActivityAsync(activity);

        try
        {
            // Validate the file path exists and load the certificate
            if (!File.Exists(filePath))
                throw LocalisedExceptions.FileNotFound(ServerMessage.Create(nameof(ServerMessages.CertificateFileNotFound), filePath));

            var certificateData = await File.ReadAllBytesAsync(filePath);
            var x509Cert = ParseCertificate(certificateData);
            var thumbprint = x509Cert.Thumbprint;

            if (await Application.Repository.TrustedCertificates.ExistsByThumbprintAsync(thumbprint))
                throw LocalisedExceptions.InvalidOperation(ServerMessage.Create(nameof(ServerMessages.CertificateThumbprintExists), thumbprint));

            var certificate = new TrustedCertificate
            {
                Id = TimeOrderedIds.New(),
                Name = name,
                Thumbprint = thumbprint,
                FingerprintSha256 = CertificateFingerprint.Sha256(x509Cert),
                Subject = x509Cert.Subject,
                Issuer = x509Cert.Issuer,
                SerialNumber = x509Cert.SerialNumber,
                ValidFrom = x509Cert.NotBefore.ToUniversalTime(),
                ValidTo = x509Cert.NotAfter.ToUniversalTime(),
                SourceType = CertificateSourceType.FilePath,
                CertificateData = null,
                FilePath = filePath,
                IsEnabled = true,
                TrustedFor = trustedFor,
                Notes = notes
            };

            setCreated(certificate);
            Log.Information("Adding trusted certificate '{Name}' (Thumbprint: {Thumbprint}) from file path: {FilePath}", name, thumbprint, filePath);
            var result = await Application.Repository.TrustedCertificates.CreateAsync(certificate);

            await CaptureConfigurationChangeAsync(activity, result.Id, changeReason);
            activity.MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.CertificateAddedFromFile), name, x509Cert.Subject);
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
    /// Updates a trusted certificate's editable properties (name, notes, enabled state, what it is trusted for).
    /// </summary>
    public async Task UpdateAsync(Guid id, MetaverseObject? initiatedBy = null, string? name = null, string? notes = null, bool? isEnabled = null, string? changeReason = null,
        CertificateTrustPurpose? trustedFor = null)
    {
        await UpdateCoreAsync(id, name, notes, isEnabled, trustedFor, changeReason,
            activity => Application.Activities.CreateActivityAsync(activity, initiatedBy),
            certificate => AuditHelper.SetUpdated(certificate, initiatedBy));
    }

    /// <summary>
    /// Updates a trusted certificate's editable properties (name, notes, enabled state, what it is trusted for).
    /// API-key initiator overload.
    /// </summary>
    public async Task UpdateAsync(Guid id, ApiKey initiatedByApiKey, string? name = null, string? notes = null, bool? isEnabled = null, string? changeReason = null,
        CertificateTrustPurpose? trustedFor = null)
    {
        await UpdateCoreAsync(id, name, notes, isEnabled, trustedFor, changeReason,
            activity => Application.Activities.CreateActivityAsync(activity, initiatedByApiKey),
            certificate => AuditHelper.SetUpdated(certificate, initiatedByApiKey));
    }

    private async Task UpdateCoreAsync(Guid id, string? name, string? notes, bool? isEnabled, CertificateTrustPurpose? trustedFor, string? changeReason,
        Func<Activity, Task> createActivityAsync, Action<TrustedCertificate> setUpdated)
    {
        if (trustedFor.HasValue)
            RequirePurpose(trustedFor.Value);

        var certificate = await Application.Repository.TrustedCertificates.GetByIdAsync(id)
            ?? throw LocalisedExceptions.InvalidOperation(ServerMessage.Create(nameof(ServerMessages.CertificateNotFound), id.ToString()));

        var activity = new Activity
        {
            TargetName = certificate.Name,
            TargetType = ActivityTargetType.TrustedCertificate,
            TargetOperationType = ActivityTargetOperationType.Update,
            MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.CertUpdating), certificate.Name)
        };
        await createActivityAsync(activity);

        try
        {
            var changes = new List<string>();

            if (name != null && name != certificate.Name)
            {
                changes.Add($"Name: '{certificate.Name}' → '{name}'");
                certificate.Name = name;
            }
            if (notes != null && notes != certificate.Notes)
            {
                changes.Add("Notes updated");
                certificate.Notes = notes;
            }
            if (isEnabled.HasValue && isEnabled.Value != certificate.IsEnabled)
            {
                changes.Add($"Enabled: {certificate.IsEnabled} → {isEnabled.Value}");
                certificate.IsEnabled = isEnabled.Value;
            }
            if (trustedFor.HasValue && trustedFor.Value != certificate.TrustedFor)
            {
                changes.Add($"Trusted for: {certificate.TrustedFor} → {trustedFor.Value}");
                certificate.TrustedFor = trustedFor.Value;
            }

            setUpdated(certificate);
            Log.Information("Updating trusted certificate '{Name}' (ID: {Id})", certificate.Name, id);
            await Application.Repository.TrustedCertificates.UpdateAsync(certificate);

            await CaptureConfigurationChangeAsync(activity, id, changeReason);
            activity.MessageDetail = changes.Count > 0
                ? ActivityMessage.Create(nameof(ActivityMessages.CertificateUpdated), string.Join(", ", changes))
                : ActivityMessage.Create(nameof(ActivityMessages.CertificateUnchanged));
            await Application.Activities.CompleteActivityAsync(activity);
        }
        catch (Exception ex)
        {
            await Application.Activities.FailActivityWithErrorAsync(activity, ex);
            throw;
        }
    }

    /// <summary>
    /// Deletes a trusted certificate from the store.
    /// </summary>
    public async Task DeleteAsync(Guid id, MetaverseObject? initiatedBy = null, string? changeReason = null)
    {
        await DeleteCoreAsync(id, changeReason,
            activity => Application.Activities.CreateActivityAsync(activity, initiatedBy));
    }

    /// <summary>
    /// Deletes a trusted certificate from the store. API-key initiator overload.
    /// </summary>
    public async Task DeleteAsync(Guid id, ApiKey initiatedByApiKey, string? changeReason = null)
    {
        await DeleteCoreAsync(id, changeReason,
            activity => Application.Activities.CreateActivityAsync(activity, initiatedByApiKey));
    }

    private async Task DeleteCoreAsync(Guid id, string? changeReason, Func<Activity, Task> createActivityAsync)
    {
        var certificate = await Application.Repository.TrustedCertificates.GetByIdAsync(id);
        var certificateName = certificate?.Name ?? $"Unknown (ID: {id})";

        var activity = new Activity
        {
            TargetName = certificateName,
            TargetType = ActivityTargetType.TrustedCertificate,
            TargetOperationType = ActivityTargetOperationType.Delete,
            MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.CertDeleting), certificateName)
        };
        await createActivityAsync(activity);

        try
        {
            if (certificate != null)
            {
                Log.Information("Deleting trusted certificate '{Name}' (ID: {Id})", certificate.Name, id);
                await CaptureConfigurationDeletionAsync(activity, certificate, changeReason);
            }

            await Application.Repository.TrustedCertificates.DeleteAsync(id);

            activity.MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.CertificateDeleted), certificateName);
            await Application.Activities.CompleteActivityAsync(activity);
        }
        catch (Exception ex)
        {
            await Application.Activities.FailActivityWithErrorAsync(activity, ex);
            throw;
        }
    }

    /// <summary>
    /// Validates a certificate and returns any issues found.
    /// </summary>
    public async Task<CertificateValidationResult> ValidateAsync(Guid id)
    {
        var certificate = await Application.Repository.TrustedCertificates.GetByIdAsync(id)
            ?? throw LocalisedExceptions.InvalidOperation(ServerMessage.Create(nameof(ServerMessages.CertificateNotFound), id.ToString()));

        var result = new CertificateValidationResult();

        // Check expiry
        if (certificate.IsExpired)
        {
            result.Errors.Add($"Certificate expired on {certificate.ValidTo:yyyy-MM-dd}");
        }
        else if (certificate.IsExpiringSoon)
        {
            result.Warnings.Add($"Certificate will expire in {certificate.DaysUntilExpiry} days ({certificate.ValidTo:yyyy-MM-dd})");
        }

        // Check not yet valid
        if (DateTime.UtcNow < certificate.ValidFrom)
        {
            result.Errors.Add($"Certificate is not yet valid (valid from {certificate.ValidFrom:yyyy-MM-dd})");
        }

        // For file path certificates, verify the file still exists
        if (certificate.SourceType == CertificateSourceType.FilePath)
        {
            if (string.IsNullOrEmpty(certificate.FilePath))
            {
                result.Errors.Add("File path is not set for file-based certificate");
            }
            else if (!File.Exists(certificate.FilePath))
            {
                result.Errors.Add($"Certificate file not found: {certificate.FilePath}");
            }
        }

        result.IsValid = result.Errors.Count == 0;
        return result;
    }

    #region Trusting the certificate a Connected System's server presents

    /// <summary>
    /// Asks the server a Connected System connects to what certificate it presents, and stores nothing.
    /// </summary>
    /// <remarks>
    /// Reading and trusting are deliberately separate: this is what an administrator looks at, and trusting is a
    /// decision they then make explicitly, naming the thumbprint they were shown.
    /// </remarks>
    /// <param name="connectedSystemId">The Connected System whose endpoint is read.</param>
    /// <param name="draftSettingValues">Connectivity settings entered but not yet saved, applied over the saved ones. Supplied when an administrator is configuring a system whose settings cannot be saved yet, which is the usual case: a certificate JIM does not trust is a validation failure, and JIM does not save settings that fail validation.</param>
    public async Task<ServerCertificateReadResult> ReadServerCertificateAsync(int connectedSystemId, IReadOnlyCollection<ConnectedSystemSettingValueDraft>? draftSettingValues = null)
    {
        var (_, endpoint, outcome, message) = await ResolveSecureEndpointAsync(connectedSystemId, draftSettingValues);
        if (endpoint == null)
            return new ServerCertificateReadResult { Outcome = outcome, Detail = message };

        var reading = await ReadEndpointAsync(endpoint);
        if (reading == null)
        {
            return new ServerCertificateReadResult
            {
                Outcome = ServerCertificateReadOutcome.ServerUnreachable,
                Detail = ServerMessage.Create(nameof(ServerMessages.ServerCertificateUnreachable), endpoint.Host, endpoint.Port.ToString())
            };
        }

        return new ServerCertificateReadResult
        {
            Outcome = ServerCertificateReadOutcome.Read,
            Diagnostic = reading.Diagnostic,
            ReadAt = reading.Chain?.ReadAt ?? DateTime.UtcNow
        };
    }

    /// <summary>
    /// Whether this Connected System's connector makes encrypted connections at all, and so whether looking at a
    /// server certificate is a thing that can be offered for it.
    /// </summary>
    /// <remarks>
    /// A property of the connector, not of the settings, so it is stable for the life of a Connected System and can
    /// be asked once. Whether the settings currently describe an encrypted connection is a separate question, and one
    /// the read itself answers.
    /// </remarks>
    public async Task<bool> SupportsServerCertificateReadAsync(int connectedSystemId)
    {
        var connectedSystem = await Application.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
        var connectorName = connectedSystem?.ConnectorDefinition?.Name;
        if (string.IsNullOrEmpty(connectorName))
            return false;

        IConnector connector;
        try
        {
            connector = ConnectorFactory.Create(connectorName);
        }
        catch (NotSupportedException)
        {
            return false;
        }

        using var connectorDisposable = connector as IDisposable;
        return connector is IConnectorSecureEndpoint;
    }

    /// <summary>
    /// Adds the certificate a Connected System's server is presenting to the JIM certificate store, having first
    /// confirmed it is still the one the administrator was shown.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System whose endpoint is read.</param>
    /// <param name="expectedFingerprint">The fingerprint the administrator confirmed: a SHA-256 fingerprint or a SHA-1 thumbprint, told apart by length, with or without separators. Matched against every certificate in the chain the server presents now; whichever matches is what gets trusted.</param>
    /// <param name="initiatedBy">Who is trusting it, recorded on the Activity.</param>
    /// <param name="changeReason">Why, recorded on the Activity. A sentence naming the Connected System is used when none is given.</param>
    /// <param name="draftSettingValues">Connectivity settings entered but not yet saved, applied over the saved ones.</param>
    public async Task<ServerCertificateTrustResult> TrustServerCertificateAsync(int connectedSystemId, string expectedFingerprint, MetaverseObject? initiatedBy = null, string? changeReason = null, IReadOnlyCollection<ConnectedSystemSettingValueDraft>? draftSettingValues = null)
    {
        return await TrustServerCertificateCoreAsync(connectedSystemId, expectedFingerprint, changeReason, draftSettingValues,
            (name, data, notes, reason) => AddFromDataAsync(name, data, initiatedBy, notes, reason),
            (id, trustedFor, reason) => UpdateAsync(id, initiatedBy, changeReason: reason, trustedFor: trustedFor));
    }

    /// <summary>
    /// Adds the certificate a Connected System's server is presenting to the JIM certificate store. API-key
    /// initiator overload.
    /// </summary>
    /// <inheritdoc cref="TrustServerCertificateAsync(int, string, MetaverseObject?, string?, IReadOnlyCollection{ConnectedSystemSettingValueDraft})" path="/param"/>
    public async Task<ServerCertificateTrustResult> TrustServerCertificateAsync(int connectedSystemId, string expectedFingerprint, ApiKey initiatedByApiKey, string? changeReason = null, IReadOnlyCollection<ConnectedSystemSettingValueDraft>? draftSettingValues = null)
    {
        return await TrustServerCertificateCoreAsync(connectedSystemId, expectedFingerprint, changeReason, draftSettingValues,
            (name, data, notes, reason) => AddFromDataAsync(name, data, initiatedByApiKey, notes, reason),
            (id, trustedFor, reason) => UpdateAsync(id, initiatedByApiKey, changeReason: reason, trustedFor: trustedFor));
    }

    private async Task<ServerCertificateTrustResult> TrustServerCertificateCoreAsync(
        int connectedSystemId,
        string expectedFingerprint,
        string? changeReason,
        IReadOnlyCollection<ConnectedSystemSettingValueDraft>? draftSettingValues,
        Func<string, byte[], string?, string?, Task<TrustedCertificate>> addAsync,
        Func<Guid, CertificateTrustPurpose, string, Task> updateTrustedForAsync)
    {
        var expected = CertificateFingerprint.Normalise(expectedFingerprint);
        // Reported back as given: a SHA-256 fingerprint in its own field, anything else as the thumbprint it was
        // until SHA-256 was accepted, so a mismatch is shown against the same kind of fingerprint.
        var expectedIsSha256 = CertificateFingerprint.Identify(expected) == CertificateFingerprintKind.Sha256;
        var expectedThumbprint = expectedIsSha256 ? null : expected;
        var expectedSha256 = expectedIsSha256 ? expected : null;
        if (string.IsNullOrEmpty(expected))
        {
            return new ServerCertificateTrustResult
            {
                Outcome = ServerCertificateTrustOutcome.ThumbprintMismatch,
                Detail = ServerMessage.Create(nameof(ServerMessages.TrustThumbprintRequired))
            };
        }

        var (connectedSystem, endpoint, readOutcome, message) = await ResolveSecureEndpointAsync(connectedSystemId, draftSettingValues);
        if (endpoint == null || connectedSystem == null)
            return new ServerCertificateTrustResult { Outcome = ToTrustOutcome(readOutcome), Detail = message };

        var reading = await ReadEndpointAsync(endpoint);
        if (reading?.Chain == null)
        {
            return new ServerCertificateTrustResult
            {
                Outcome = ServerCertificateTrustOutcome.ServerUnreachable,
                ExpectedThumbprint = expectedThumbprint,
                ExpectedFingerprintSha256 = expectedSha256,
                Detail = reading == null
                    ? ServerMessage.Create(nameof(ServerMessages.TrustServerUnreachable), endpoint.Host, endpoint.Port.ToString())
                    : ServerMessage.Create(nameof(ServerMessages.TrustServerOfferedNothing), endpoint.Host, endpoint.Port.ToString())
            };
        }

        // A certificate authority in the chain that cannot be relied on (expired, not a certificate authority, a bad
        // signature) defeats whatever is trusted above it, so trusting anything would report success and change
        // nothing.
        if (reading.Diagnostic.FailureReason == ServerCertificateFailureReason.InvalidChain)
        {
            return new ServerCertificateTrustResult
            {
                Outcome = ServerCertificateTrustOutcome.InvalidChain,
                ExpectedThumbprint = expectedThumbprint,
                ExpectedFingerprintSha256 = expectedSha256,
                Message = reading.Diagnostic.Remediation,
                Detail = reading.Diagnostic.RemediationDetail
            };
        }

        // The fingerprint both selects and verifies: the administrator chose a certificate in the chain JIM assembled
        // (the server's own, an intermediate, or the root), and JIM adds whichever the confirmed fingerprint
        // identifies. Anything else means the server is presenting something other than what was shown, and
        // nothing is added.
        var chain = reading.Chain;
        var chainCertificates = chain.All.ToList();
        var chosenIndex = chainCertificates.FindIndex(certificate => MatchesFingerprint(certificate, expected));

        if (chosenIndex < 0)
        {
            Log.Warning("Refused to trust a certificate for Connected System {ConnectedSystemId}: {Host}:{Port} is presenting {Presented}, not the confirmed {Expected}",
                connectedSystemId, LogSanitiser.Sanitise(endpoint.Host), endpoint.Port, LogSanitiser.Sanitise(chain.Leaf.Thumbprint), LogSanitiser.Sanitise(expected));

            return new ServerCertificateTrustResult
            {
                Outcome = ServerCertificateTrustOutcome.ThumbprintMismatch,
                ExpectedThumbprint = expectedThumbprint,
                ExpectedFingerprintSha256 = expectedSha256,
                PresentedThumbprint = chain.Leaf.Thumbprint,
                PresentedFingerprintSha256 = chain.Leaf.FingerprintSha256,
                Detail = ServerMessage.Create(nameof(ServerMessages.TrustThumbprintMismatch), endpoint.Host)
            };
        }

        var chosen = chainCertificates[chosenIndex];

        // A connection whose driver accepts only a root (Oracle Database over TCPS) would be refused exactly as before
        // with an intermediate or the server's own certificate in the store, so storing one would report success and
        // change nothing. A self-signed server certificate is its own root.
        if (endpoint.TrustAnchorMustBeRoot && (chain.Root == null || !MatchesFingerprint(chain.Root, expected)))
        {
            return new ServerCertificateTrustResult
            {
                Outcome = ServerCertificateTrustOutcome.RootRequired,
                ExpectedThumbprint = expectedThumbprint,
                ExpectedFingerprintSha256 = expectedSha256,
                PresentedThumbprint = chosen.Thumbprint,
                PresentedFingerprintSha256 = chosen.FingerprintSha256,
                Detail = chain.Root != null
                    ? ServerMessage.Create(nameof(ServerMessages.TrustRootRequiredWithRoot), endpoint.ServerDescription, chosen.CommonName, chain.Root.CommonName)
                    : ServerMessage.Create(nameof(ServerMessages.TrustRootRequiredNoRoot), endpoint.ServerDescription)
            };
        }

        var reason = string.IsNullOrWhiteSpace(changeReason)
            ? $"Trusted the certificate presented by {endpoint.Host}:{endpoint.Port} for the '{connectedSystem.Name}' Connected System."
            : changeReason;

        var existing = await Application.Repository.TrustedCertificates.GetByThumbprintAsync(chosen.Thumbprint);
        if (existing != null && existing.TrustedFor.HasFlag(CertificateTrustPurpose.Connectors))
        {
            return new ServerCertificateTrustResult
            {
                Outcome = ServerCertificateTrustOutcome.AlreadyTrusted,
                ExpectedThumbprint = expectedThumbprint,
                ExpectedFingerprintSha256 = expectedSha256,
                PresentedThumbprint = chosen.Thumbprint,
                PresentedFingerprintSha256 = chosen.FingerprintSha256,
                Detail = ServerMessage.Create(nameof(ServerMessages.TrustAlreadyInStore), chosen.CommonName)
            };
        }

        TrustedCertificate certificate;
        if (existing != null)
        {
            // In the store for sign-in only, which does not vouch for Connectors: widen it rather than add a duplicate.
            await updateTrustedForAsync(existing.Id, existing.TrustedFor | CertificateTrustPurpose.Connectors, reason);
            certificate = existing;
        }
        else
        {
            var notes = $"Trusted from the '{connectedSystem.Name}' Connected System, which {endpoint.Host}:{endpoint.Port} presented it to.";
            certificate = await addAsync(chosen.CommonName, chosen.Data, notes, reason);
        }

        // Certificate authorities between the server's certificate and the one chosen that the server does not send:
        // JIM found them by downloading, which a connection cannot be relied on to do (the LDAP Connector's TLS stack
        // never does, and an air-gapped deployment cannot), so without them the chosen certificate could not be
        // linked to the server's. Stored after the choice, so the audit trail reads in the order the decision was made.
        var storedIntermediates = new List<TrustedCertificate>();
        foreach (var intermediate in chainCertificates.Take(chosenIndex).Skip(1).Where(c => c.Source == ServerCertificateChainElementSource.Downloaded))
        {
            var stored = await AddUnlessAlreadyTrustedAsync(intermediate, addAsync, updateTrustedForAsync,
                $"Stored alongside '{chosen.CommonName}' so JIM can link it to the certificate {endpoint.Host}:{endpoint.Port} presents, which does not send this certificate authority itself. Downloaded from {intermediate.DownloadedFrom}.",
                reason);
            storedIntermediates.AddRange(stored == null ? [] : [stored]);
        }

        return new ServerCertificateTrustResult
        {
            Outcome = ServerCertificateTrustOutcome.Trusted,
            Certificate = certificate,
            ExpectedThumbprint = expectedThumbprint,
            ExpectedFingerprintSha256 = expectedSha256,
            PresentedThumbprint = chosen.Thumbprint,
            PresentedFingerprintSha256 = chosen.FingerprintSha256,
            StoredIntermediates = storedIntermediates
        };
    }

    /// <summary>
    /// Adds a certificate to the store for Connectors, or returns null where it is already there. One stored for
    /// sign-in only is widened to Connectors as well.
    /// </summary>
    private async Task<TrustedCertificate?> AddUnlessAlreadyTrustedAsync(
        PresentedServerCertificate certificate,
        Func<string, byte[], string?, string?, Task<TrustedCertificate>> addAsync,
        Func<Guid, CertificateTrustPurpose, string, Task> updateTrustedForAsync,
        string notes,
        string reason)
    {
        var existing = await Application.Repository.TrustedCertificates.GetByThumbprintAsync(certificate.Thumbprint);
        if (existing == null)
            return await addAsync(certificate.CommonName, certificate.Data, notes, reason);

        if (!existing.TrustedFor.HasFlag(CertificateTrustPurpose.Connectors))
            await updateTrustedForAsync(existing.Id, existing.TrustedFor | CertificateTrustPurpose.Connectors, reason);

        return null;
    }

    /// <summary>
    /// Works out which server a Connected System makes its encrypted connection to, by asking that system's own
    /// connector.
    /// </summary>
    /// <remarks>
    /// The endpoint is never named directly by the caller: it is always derived by the connector from a Connected
    /// System's settings, saved or draft. Draft settings exist because JIM refuses to save settings that fail
    /// validation, and a certificate JIM does not trust is a validation failure, so an administrator configuring a
    /// new system has the address on screen and nothing in the database. Accepting them is not a widening: saving a
    /// Connected System already opens a connection to whatever address its settings name, so the same role can
    /// already make JIM connect anywhere.
    /// </remarks>
    private async Task<(ConnectedSystem? System, SecureEndpoint? Endpoint, ServerCertificateReadOutcome Outcome, JimMessage? Detail)> ResolveSecureEndpointAsync(
        int connectedSystemId,
        IReadOnlyCollection<ConnectedSystemSettingValueDraft>? draftSettingValues)
    {
        // Loaded without change tracking, so applying the drafts below cannot reach the database.
        var connectedSystem = await Application.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
        if (connectedSystem == null)
            return (null, null, ServerCertificateReadOutcome.ConnectedSystemNotFound, ServerMessage.Create(nameof(ServerMessages.SecureEndpointSystemNotFound), connectedSystemId.ToString()));

        if (draftSettingValues is { Count: > 0 })
            ConnectedSystemDraftSettings.Apply(connectedSystem, draftSettingValues, Application.ConnectedSystems.ResolveCredentialProtection);

        var connectorName = connectedSystem.ConnectorDefinition?.Name;
        if (string.IsNullOrEmpty(connectorName))
            return (connectedSystem, null, ServerCertificateReadOutcome.NotConfiguredForSecureConnection, ServerMessage.Create(nameof(ServerMessages.SecureEndpointNoConnectorDefinition), connectedSystem.Name));

        IConnector connector;
        try
        {
            connector = ConnectorFactory.Create(connectorName);
        }
        catch (NotSupportedException ex)
        {
            Log.Warning(ex, "Could not create the {ConnectorName} connector to resolve where Connected System {ConnectedSystemId} connects", LogSanitiser.Sanitise(connectorName), connectedSystemId);
            return (connectedSystem, null, ServerCertificateReadOutcome.NotConfiguredForSecureConnection, ServerMessage.Create(nameof(ServerMessages.SecureEndpointConnectorUnavailable), connectorName));
        }

        using var connectorDisposable = connector as IDisposable;

        if (connector is not IConnectorSecureEndpoint secureEndpointConnector)
            return (connectedSystem, null, ServerCertificateReadOutcome.NotConfiguredForSecureConnection, ServerMessage.Create(nameof(ServerMessages.SecureEndpointConnectorNotEncrypted), connectorName));

        var endpoint = secureEndpointConnector.ResolveSecureEndpoint(connectedSystem.SettingValues);
        if (endpoint == null)
            return (connectedSystem, null, ServerCertificateReadOutcome.NotConfiguredForSecureConnection, ServerMessage.Create(nameof(ServerMessages.SecureEndpointNotConfigured), connectedSystem.Name));

        return (connectedSystem, endpoint, ServerCertificateReadOutcome.Read, null);
    }

    /// <summary>
    /// Reads what the server presents, with the JIM certificate store supplied as additional trust anchors so a
    /// certificate the store already vouches for is not misreported as untrusted.
    /// </summary>
    private async Task<ServerCertificateReading?> ReadEndpointAsync(SecureEndpoint endpoint)
    {
        var trustedCertificates = await GetTrustedCertificatesAsync();

        try
        {
            return ServerCertificateReader.Read(endpoint, trustedCertificates);
        }
        finally
        {
            foreach (var certificate in trustedCertificates)
                certificate.Dispose();
        }
    }

    private static bool MatchesFingerprint(PresentedServerCertificate certificate, string expected) =>
        CertificateFingerprint.Matches(expected, certificate.Thumbprint, certificate.FingerprintSha256);

    private static ServerCertificateTrustOutcome ToTrustOutcome(ServerCertificateReadOutcome outcome) => outcome switch
    {
        ServerCertificateReadOutcome.ConnectedSystemNotFound => ServerCertificateTrustOutcome.ConnectedSystemNotFound,
        ServerCertificateReadOutcome.ServerUnreachable => ServerCertificateTrustOutcome.ServerUnreachable,
        _ => ServerCertificateTrustOutcome.NotConfiguredForSecureConnection
    };

    #endregion

    /// <summary>
    /// Works out the SHA-256 fingerprint of every certificate in the store that does not have one recorded: those
    /// added before JIM recorded it. Runs at start-up.
    /// </summary>
    /// <returns>How many fingerprints were recorded.</returns>
    /// <remarks>
    /// A certificate whose data cannot be read (a file registered by path that is missing or unreadable) keeps an
    /// unknown fingerprint, and is tried again at the next start. So does one whose file now holds a different
    /// certificate from the one its thumbprint names: recording that file's fingerprint would describe a certificate
    /// the store never added.
    /// </remarks>
    public async Task<int> RecordMissingFingerprintsAsync()
    {
        var missing = (await Application.Repository.TrustedCertificates.GetAllAsync())
            .Where(c => string.IsNullOrEmpty(c.FingerprintSha256))
            .ToList();

        if (missing.Count == 0)
            return 0;

        var recorded = 0;
        foreach (var certificate in missing)
        {
            var der = await GetDerEncodedDataAsync(certificate);
            if (der == null)
                continue;

            using var x509 = X509CertificateLoader.LoadCertificate(der);
            if (!string.Equals(x509.Thumbprint, certificate.Thumbprint, StringComparison.OrdinalIgnoreCase))
            {
                Log.Warning("RecordMissingFingerprintsAsync: Trusted certificate '{Name}' (ID: {Id}) no longer holds the certificate it was added with, so its SHA-256 fingerprint is left unknown",
                    LogSanitiser.Sanitise(certificate.Name), certificate.Id);
                continue;
            }

            await Application.Repository.TrustedCertificates.SetFingerprintSha256Async(certificate.Id, CertificateFingerprint.Sha256(x509));
            recorded++;
        }

        Log.Information("RecordMissingFingerprintsAsync: Recorded the SHA-256 fingerprint of {Recorded} of {Missing} trusted certificate(s) that had none",
            recorded, missing.Count);
        return recorded;
    }

    /// <summary>
    /// Gets the enabled certificates trusted for Connectors, as X509Certificate2 objects.
    /// Implements ICertificateProvider for use by connectors.
    /// </summary>
    public async Task<List<X509Certificate2>> GetTrustedCertificatesAsync()
    {
        return await LoadTrustedForAsync(CertificateTrustPurpose.Connectors);
    }

    /// <summary>
    /// Gets the enabled certificates trusted for sign-in: the ones that vouch for the identity provider.
    /// </summary>
    public async Task<List<X509Certificate2>> GetSignInTrustedCertificatesAsync()
    {
        return await LoadTrustedForAsync(CertificateTrustPurpose.SignIn);
    }

    private async Task<List<X509Certificate2>> LoadTrustedForAsync(CertificateTrustPurpose purpose)
    {
        var certificates = await GetEnabledAsync();
        var x509Certs = new List<X509Certificate2>();

        foreach (var cert in certificates.Where(c => c.TrustedFor.HasFlag(purpose)))
        {
            try
            {
                var x509 = await LoadX509CertificateAsync(cert);
                if (x509 != null)
                    x509Certs.Add(x509);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed to load certificate '{Name}' (ID: {Id})", cert.Name, cert.Id);
            }
        }

        return x509Certs;
    }

    /// <summary>
    /// Gets a Trusted Certificate's DER encoding, for export. A certificate registered by file path is read from that
    /// file, exactly as connections read it; an uploaded one comes from its stored data, whether that was PEM or DER.
    /// </summary>
    /// <returns>The DER-encoded certificate, or null when it cannot be read: no stored data, a missing or unreadable
    /// file, or a file that no longer holds a certificate.</returns>
    /// <remarks>The bytes are always re-encoded from a parsed certificate, so an export can only ever return a
    /// certificate, never whatever else may have been written to a registered path since.</remarks>
    public async Task<byte[]?> GetDerEncodedDataAsync(TrustedCertificate certificate)
    {
        try
        {
            using var x509 = await LoadX509CertificateAsync(certificate);
            return x509?.RawData;
        }
        catch (CryptographicException ex)
        {
            Log.Warning(ex, "Trusted certificate '{Name}' (ID: {Id}) could not be parsed for export", LogSanitiser.Sanitise(certificate.Name), certificate.Id);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "Trusted certificate '{Name}' (ID: {Id}) could not be read for export", LogSanitiser.Sanitise(certificate.Name), certificate.Id);
            return null;
        }
    }

    /// <summary>
    /// Loads an X509Certificate2 from a TrustedCertificate record.
    /// </summary>
    private async Task<X509Certificate2?> LoadX509CertificateAsync(TrustedCertificate certificate)
    {
        byte[] certData;

        if (certificate.SourceType == CertificateSourceType.Uploaded)
        {
            if (certificate.CertificateData == null)
                return null;
            certData = certificate.CertificateData;
        }
        else
        {
            if (string.IsNullOrEmpty(certificate.FilePath) || !File.Exists(certificate.FilePath))
                return null;
            certData = await File.ReadAllBytesAsync(certificate.FilePath);
        }

        return ParseCertificate(certData);
    }

    /// <summary>
    /// Captures a versioned, metadata-only configuration snapshot of a Trusted Certificate onto its audit Activity
    /// via the shared ConfigurationChangeCaptureService (which owns the toggle, dedupe-guard, versioning and
    /// best-effort behaviours). The certificate is reloaded so the snapshot reflects persisted truth; call it after
    /// the change has been persisted.
    /// </summary>
    private async Task CaptureConfigurationChangeAsync(Activity activity, Guid certificateId, string? changeReason)
    {
        await Application.ConfigurationChangeCapture.CaptureChangeAsync(activity, changeReason,
            ActivityTargetType.TrustedCertificate, certificateId,
            async hashKey =>
            {
                var persisted = await Application.Repository.TrustedCertificates.GetByIdAsync(certificateId);
                return persisted == null ? null : Application.ConfigurationSnapshots.CreateSnapshot(persisted, hashKey);
            },
            $"Trusted Certificate {certificateId}");
    }

    /// <summary>
    /// Captures a tombstone snapshot of a Trusted Certificate onto its delete Activity, before the certificate is
    /// removed. Matching the other configuration types' deletion behaviour, this does not set
    /// <see cref="Activity.TrustedCertificateId"/> or a version: the certificate is deleted before the Activity
    /// completes, so the Activity is left unlinked and the snapshot is surfaced via the Activity itself rather than
    /// the object's history.
    /// </summary>
    private async Task CaptureConfigurationDeletionAsync(Activity activity, TrustedCertificate certificate, string? changeReason)
    {
        await Application.ConfigurationChangeCapture.CaptureDeletionAsync(activity, changeReason,
            hashKey => Task.FromResult<ConfigurationSnapshot?>(Application.ConfigurationSnapshots.CreateSnapshot(certificate, hashKey)),
            $"Trusted Certificate {certificate.Id}");
    }

    /// <summary>
    /// A certificate trusted for nothing would sit in the store doing nothing while looking as though it mattered.
    /// </summary>
    private static void RequirePurpose(CertificateTrustPurpose trustedFor)
    {
        const CertificateTrustPurpose known = CertificateTrustPurpose.Connectors | CertificateTrustPurpose.SignIn;
        if (trustedFor == CertificateTrustPurpose.None || (trustedFor & ~known) != 0)
            throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.CertificateTrustPurposeRequired)), nameof(trustedFor));
    }

    /// <summary>
    /// Parses certificate data (PEM or DER encoded) into an X509Certificate2.
    /// </summary>
    private static X509Certificate2 ParseCertificate(byte[] certificateData)
    {
        try
        {
            // Try DER format first using the new X509CertificateLoader (.NET 9+)
            return X509CertificateLoader.LoadCertificate(certificateData);
        }
        catch
        {
            // Try PEM format - X509Certificate2.CreateFromPem is still the correct API for PEM
            var pemString = System.Text.Encoding.UTF8.GetString(certificateData);
            return X509Certificate2.CreateFromPem(pemString);
        }
    }
}
