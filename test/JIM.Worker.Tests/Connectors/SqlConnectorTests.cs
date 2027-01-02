// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Connectors;
using JIM.Connectors.Sql;
using JIM.Connectors.Sql.Providers;
using JIM.Models.Connectors;
using JIM.Models.Staging;
using NUnit.Framework;
using Serilog;
using System.Data;
using System.Data.Common;
using ILogger = Serilog.ILogger;

namespace JIM.Worker.Tests.Connectors;

/// <summary>
/// Covers the JIM SQL Connector's declared shape: what it says it can do, what it asks an
/// administrator for, where it says it connects, and what happens when a database cannot be reached.
/// No test here touches a database server; the dialect seam is substituted instead.
/// </summary>
[TestFixture]
public class SqlConnectorTests
{
    private SqlConnector _connector = null!;
    private ILogger _logger = null!;

    [SetUp]
    public void SetUp()
    {
        _connector = new SqlConnector();
        _logger = new LoggerConfiguration().CreateLogger();
    }

    [TearDown]
    public void TearDown()
    {
        _connector.Dispose();
        (_logger as IDisposable)?.Dispose();
    }

    #region IConnector members

    [Test]
    public void Name_ReturnsSqlConnectorConstant()
    {
        Assert.That(_connector.Name, Is.EqualTo(ConnectorConstants.SqlConnectorName));
    }

    [Test]
    public void Description_IsSupplied()
    {
        Assert.That(_connector.Description, Is.Not.Null.And.Not.Empty);
    }

    #endregion

    #region IConnectorCapabilities members

