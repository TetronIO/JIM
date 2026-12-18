// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Xml.Linq;
using JIM.Application.Services;
using JIM.Models.Core;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;

namespace JIM.Worker.Tests.Services;

/// <summary>
/// The worker and the application layer encrypt through <see cref="DataProtectionHelper.CreateProvider"/>, against
/// the same key directory the three hosts configure for themselves. Whichever of them creates a key decides its
/// lifetime, so they must all configure the same one.
/// </summary>
[TestFixture]
[NonParallelizable] // sets the process-wide key path environment variable
public class DataProtectionHelperTests
{
    private string _keysPath = null!;
    private string? _previousKeyPath;

    [SetUp]
    public void SetUp()
    {
        _keysPath = Path.Combine(Path.GetTempPath(), "jim-dp-tests-" + Guid.NewGuid().ToString("N")); // random-id: temporary directory name
        _previousKeyPath = Environment.GetEnvironmentVariable(Constants.Config.EncryptionKeyPath);
        Environment.SetEnvironmentVariable(Constants.Config.EncryptionKeyPath, _keysPath);
    }

    [TearDown]
    public void TearDown()
    {
        Environment.SetEnvironmentVariable(Constants.Config.EncryptionKeyPath, _previousKeyPath);
        if (Directory.Exists(_keysPath))
            Directory.Delete(_keysPath, recursive: true);
    }

    [Test]
    public void CreateProvider_FirstProtect_CreatesKeyWithTenYearLifetime()
    {
        var provider = DataProtectionHelper.CreateProvider();

        provider.CreateProtector("test").Protect("secret");

        Assert.That(ReadOnlyKeyLifetime(), Is.EqualTo(TimeSpan.FromDays(3650)).Within(TimeSpan.FromMinutes(1)));
    }

    [Test]
    public void AddJimDataProtection_FirstProtect_CreatesKeyWithTenYearLifetime()
    {
        using var services = new ServiceCollection().AddLogging().AddJimDataProtection().Services.BuildServiceProvider();

        services.GetRequiredService<IDataProtectionProvider>().CreateProtector("test").Protect("secret");

        Assert.That(ReadOnlyKeyLifetime(), Is.EqualTo(DataProtectionHelper.KeyLifetime).Within(TimeSpan.FromMinutes(1)));
    }

    [Test]
    public void CreateProvider_ValueProtectedByHost_UnprotectsWithTheHostsKey()
    {
        using var services = new ServiceCollection().AddLogging().AddJimDataProtection().Services.BuildServiceProvider();
        var protectedByHost = services.GetRequiredService<IDataProtectionProvider>().CreateProtector("test").Protect("secret");

        var unprotected = DataProtectionHelper.CreateProvider().CreateProtector("test").Unprotect(protectedByHost);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(unprotected, Is.EqualTo("secret"));
            Assert.That(Directory.GetFiles(_keysPath, "key-*.xml"), Has.Length.EqualTo(1), "The helper should use the host's key, not create its own.");
        }
    }

    private TimeSpan ReadOnlyKeyLifetime()
    {
        var keyFiles = Directory.GetFiles(_keysPath, "key-*.xml");
        Assert.That(keyFiles, Has.Length.EqualTo(1), "Expected exactly one key to be created.");

        var key = XDocument.Load(keyFiles[0]).Root!;
        var created = DateTimeOffset.Parse(key.Element("creationDate")!.Value);
        var expires = DateTimeOffset.Parse(key.Element("expirationDate")!.Value);
        return expires - created;
    }
}
