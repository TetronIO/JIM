// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.AuthenticatedEncryption;
using Microsoft.AspNetCore.DataProtection.AuthenticatedEncryption.ConfigurationModel;
using Microsoft.Extensions.DependencyInjection;
using Serilog;

namespace JIM.Application.Services;

/// <summary>
/// The one Data Protection configuration JIM uses. The web, worker and scheduler hosts register it with
/// <see cref="AddJimDataProtection"/>, and code outside dependency injection gets a provider from
/// <see cref="CreateProvider"/>. Both write to the same key directory, so they must configure keys identically:
/// whichever creates a key decides its algorithms and lifetime for everyone.
/// </summary>
public static class DataProtectionHelper
{
    private const string ApplicationName = "JIM";

    /// <summary>
    /// How long a new key is used to encrypt new data. Ten years, so keys do not rotate automatically. An expired
    /// key is never deleted and still decrypts what it encrypted; expiry only stops it encrypting new data.
    /// </summary>
    public static readonly TimeSpan KeyLifetime = TimeSpan.FromDays(3650);

    /// <summary>
    /// Registers JIM's Data Protection configuration, with keys in the directory
    /// <see cref="GetDataProtectionKeysPath"/> chooses.
    /// </summary>
    public static IDataProtectionBuilder AddJimDataProtection(this IServiceCollection services)
    {
        var keysDirectory = new DirectoryInfo(GetDataProtectionKeysPath());
        Log.Information("DataProtectionHelper: Encryption keys are stored in {Path}", keysDirectory.FullName);
        return Configure(services.AddDataProtection(), keysDirectory);
    }

    /// <summary>
    /// Creates a provider with JIM's Data Protection configuration, for code that has no service provider to
    /// resolve one from. It reads and writes the same keys as the hosts.
    /// </summary>
    public static IDataProtectionProvider CreateProvider()
    {
        var keysDirectory = new DirectoryInfo(GetDataProtectionKeysPath());
        return DataProtectionProvider.Create(keysDirectory, builder => Configure(builder, keysDirectory));
    }

    private static IDataProtectionBuilder Configure(IDataProtectionBuilder builder, DirectoryInfo keysDirectory) =>
        builder
            .SetApplicationName(ApplicationName)
            // AES-256-GCM: FIPS-approved authenticated encryption. GCM authenticates the ciphertext itself, so the
            // validation algorithm is not used with it.
            .UseCryptographicAlgorithms(new AuthenticatedEncryptorConfiguration
            {
                EncryptionAlgorithm = EncryptionAlgorithm.AES_256_GCM,
                ValidationAlgorithm = ValidationAlgorithm.HMACSHA256
            })
            .PersistKeysToFileSystem(keysDirectory)
            .SetDefaultKeyLifetime(KeyLifetime);

    /// <summary>
    /// Gets the path for storing Data Protection encryption keys.
    /// Priority: 1) JIM_ENCRYPTION_KEY_PATH env var, 2) /data/keys (Docker), 3) app data directory
    /// </summary>
    public static string GetDataProtectionKeysPath()
    {
        // 1. Check for explicit environment variable
        var envPath = Environment.GetEnvironmentVariable(JIM.Models.Core.Constants.Config.EncryptionKeyPath);
        if (!string.IsNullOrEmpty(envPath))
        {
            Log.Verbose("DataProtectionHelper: Using encryption key path from environment: {Path}", envPath);
            EnsureDirectoryExists(envPath);
            return envPath;
        }

        // 2. Check for Docker volume mount (common in containerised deployments)
        const string dockerPath = "/data/keys";
        if (Directory.Exists("/data"))
        {
            Log.Verbose("DataProtectionHelper: Using Docker volume for encryption keys: {Path}", dockerPath);
            EnsureDirectoryExists(dockerPath);
            return dockerPath;
        }

        // 3. Fallback to application data directory (platform-specific)
        // Linux: ~/.local/share/JIM/keys
        // Windows: %LOCALAPPDATA%\JIM\keys
        // Container: JIM/keys (relative to app directory if LocalApplicationData is empty)
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var appDataPath = Path.Combine(
            localAppData,
            "JIM",
            "keys");

        // If LocalApplicationData is empty (common in containers), this will be a relative path
        // which resolves to the application's working directory
        Log.Verbose("DataProtectionHelper: Using application data directory for encryption keys: {Path}", appDataPath);
        EnsureDirectoryExists(appDataPath);
        return appDataPath;
    }

    /// <summary>
    /// Ensures a directory exists, creating it with restricted permissions if necessary.
    /// </summary>
    private static void EnsureDirectoryExists(string path)
    {
        if (Directory.Exists(path))
            return;

        try
        {
            var directoryInfo = Directory.CreateDirectory(path);

            // On Unix-like systems, set restrictive permissions (700 = owner only)
            if (!OperatingSystem.IsWindows())
            {
                try
                {
                    directoryInfo.UnixFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
                    Log.Verbose("DataProtectionHelper: Created key directory with restricted permissions: {Path}", path);
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "DataProtectionHelper: Could not set restrictive permissions on key directory: {Path}. Please secure manually.", path);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "DataProtectionHelper: Failed to create key directory: {Path}", path);
            throw;
        }
    }
}