    [Test]
    public void Capabilities_MatchSqlConnectorContract()
    {
        // The declaration the PRD's requirement 19 fixes. These are mirrored to the database by
        // reflection, so what is written here is what an administrator is offered in the portal.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_connector.SupportsFullImport, Is.True, nameof(_connector.SupportsFullImport));
            Assert.That(_connector.SupportsDeltaImport, Is.True, nameof(_connector.SupportsDeltaImport));
            Assert.That(_connector.SupportsExport, Is.True, nameof(_connector.SupportsExport));
            Assert.That(_connector.SupportsPaging, Is.True, nameof(_connector.SupportsPaging));
            Assert.That(_connector.SupportsAutoConfirmExport, Is.True, nameof(_connector.SupportsAutoConfirmExport));
            Assert.That(_connector.SupportsUserSelectedExternalId, Is.True, nameof(_connector.SupportsUserSelectedExternalId));

            // Oracle has one numeric type, so a catalogue that reports NUMBER(10) cannot say whether the
            // estate means a whole number, a counter or a fractional figure. JIM infers the narrowest safe
            // type, and the administrator overrules it per attribute when the declaration understates what
            // the column is for (#1354).
            Assert.That(_connector.SupportsUserSelectedAttributeTypes, Is.True, nameof(_connector.SupportsUserSelectedAttributeTypes));

            Assert.That(_connector.SupportsPartitions, Is.False, nameof(_connector.SupportsPartitions));
            Assert.That(_connector.SupportsPartitionContainers, Is.False, nameof(_connector.SupportsPartitionContainers));
            Assert.That(_connector.SupportsSecondaryExternalId, Is.False, nameof(_connector.SupportsSecondaryExternalId));
            Assert.That(_connector.SupportsFilePaths, Is.False, nameof(_connector.SupportsFilePaths));
            Assert.That(_connector.SupportsParallelExport, Is.False, nameof(_connector.SupportsParallelExport));
            Assert.That(_connector.SupportsPasswordSet, Is.False, nameof(_connector.SupportsPasswordSet));
            Assert.That(_connector.SupportsPasswordPolicyDiscovery, Is.False, nameof(_connector.SupportsPasswordPolicyDiscovery));
        }
    }

    #endregion

    #region Settings declaration

    [Test]
    public void GetSettings_SettingNames_AreUnique()
    {
        var names = _connector.GetSettings().Select(s => s.Name).ToList();

        Assert.That(names, Is.Unique, "Setting values are matched to settings by name, so a duplicate name is ambiguous.");
    }

    [Test]
    public void GetSettings_NoSettingIsNamedMode()
    {
        // ConnectedSystemExtensions keys File Connector semantics to a setting literally named "Mode",
        // so any other Connector declaring one would inherit behaviour that has nothing to do with it.
        Assert.That(_connector.GetSettings().Select(s => s.Name), Has.No.Member("Mode"));
    }

    [Test]
    public void GetSettings_DatabaseType_IsRequiredDropDownOfTheSupportedDatabases()
    {
        var setting = GetSetting(SqlConnectorConstants.SettingDatabaseType);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(setting.Required, Is.True);
            Assert.That(setting.Category, Is.EqualTo(ConnectedSystemSettingCategory.Connectivity));
            Assert.That(setting.Type, Is.EqualTo(ConnectedSystemSettingType.DropDown));
            Assert.That(setting.DropDownValues, Is.EquivalentTo(new[]
            {
                SqlConnectorConstants.DatabaseTypeSqlServer,
                SqlConnectorConstants.DatabaseTypeOracle,
                SqlConnectorConstants.DatabaseTypePostgreSql
            }));
        }
    }

    [Test]
    public void GetSettings_Password_IsEncryptedAtRestAndCarriesNoDefault()
    {
        var setting = GetSetting(SqlConnectorConstants.SettingPassword);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(setting.Type, Is.EqualTo(ConnectedSystemSettingType.StringEncrypted),
                "The password must be encrypted at rest through the existing credential protection mechanism.");
            Assert.That(setting.Required, Is.True);
            Assert.That(setting.DefaultStringValue, Is.Null, "Defaults are never applied to encrypted settings, so declaring one would mislead.");
        }
    }

    [Test]
    public void GetSettings_DatabaseTimeZone_IsRequiredAndVisiblyDefaultsToUtc()
    {
        var setting = GetSetting(SqlConnectorConstants.SettingDatabaseTimeZone);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(setting.Required, Is.True, "Zoneless date and time columns are ambiguous, so the interpretation is never left unstated.");
            Assert.That(setting.Type, Is.EqualTo(ConnectedSystemSettingType.String),
                "A String setting is what carries its default value through to the administrator; a Text setting would show empty.");
            Assert.That(setting.DefaultStringValue, Is.EqualTo(SqlConnectorConstants.DefaultDatabaseTimeZone));
            Assert.That(setting.DefaultStringValue, Is.EqualTo("UTC"));
        }
    }

    [Test]
    public void GetSettings_ConnectionTimeout_IsAnIntegerWithADefault()
    {
        var setting = GetSetting(SqlConnectorConstants.SettingConnectionTimeout);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(setting.Type, Is.EqualTo(ConnectedSystemSettingType.Integer));
            Assert.That(setting.DefaultIntValue, Is.EqualTo(SqlConnectorConstants.DefaultConnectionTimeoutSeconds));
        }
    }

    [Test]
    public void GetSettings_SqlServerEncryption_IsAnOnByDefaultCheckboxAskedOnlyOfSqlServer()
    {
        // Microsoft.Data.SqlClient has defaulted Encrypt to Mandatory since version 4.0, so a modern
        // estate already encrypts. JIM matching that is what stops a new Connected System quietly being
        // the least secure thing on the network. It stays administrator-controllable because an estate
        // with a broken certificate estate has to be able to proceed deliberately.
        var setting = GetSetting(SqlConnectorConstants.SettingSqlServerEncryptConnection);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(setting.Type, Is.EqualTo(ConnectedSystemSettingType.CheckBox));
            Assert.That(setting.DefaultCheckboxValue, Is.True, "Encryption is on unless an administrator turns it off.");
            Assert.That(setting.RequiredWhenSetting, Is.EqualTo(SqlConnectorConstants.SettingDatabaseType));
            Assert.That(setting.RequiredWhenValue, Is.EqualTo(SqlConnectorConstants.DatabaseTypeSqlServer));
        }
    }

    [Test]
    public void GetSettings_OracleEncryption_IsAModeDefaultingToNativeNetworkEncryption()
    {
        // TCPS needs a certificate and a separately configured listener, and is comparatively rare.
        // Native Network Encryption needs neither and is how Oracle estates ordinarily encrypt client
        // traffic, so offering only TCPS would push administrators towards the harder configuration.
        var setting = GetSetting(SqlConnectorConstants.SettingOracleEncryption);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(setting.Type, Is.EqualTo(ConnectedSystemSettingType.DropDown));
            Assert.That(setting.DropDownValues, Is.EquivalentTo(new[]
            {
                SqlConnectorConstants.OracleEncryptionNativeNetworkEncryption,
                SqlConnectorConstants.OracleEncryptionTcps,
                SqlConnectorConstants.OracleEncryptionNone
            }));
            Assert.That(setting.DefaultStringValue, Is.EqualTo(SqlConnectorConstants.OracleEncryptionNativeNetworkEncryption));
            Assert.That(setting.RequiredWhenSetting, Is.EqualTo(SqlConnectorConstants.SettingDatabaseType));
            Assert.That(setting.RequiredWhenValue, Is.EqualTo(SqlConnectorConstants.DatabaseTypeOracle));
        }
    }

    [Test]
    public void GetSettings_EachDialectIsAskedAboutEncryptionInItsOwnTerms()
    {
        // One checkbox cannot express both dialects: for Oracle Database it would have meant TCPS, which
        // is not what an Oracle estate ordinarily runs.
        var sqlServerValues = CreateSettingValues();
        SetString(sqlServerValues, SqlConnectorConstants.SettingDatabaseType, SqlConnectorConstants.DatabaseTypeSqlServer);

        var oracleValues = CreateSettingValues();
        SetString(oracleValues, SqlConnectorConstants.SettingDatabaseType, SqlConnectorConstants.DatabaseTypeOracle);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(IsRelevant(sqlServerValues, SqlConnectorConstants.SettingSqlServerEncryptConnection), Is.True);
            Assert.That(IsRelevant(sqlServerValues, SqlConnectorConstants.SettingOracleEncryption), Is.False);

            Assert.That(IsRelevant(oracleValues, SqlConnectorConstants.SettingOracleEncryption), Is.True);
            Assert.That(IsRelevant(oracleValues, SqlConnectorConstants.SettingSqlServerEncryptConnection), Is.False);
        }
    }

    [Test]
    public void GetSettings_OracleTypeMappingOptIns_AreCheckBoxesDefaultingToOff()
    {
        // Neither reinterpretation is inferable from the catalogue, so both start off: guessing would
        // silently change what a NUMBER(1) or a RAW(16) column means.
        foreach (var name in new[] { SqlConnectorConstants.SettingTreatNumber1AsBoolean, SqlConnectorConstants.SettingTreatRaw16AsGuid })
        {
            var setting = GetSetting(name);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(setting.Type, Is.EqualTo(ConnectedSystemSettingType.CheckBox), name);
                Assert.That(setting.DefaultCheckboxValue, Is.False, name);
                Assert.That(setting.RequiredWhenSetting, Is.EqualTo(SqlConnectorConstants.SettingDatabaseType), name);
                Assert.That(setting.RequiredWhenValue, Is.EqualTo(SqlConnectorConstants.DatabaseTypeOracle), name);
            }
        }
    }

    [Test]
    public void GetSettings_EveryRequiredWhenSetting_NamesASettingThatExistsAndAValueItCanHold()
    {
        var settings = _connector.GetSettings();

        foreach (var setting in settings.Where(s => !string.IsNullOrEmpty(s.RequiredWhenSetting)))
        {
            var controller = settings.SingleOrDefault(s => s.Name == setting.RequiredWhenSetting);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(controller, Is.Not.Null,
                    $"'{setting.Name}' is conditional on '{setting.RequiredWhenSetting}', which is not a setting this Connector declares; the condition could never be met.");
                Assert.That(setting.RequiredWhenValue, Is.Not.Null.And.Not.Empty, $"'{setting.Name}' declares a condition with no value to compare against.");
            }

            if (controller!.Type == ConnectedSystemSettingType.DropDown)
                Assert.That(controller.DropDownValues, Has.Member(setting.RequiredWhenValue),
                    $"'{setting.Name}' waits for '{controller.Name}' to hold '{setting.RequiredWhenValue}', which is not one of its options.");

            if (controller.Type == ConnectedSystemSettingType.CheckBox)
                Assert.That(setting.RequiredWhenValue, Is.EqualTo("true").Or.EqualTo("false"),
                    $"A checkbox controller's value is compared as \"true\" or \"false\"; '{setting.Name}' waits for '{setting.RequiredWhenValue}'.");
        }
    }

    [Test]
    public void GetSettings_ConditionalSettings_ComeAfterTheSettingTheyDependOn()
    {
        // Settings render in declaration order, so a condition whose controller is further down the
        // form asks an administrator to answer a question before the one that reveals it.
        var settings = _connector.GetSettings();

        foreach (var setting in settings.Where(s => !string.IsNullOrEmpty(s.RequiredWhenSetting)))
        {
            var controllerIndex = settings.FindIndex(s => s.Name == setting.RequiredWhenSetting);
            var settingIndex = settings.FindIndex(s => s.Name == setting.Name);

            Assert.That(controllerIndex, Is.LessThan(settingIndex),
                $"'{setting.Name}' is revealed by '{setting.RequiredWhenSetting}', which is declared after it.");
        }
    }

    [Test]
    public void GetSettings_NoSettingDeclaresARequiredGroup()
    {
        // Deliberate: required-group validation is not gated by a setting's RequiredWhen condition
        // (ConnectorSettingValidator.Validate), so a group of Oracle-only settings would block saving a
        // Microsoft SQL Server Connected System. The either/or choice is expressed with conditions instead.
        Assert.That(_connector.GetSettings().Select(s => s.RequiredGroup), Has.All.Null.Or.Empty);
    }

    [Test]
    public void GetSettings_ForAMicrosoftSqlServerSystem_AsksForADatabaseNameAndNotForOracleDetails()
    {
        var settingValues = CreateSettingValues();
        SetString(settingValues, SqlConnectorConstants.SettingDatabaseType, SqlConnectorConstants.DatabaseTypeSqlServer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(IsRequired(settingValues, SqlConnectorConstants.SettingDatabaseName), Is.True);
            Assert.That(IsRelevant(settingValues, SqlConnectorConstants.SettingOracleDatabaseIdentifiedBy), Is.False);
            Assert.That(IsRelevant(settingValues, SqlConnectorConstants.SettingOracleServiceName), Is.False);
            Assert.That(IsRelevant(settingValues, SqlConnectorConstants.SettingOracleSid), Is.False);
        }
    }

    [Test]
    public void GetSettings_ForAnOracleSystem_AsksHowTheDatabaseIsIdentifiedAndNotForADatabaseName()
    {
        var settingValues = CreateSettingValues();
        SetString(settingValues, SqlConnectorConstants.SettingDatabaseType, SqlConnectorConstants.DatabaseTypeOracle);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(IsRelevant(settingValues, SqlConnectorConstants.SettingDatabaseName), Is.False);
            Assert.That(IsRequired(settingValues, SqlConnectorConstants.SettingOracleDatabaseIdentifiedBy), Is.True);

            // Until that question is answered neither field is asked for, which is what keeps the
            // either/or choice expressible: only ever one of them is required.
            Assert.That(IsRelevant(settingValues, SqlConnectorConstants.SettingOracleServiceName), Is.False);
            Assert.That(IsRelevant(settingValues, SqlConnectorConstants.SettingOracleSid), Is.False);
        }
    }

    [Test]
    public void GetSettings_ForAnOracleSystemIdentifiedByServiceName_AsksForTheServiceNameOnly()
    {
        var settingValues = CreateSettingValues();
        SetString(settingValues, SqlConnectorConstants.SettingDatabaseType, SqlConnectorConstants.DatabaseTypeOracle);
        SetString(settingValues, SqlConnectorConstants.SettingOracleDatabaseIdentifiedBy, SqlConnectorConstants.OracleIdentifiedByServiceName);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(IsRequired(settingValues, SqlConnectorConstants.SettingOracleServiceName), Is.True);
            Assert.That(IsRelevant(settingValues, SqlConnectorConstants.SettingOracleSid), Is.False);
        }
    }

    [Test]
    public void GetSettings_ForAnOracleSystemIdentifiedBySid_AsksForTheSidOnly()
    {
        var settingValues = CreateSettingValues();
        SetString(settingValues, SqlConnectorConstants.SettingDatabaseType, SqlConnectorConstants.DatabaseTypeOracle);
        SetString(settingValues, SqlConnectorConstants.SettingOracleDatabaseIdentifiedBy, SqlConnectorConstants.OracleIdentifiedBySid);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(IsRequired(settingValues, SqlConnectorConstants.SettingOracleSid), Is.True);
            Assert.That(IsRelevant(settingValues, SqlConnectorConstants.SettingOracleServiceName), Is.False);
        }
    }

    [Test]
    public void GetSettings_ObjectTypes_IsARequiredTextSettingInTheSchemaCategoryCarryingAnExample()
    {
        var setting = GetSetting(SqlConnectorConstants.SettingObjectTypes);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(setting.Required, Is.True, "A Connected System with no object types can do nothing at all.");
            Assert.That(setting.Category, Is.EqualTo(ConnectedSystemSettingCategory.Schema));
            Assert.That(setting.Type, Is.EqualTo(ConnectedSystemSettingType.Text), "The document is multi-line, so it needs a Text setting rather than a String one.");
            Assert.That(setting.Description, Does.Contain("anchorColumns"), "The Description is where an administrator finds the document's shape.");
            Assert.That(setting.Example, Is.EqualTo(SqlConnectorConstants.ObjectTypesExample), "The example to copy is carried separately so the portal can show it as a code block.");
            Assert.That(setting.Description, Does.Not.Contain(SqlConnectorConstants.ObjectTypesExample), "An example left inside the Description is rendered as one run-on paragraph.");
        }
    }

    [Test]
    public void GetSettings_DeltaImportMode_CarriesNoDocumentExample()
    {
        var setting = GetSetting(SqlConnectorConstants.SettingDeltaImportMode);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(setting.Example, Is.Null,
                "the setting is a choice of mode; what each mode needs is set on each Object Type, so a JSON document beneath a drop-down only confuses (#2570)");
            Assert.That(setting.Description, Does.Not.Contain("{"));
        }
    }

    #endregion

    #region IConnectorSecureEndpoint members

    [Test]
    public void ResolveSecureEndpoint_SqlServerEncryptionTurnedOff_ReturnsNull()
    {
        // The null answer is what stops the shared certificate diagnosis path probing a host that this
        // Connected System never connects to over TLS.
        var settingValues = CreateSqlServerSettingValues(encrypt: false);

        Assert.That(_connector.ResolveSecureEndpoint(settingValues), Is.Null);
    }

    [Test]
    public void ResolveSecureEndpoint_SqlServerEncrypted_ReturnsTheConfiguredHostAndPort()
    {
        var settingValues = CreateSqlServerSettingValues(encrypt: true);
        SetInt(settingValues, SqlConnectorConstants.SettingPort, 14330);
        SetInt(settingValues, SqlConnectorConstants.SettingConnectionTimeout, 45);

        var endpoint = _connector.ResolveSecureEndpoint(settingValues);

        Assert.That(endpoint, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(endpoint!.Host, Is.EqualTo("db.example.com"));
            Assert.That(endpoint.Port, Is.EqualTo(14330));
            Assert.That(endpoint.Timeout, Is.EqualTo(TimeSpan.FromSeconds(45)));
            Assert.That(endpoint.ServerDescription, Is.Not.Null.And.Not.Empty);
            Assert.That(endpoint.SecureTransportName, Is.EqualTo("TLS"));
        }
    }

    [Test]
    public void ResolveSecureEndpoint_SqlServerEncrypted_FramesTheHandshakeInTdsPreLoginPackets()
    {
        // SQL Server does not answer a bare TLS handshake on its port: a TDS 7.x client negotiates
        // encryption in a PRELOGIN exchange first and then carries the handshake inside PRELOGIN
        // packets. A probe that opens plain TLS sees the connection reset, reports nothing, and the
        // certificate an administrator added in Admin > Certificates is never offered to the driver.
        var settingValues = CreateSqlServerSettingValues(encrypt: true);

        var endpoint = _connector.ResolveSecureEndpoint(settingValues);

        Assert.That(endpoint!.HandshakeFraming, Is.EqualTo(SecureHandshakeFraming.TdsPreLogin));
    }

    [Test]
    public void ResolveSecureEndpoint_SqlServerLeftAtItsDefaults_ReturnsAnEndpoint()
    {
        // Nothing was said about encryption, and the default is to encrypt, so there is a certificate
        // to look at. Answering null here would silently skip the trust diagnosis on the common case.
        var settingValues = CreateSettingValues();
        SetString(settingValues, SqlConnectorConstants.SettingDatabaseType, SqlConnectorConstants.DatabaseTypeSqlServer);
        SetString(settingValues, SqlConnectorConstants.SettingHost, "db.example.com");

        Assert.That(_connector.ResolveSecureEndpoint(settingValues), Is.Not.Null);
    }

    [Test]
    public void ResolveSecureEndpoint_OracleNativeNetworkEncryption_ReturnsNull()
    {
        // Native Network Encryption is not TLS: it is negotiated inside the Oracle Net session and there
        // is no server certificate at all. Probing for one would open a TLS handshake against a listener
        // that never speaks TLS, and report a certificate problem where there is no certificate.
        var settingValues = CreateOracleSettingValues(SqlConnectorConstants.OracleEncryptionNativeNetworkEncryption);

        Assert.That(_connector.ResolveSecureEndpoint(settingValues), Is.Null);
    }

    [Test]
    public void ResolveSecureEndpoint_OracleLeftAtItsDefaults_ReturnsNull()
    {
        // The default is Native Network Encryption, so the same reasoning applies without anyone
        // choosing it.
        var settingValues = CreateSettingValues();
        SetString(settingValues, SqlConnectorConstants.SettingDatabaseType, SqlConnectorConstants.DatabaseTypeOracle);
        SetString(settingValues, SqlConnectorConstants.SettingHost, "hr.example.com");

        Assert.That(_connector.ResolveSecureEndpoint(settingValues), Is.Null);
    }

    [Test]
    public void ResolveSecureEndpoint_OracleNoEncryption_ReturnsNull()
    {
        var settingValues = CreateOracleSettingValues(SqlConnectorConstants.OracleEncryptionNone);

        Assert.That(_connector.ResolveSecureEndpoint(settingValues), Is.Null);
    }

    [Test]
    public void ResolveSecureEndpoint_OracleTcpsWithNoPort_ReturnsTheOracleTcpsPort()
    {
        var settingValues = CreateOracleSettingValues(SqlConnectorConstants.OracleEncryptionTcps);
        SetInt(settingValues, SqlConnectorConstants.SettingPort, null);

        var endpoint = _connector.ResolveSecureEndpoint(settingValues);

        Assert.That(endpoint, Is.Not.Null, "TCPS is genuinely TLS, so there is a server certificate to look at.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(endpoint!.Port, Is.EqualTo(2484));
            Assert.That(endpoint.SecureTransportName, Is.EqualTo("TCPS"), "TCPS is what an Oracle administrator calls the encrypted transport.");
            Assert.That(endpoint.HandshakeFraming, Is.EqualTo(SecureHandshakeFraming.DirectTls), "A TCPS listener speaks TLS from the first byte.");
        }
    }

    [Test]
    public void ResolveSecureEndpoint_OracleTcps_SaysOnlyARootCanBeTrusted()
    {
        // The Oracle driver accepts a wallet's chain only when it ends at a root trusted there, so trusting an
        // intermediate or the server's own certificate would change nothing; the endpoint says so, and every place
        // that offers trust honours it.
        var settingValues = CreateOracleSettingValues(SqlConnectorConstants.OracleEncryptionTcps);

        var endpoint = _connector.ResolveSecureEndpoint(settingValues);

        Assert.That(endpoint!.TrustAnchorMustBeRoot, Is.True);
    }

    [Test]
    public void ResolveSecureEndpoint_SqlServerEncrypted_AcceptsAnyCertificateInTheChain()
    {
        var settingValues = CreateSqlServerSettingValues(encrypt: true);

        var endpoint = _connector.ResolveSecureEndpoint(settingValues);

        Assert.That(endpoint!.TrustAnchorMustBeRoot, Is.False);
    }

    [Test]
    public void ResolveSecureEndpoint_NoHostSupplied_ReturnsNull()
    {
        var settingValues = CreateSqlServerSettingValues(encrypt: true);
        SetString(settingValues, SqlConnectorConstants.SettingHost, null);

        Assert.That(_connector.ResolveSecureEndpoint(settingValues), Is.Null);
    }

    [Test]
    public void ResolveSecureEndpoint_NoDatabaseTypeChosen_ReturnsNull()
    {
        var settingValues = CreateSqlServerSettingValues(encrypt: true);
        SetString(settingValues, SqlConnectorConstants.SettingDatabaseType, null);

        Assert.That(_connector.ResolveSecureEndpoint(settingValues), Is.Null,
            "Without a database type there is no dialect, so no port to probe.");
    }

    #endregion

    #region ValidateSettingValues

    [Test]
    public void ValidateSettingValues_ReachableDatabase_ReportsNoProblems()
    {
        var provider = new FakeSqlProvider();
        var connector = CreateConnectorWith(provider);

        var results = connector.ValidateSettingValues(CreateSqlServerSettingValues(encrypt: false), _logger);

        Assert.That(results, Is.Empty);
    }

    [Test]
    public void ValidateSettingValues_ReachableDatabase_RunsTheDialectsOwnConnectivityQuery()
    {
        var provider = new FakeSqlProvider();
        var connector = CreateConnectorWith(provider);

        connector.ValidateSettingValues(CreateSqlServerSettingValues(encrypt: false), _logger);

        Assert.That(provider.ExecutedCommandTexts, Is.EqualTo(new[] { provider.ConnectivityTestCommandText }),
            "The connectivity test is the cheapest statement the dialect offers, not one the Connector invents.");
    }

    [Test]
    public void ValidateSettingValues_UnreachableHost_ReportsAFailureCarryingTheDriversAccount()
    {
        var failure = new FakeDbException("A network-related or instance-specific error occurred while establishing a connection.");
        var connector = CreateConnectorWith(new FakeSqlProvider { OpenFailure = failure });

        var results = connector.ValidateSettingValues(CreateSqlServerSettingValues(encrypt: false), _logger);

        Assert.That(results, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(results[0].IsValid, Is.False);
            Assert.That(results[0].ErrorMessage, Does.Contain("network-related"));
            Assert.That(results[0].Exception, Is.SameAs(failure), "The administrator needs the driver's own account, not a summary of it.");
        }
    }

    [Test]
    public void ValidateSettingValues_DriverHidesTheCauseBeneathAGenericError_ReportsTheCause()
    {
        var failure = new FakeDbException("ORA-50201: Failed to connect to server", new Exception("ORA-12660: parameters incompatible"));
        var connector = CreateConnectorWith(new FakeSqlProvider
        {
            OpenFailure = failure,
            ConnectionFailureDescription = _ => "ORA-12660: parameters incompatible (reported by the driver as ORA-50201)"
        });

        var results = connector.ValidateSettingValues(CreateSqlServerSettingValues(encrypt: false), _logger);

        Assert.That(results, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(results[0].ErrorMessage, Is.EqualTo("Unable to connect. Message: ORA-12660: parameters incompatible (reported by the driver as ORA-50201)"));
            Assert.That(results[0].Exception?.InnerException, Is.SameAs(failure), "The driver's own exception stays reachable for diagnosis.");
        }
    }

    [Test]
    public void OpenImportConnection_DriverHidesTheCauseBeneathAGenericError_ThrowsADatabaseFailureNamingTheCause()
    {
        var failure = new FakeDbException("ORA-50201: Failed to connect to server", new Exception("ORA-12660: parameters incompatible"));
        var connector = CreateConnectorWith(new FakeSqlProvider
        {
            OpenFailure = failure,
            ConnectionFailureDescription = _ => "ORA-12660: parameters incompatible (reported by the driver as ORA-50201)"
        });

        // A run's Activity records the exception's message, so the cause has to be in the message itself.
        // And it stays a DbException, which is what every caller of an open already handles.
        var thrown = Assert.Throws(Is.InstanceOf<DbException>(),
            () => connector.OpenImportConnection(CreateSqlServerSettingValues(encrypt: false), null, _logger));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(thrown!.Message, Is.EqualTo("ORA-12660: parameters incompatible (reported by the driver as ORA-50201)"));
            Assert.That(thrown!.InnerException, Is.SameAs(failure));
        }
    }

    [Test]
    public void OpenImportConnection_DriverMessageAlreadyNamesTheCause_ThrowsTheDriversOwnException()
    {
        var failure = new FakeDbException("Login failed for user 'jim_sync'.");
        var connector = CreateConnectorWith(new FakeSqlProvider { OpenFailure = failure });

        var thrown = Assert.Throws(Is.InstanceOf<DbException>(),
            () => connector.OpenImportConnection(CreateSqlServerSettingValues(encrypt: false), null, _logger));

        Assert.That(thrown, Is.SameAs(failure), "Nothing is wrapped when there is nothing to add.");
    }

    [Test]
    public void ValidateSettingValues_RefusedCredentials_ReportsAFailureWithoutRepeatingThePassword()
    {
        var connector = CreateConnectorWith(new FakeSqlProvider { OpenFailure = new FakeDbException("Login failed for user 'jim_sync'.") });
        var settingValues = CreateSqlServerSettingValues(encrypt: false);
        SetEncrypted(settingValues, SqlConnectorConstants.SettingPassword, "sup3rs3cret");

        var results = connector.ValidateSettingValues(settingValues, _logger);

        Assert.That(results, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(results[0].IsValid, Is.False);
            Assert.That(results[0].ErrorMessage, Does.Contain("Login failed"));
            Assert.That(results[0].ErrorMessage, Does.Not.Contain("sup3rs3cret"), "Credentials never travel into a message an administrator or a log can see.");
        }
    }

    [Test]
    public void ValidateSettingValues_NoHostSupplied_ReportsAFailureRatherThanThrowing()
    {
        var connector = CreateConnectorWith(new FakeSqlProvider());
        var settingValues = CreateSqlServerSettingValues(encrypt: false);
        SetString(settingValues, SqlConnectorConstants.SettingHost, null);

        var results = connector.ValidateSettingValues(settingValues, _logger);

        Assert.That(results, Has.Count.EqualTo(1));
        Assert.That(results[0].IsValid, Is.False);
    }

    [Test]
    public void ValidateSettingValues_UnknownTimeZone_ReportsAFailureNamingTheSetting()
    {
        var connector = CreateConnectorWith(new FakeSqlProvider());
        var settingValues = CreateSqlServerSettingValues(encrypt: false);
        SetString(settingValues, SqlConnectorConstants.SettingDatabaseTimeZone, "Middle/Earth");

        var results = connector.ValidateSettingValues(settingValues, _logger);

        Assert.That(results, Is.Not.Empty);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(results[0].IsValid, Is.False);
            Assert.That(results[0].ErrorMessage, Does.Contain(SqlConnectorConstants.SettingDatabaseTimeZone));
            Assert.That(results[0].SettingValue?.Setting.Name, Is.EqualTo(SqlConnectorConstants.SettingDatabaseTimeZone));
        }
    }

    [Test]
    public void ValidateSettingValues_UtcTimeZone_IsAccepted()
    {
        var connector = CreateConnectorWith(new FakeSqlProvider());
        var settingValues = CreateSqlServerSettingValues(encrypt: false);
        SetString(settingValues, SqlConnectorConstants.SettingDatabaseTimeZone, "UTC");

        Assert.That(connector.ValidateSettingValues(settingValues, _logger), Is.Empty);
    }

    [Test]
    public void ValidateSettingValues_EncryptionDisabled_NeverAsksTheDriverToTrustAServerCertificate()
    {
        var provider = new FakeSqlProvider();
        var connector = CreateConnectorWith(provider);

        connector.ValidateSettingValues(CreateSqlServerSettingValues(encrypt: false), _logger);

        Assert.That(provider.BuiltConnectionSettings, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.BuiltConnectionSettings[0].Encryption, Is.EqualTo(SqlConnectionEncryption.None));
            Assert.That(provider.BuiltConnectionSettings[0].PinnedTrustPath, Is.Null);
        }
    }

    [Test]
    public void ValidateSettingValues_SqlServerLeftAtItsDefaults_ConnectsEncrypted()
    {
        var provider = new FakeSqlProvider();
        var connector = CreateConnectorWith(provider);
        var settingValues = CreateSettingValues();
        SetString(settingValues, SqlConnectorConstants.SettingDatabaseType, SqlConnectorConstants.DatabaseTypeSqlServer);
        SetString(settingValues, SqlConnectorConstants.SettingHost, "db.example.com");
        SetString(settingValues, SqlConnectorConstants.SettingDatabaseName, "HR");
        SetString(settingValues, SqlConnectorConstants.SettingUsername, "jim_sync");
        SetEncrypted(settingValues, SqlConnectorConstants.SettingPassword, "sup3rs3cret");

        connector.ValidateSettingValues(settingValues, _logger);

        Assert.That(provider.BuiltConnectionSettings.Single().Encryption, Is.EqualTo(SqlConnectionEncryption.Tls),
            "An administrator who says nothing about encryption gets an encrypted connection.");
    }

    [Test]
    public void ValidateSettingValues_AnyConnection_LetsTheDialectConfigureItBeforeItIsOpened()
    {
        // Not every driver takes its settings in a connection string: Oracle Database's Native Network
        // Encryption is configured on the connection object. Without this the Connector would build a
        // correct connection string and then open an unencrypted connection.
        var provider = new FakeSqlProvider();
        var connector = CreateConnectorWith(provider);

        connector.ValidateSettingValues(CreateSqlServerSettingValues(encrypt: true), _logger);

        Assert.That(provider.ConfiguredConnectionSettings, Has.Count.EqualTo(1));
        Assert.That(provider.ConfiguredConnectionSettings[0], Is.SameAs(provider.BuiltConnectionSettings[0]));
    }

    [Test]
    public void ValidateSettingValues_AnyConnection_LetsTheDialectConfigureTheSessionOnceItIsOpen()
    {
        // Oracle Database's session time zone is the case this exists for: it decides what a TIMESTAMP
        // WITH LOCAL TIME ZONE column reads back as, and ODP.NET offers no way to set it before the
        // connection is open, so a pre-open hook alone cannot reach it.
        var provider = new FakeSqlProvider();
        var connector = CreateConnectorWith(provider);

        connector.ValidateSettingValues(CreateSqlServerSettingValues(encrypt: true), _logger);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.ConfiguredOpenConnectionSettings, Has.Count.EqualTo(1));
            Assert.That(provider.ConfiguredOpenConnectionSettings[0], Is.SameAs(provider.BuiltConnectionSettings[0]));
            Assert.That(provider.ConnectionStatesWhenConfiguredOpen, Is.EqualTo(new[] { ConnectionState.Open }),
                "A session setting can only be applied to a session, so the connection has to be open by the time the dialect is asked.");
        }
    }

    [Test]
    public void ValidateSettingValues_ADatabaseTimeZone_ReachesTheProviderAsTheConfiguredZoneRatherThanTheHosts()
    {
        // The Database Time Zone is not only an interpretation rule applied after the fact: Oracle
        // Database converts a local-time-zone column into the session's time zone before the driver
        // ever sees it, so the provider needs the configured zone at connection time to pin the session
        // to it. Left to itself the session takes the Worker host's zone, which makes what JIM reads
        // depend on which machine the run happened on.
        var provider = new FakeSqlProvider();
        var connector = CreateConnectorWith(provider);
        var settingValues = CreateSqlServerSettingValues(encrypt: true);
        SetString(settingValues, SqlConnectorConstants.SettingDatabaseTimeZone, "Australia/Sydney");

        connector.ValidateSettingValues(settingValues, _logger);

        Assert.That(provider.BuiltConnectionSettings.Single().DatabaseTimeZone,
            Is.EqualTo(TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney")));
    }

    [Test]
    public void ValidateSettingValues_NoDatabaseTimeZone_ReachesTheProviderAsUtc()
    {
        var provider = new FakeSqlProvider();
        var connector = CreateConnectorWith(provider);
        var settingValues = CreateSqlServerSettingValues(encrypt: true);
        SetString(settingValues, SqlConnectorConstants.SettingDatabaseTimeZone, null);

        connector.ValidateSettingValues(settingValues, _logger);

        Assert.That(provider.BuiltConnectionSettings.Single().DatabaseTimeZone, Is.EqualTo(TimeZoneInfo.Utc),
            "UTC is the documented default, and the one zone that needs no interpretation.");
    }

    // The expected value crosses as an int because the encryption mode is internal to JIM.Connectors:
    // this fixture can see it through InternalsVisibleTo, but a public test method cannot name it in its
    // own signature. Making the enum public purely to satisfy a test would leak an implementation detail.
    [TestCase(SqlConnectorConstants.OracleEncryptionNativeNetworkEncryption, (int)SqlConnectionEncryption.OracleNativeNetworkEncryption)]
    [TestCase(SqlConnectorConstants.OracleEncryptionTcps, (int)SqlConnectionEncryption.Tls)]
    [TestCase(SqlConnectorConstants.OracleEncryptionNone, (int)SqlConnectionEncryption.None)]
    [TestCase(null, (int)SqlConnectionEncryption.OracleNativeNetworkEncryption)]
    public void ValidateSettingValues_OracleEncryptionMode_ReachesTheProviderAsItself(string? mode, int expected)
    {
        var provider = new FakeSqlProvider();
        var connector = CreateConnectorWith(provider);

        connector.ValidateSettingValues(CreateOracleSettingValues(mode), _logger);

        Assert.That(provider.BuiltConnectionSettings.Single().Encryption, Is.EqualTo((SqlConnectionEncryption)expected));
    }

    [Test]
    public void ValidateSettingValues_Credentials_ReachTheProviderDecryptedAndNeverInAConnectionString()
    {
        var provider = new FakeSqlProvider();
        var connector = CreateConnectorWith(provider);
        var settingValues = CreateSqlServerSettingValues(encrypt: false);

        connector.ValidateSettingValues(settingValues, _logger);

        var built = provider.BuiltConnectionSettings.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(built.Username, Is.EqualTo("jim_sync"));
            Assert.That(built.Password, Is.EqualTo("sup3rs3cret"));
            Assert.That(built.ToString(), Does.Not.Contain("sup3rs3cret"),
                "The settings a provider is handed are the sort of thing that ends up in a log line, so the password stays redacted.");
        }
    }

    [Test]
    public void ValidateSettingValues_AMalformedObjectTypesDocument_IsRefusedAtSaveTime()
    {
        // A document that cannot be parsed must never be saved: a Connected System configured from half
        // of one would import half its objects and call it a success.
        var connector = CreateConnectorWith(new FakeSqlProvider());
        var settingValues = CreateSqlServerSettingValues(encrypt: false);
        SetString(settingValues, SqlConnectorConstants.SettingObjectTypes, """{ "objectTypes": [ { "name": "Person" } ] }""");

        var results = connector.ValidateSettingValues(settingValues, _logger);

        Assert.That(results, Is.Not.Empty);
        var result = results.Single(r => r.SettingValue?.Setting.Name == SqlConnectorConstants.SettingObjectTypes);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsValid, Is.False);
            Assert.That(result.ErrorMessage, Does.Contain("Person"), "The message names the object type at fault, not just the document.");
        }
    }

    [Test]
    public void ValidateSettingValues_AWellFormedObjectTypesDocument_IsAccepted()
    {
        var connector = CreateConnectorWith(new FakeSqlProvider());

        // The default setting values already carry the Description's example document.
        Assert.That(connector.ValidateSettingValues(CreateSqlServerSettingValues(encrypt: false), _logger), Is.Empty);
    }

    [Test]
    public void ValidateSettingValues_NoObjectTypesDocument_IsLeftToTheGenericRequiredCheck()
    {
        // "Required" is validated centrally before this method runs, so repeating it here would show an
        // administrator the same problem twice.
        var connector = CreateConnectorWith(new FakeSqlProvider());
        var settingValues = CreateSqlServerSettingValues(encrypt: false);
        SetString(settingValues, SqlConnectorConstants.SettingObjectTypes, null);

        Assert.That(connector.ValidateSettingValues(settingValues, _logger), Is.Empty);
    }

    #endregion

    #region Helpers

    private SqlConnector CreateConnectorWith(ISqlProvider provider)
    {
        // The dialect seam is what makes a connectivity test assertable without a database server.
        _connector.Dispose();
        _connector = new SqlConnector { ProviderFactory = _ => provider };
        return _connector;
    }

    private ConnectorSetting GetSetting(string name)
    {
        var setting = _connector.GetSettings().SingleOrDefault(s => s.Name == name);
        Assert.That(setting, Is.Not.Null, $"The Connector does not declare a setting named '{name}'.");
        return setting!;
    }

    private List<ConnectedSystemSettingValue> CreateSettingValues() => SqlConnectorSettingValues.Create(_connector);

    private List<ConnectedSystemSettingValue> CreateSqlServerSettingValues(bool encrypt) =>
        SqlConnectorSettingValues.CreateSqlServer(_connector, encrypt);

    private List<ConnectedSystemSettingValue> CreateOracleSettingValues(string? encryptionMode) =>
        SqlConnectorSettingValues.CreateOracle(_connector, encryptionMode);

    private static void SetString(List<ConnectedSystemSettingValue> settingValues, string name, string? value) =>
        SqlConnectorSettingValues.SetString(settingValues, name, value);

    private static void SetEncrypted(List<ConnectedSystemSettingValue> settingValues, string name, string? value) =>
        SqlConnectorSettingValues.SetEncrypted(settingValues, name, value);

    private static void SetInt(List<ConnectedSystemSettingValue> settingValues, string name, int? value) =>
        SqlConnectorSettingValues.SetInt(settingValues, name, value);

    private static void SetCheckbox(List<ConnectedSystemSettingValue> settingValues, string name, bool value) =>
        SqlConnectorSettingValues.SetCheckbox(settingValues, name, value);

    private static ConnectedSystemSettingValue Find(List<ConnectedSystemSettingValue> settingValues, string name) =>
        SqlConnectorSettingValues.Find(settingValues, name);

    private static bool IsRelevant(List<ConnectedSystemSettingValue> settingValues, string name) =>
        ConnectorSettingValidator.IsConditionMet(settingValues, Find(settingValues, name).Setting);

    private static bool IsRequired(List<ConnectedSystemSettingValue> settingValues, string name) =>
        ConnectorSettingValidator.IsSettingRequired(settingValues, Find(settingValues, name).Setting);

    #endregion
}
