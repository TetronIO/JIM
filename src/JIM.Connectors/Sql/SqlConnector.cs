// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Connectors.Resources;
using JIM.Models.Localisation;
using JIM.Connectors.Sql.Providers;
using JIM.Models.Connectors;
using JIM.Models.Core;
using JIM.Models.Exceptions;
using JIM.Models.Interfaces;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using JIM.Utilities;
using Serilog;
using System.Data.Common;
using System.Globalization;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
namespace JIM.Connectors.Sql;

/// <summary>
/// Synchronises with relational databases holding identity data: HR systems, payroll, student records
/// and line-of-business applications. Microsoft SQL Server and Oracle Database are supported, through
/// fully managed ADO.NET drivers, so nothing native is installed and JIM stays air-gap deployable.
/// Implementation plan: engineering/plans/SQL_DATABASE_CONNECTOR.md (issue #170).
/// </summary>
/// <remarks>
/// Everything a database server does differently from another one lives behind
/// <see cref="ISqlProvider"/>, so this class never branches on which server it is talking to.
/// </remarks>
public class SqlConnector : IConnector, IConnectorCapabilities, IConnectorImportWatermark, IConnectorSettings, IConnectorObjectTypeSelectionValidation, IConnectorSchema, IConnectorCatalogue, IConnectorImportUsingCalls, IConnectorExportUsingCalls, IConnectorCertificateAware, IConnectorCredentialAware, IConnectorSecureEndpoint, IConnectorPhases, IConnectorUniquenessProbe, IDisposable
{
    private ICertificateProvider? _certificateProvider;
    private ICredentialProtection? _credentialProtection;
    private bool _disposed;

    /// <summary>
    /// What an open import session needs. Established once by <see cref="OpenImportConnection"/> and held
    /// for the whole run, because JIM calls <see cref="ImportAsync"/> once per page against the same
    /// Connector instance; released by <see cref="CloseImportConnection"/>.
    /// </summary>
    private DbConnection? _importConnection;
    private ISqlProvider? _importProvider;
    private SqlSchemaConfiguration? _importConfiguration;
    private TimeZoneInfo _importDatabaseTimeZone = TimeZoneInfo.Utc;
    private SqlDeltaImportMode _importDeltaMode = SqlDeltaImportMode.NotSet;

    /// <summary>
    /// What an open export session needs. Established once by <see cref="OpenExportConnection"/> and held
    /// for the whole run, because JIM calls <see cref="ExportAsync"/> once per batch against the same
    /// Connector instance; released by <see cref="CloseExportConnection"/>.
    /// </summary>
    /// <remarks>
    /// Kept separate from the import session's fields rather than shared with them. The two are opened by
    /// different Run Profiles and closed independently, and a single set of fields would have one run's
    /// close release the other run's connection.
    /// </remarks>
    private DbConnection? _exportConnection;
    private ISqlProvider? _exportProvider;
    private SqlSchemaConfiguration? _exportConfiguration;
    private TimeZoneInfo _exportDatabaseTimeZone = TimeZoneInfo.Utc;
    private SqlTypeMappingOptions _exportTypeMappingOptions = SqlTypeMappingOptions.Default;

    /// <summary>
    /// What an open probe session needs (#1941): its own connection, held for a synchronisation run that probes this
    /// database for generated values and released by <see cref="CloseUniquenessProbeConnection"/>. Kept apart from the
    /// import and export sessions for the reason those are kept apart from each other.
    /// </summary>
    private DbConnection? _probeConnection;
    private SqlConnectorUniquenessProbe? _uniquenessProbe;

    /// <summary>
    /// The server certificate this Connector has decided to accept in addition to the operating system's
    /// own trust anchors, materialised for the driver. Held for the Connector's lifetime rather than any
    /// one connection's: a Connector opens several over its life (a settings test, a schema discovery, a
    /// run), and each of them needs the file again.
    /// </summary>
    private SqlTrustedServerCertificates? _trustedServerCertificates;

    /// <summary>
    /// The JIM certificate store's certificates handed to connections that validate through JIM.
    /// </summary>
    private readonly List<X509Certificate2> _storeCertificates = [];

    /// <summary>
    /// How a provider is obtained for a database type. Tests substitute the dialect seam here so that
    /// connection handling can be exercised without a database server; production always resolves the
    /// real provider.
    /// </summary>
    internal Func<SqlDatabaseType, ISqlProvider> ProviderFactory { get; init; } = SqlProviderFactory.Create;

    /// <summary>
    /// How long an object already being written may run on once the export run is cancelled, before it is abandoned
    /// (#2083). Settable so a test can make it run out at once.
    /// </summary>
    internal TimeSpan ExportInFlightGracePeriod { get; init; } = SqlConnectorExport.DefaultInFlightGracePeriod;

    #region IConnector members
    public string Identifier => ConnectorConstants.SqlConnectorIdentifier;

    public string Name => ConnectorConstants.SqlConnectorName;

    public string? Description => "Enables bi-directional synchronisation with relational databases, including Microsoft SQL Server, Oracle Database and PostgreSQL.";

    public string? Url => "https://github.com/TetronIO/JIM";
    #endregion

    #region IConnectorImportWatermark members
    /// <summary>
    /// The watermark is one position per configured Object Type and, in Watermark Column mode, one per related table
    /// as well, since each source keeps its own (see <see cref="SqlConnectorWatermark"/>). A number reads as a number;
    /// anything else, a date included, reads as the Connector holds it, because it is compared only against its own
    /// column's values and is never a point in time.
    /// </summary>
    public ImportWatermarkDescription? DescribeImportWatermark(string? persistedConnectorData, ILogger logger)
    {
        var watermark = SqlConnectorWatermark.TryRead(persistedConnectorData);
        if (watermark == null)
            return null;

        var points = watermark.ObjectTypes
            .Select(objectType => Point(objectType.Key, objectType.Value))
            .Concat(watermark.RelatedTables.SelectMany(objectType => objectType.Value
                .Select(relatedTable => Point($"{objectType.Key}: {relatedTable.Key}", relatedTable.Value))))
            .ToList();
        if (points.Count == 0)
            return null;

        var kind = watermark.Mode == SqlDeltaImportMode.ChangeLogTable ? "change log sequence" : "watermark column";
        return new ImportWatermarkDescription { Kind = kind, Points = points };

        static ImportWatermarkPoint Point(string scope, SqlDeltaValue value) =>
            value.Type is AttributeDataType.Number or AttributeDataType.LongNumber && long.TryParse(value.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
                ? new ImportWatermarkPoint { Scope = scope, Number = number }
                : new ImportWatermarkPoint { Scope = scope, Text = value.Value };
    }

    /// <summary>
    /// The watermark is all this Connector persists (see <see cref="CloseImportConnection"/>), so nothing remains once it
    /// is removed.
    /// </summary>
    public string? RemoveImportWatermark(string persistedConnectorData, ILogger logger) => null;
    #endregion

    #region IConnectorCapabilities members
    public bool SupportsFullImport => true;
    public bool SupportsDeltaImport => true;
    public bool SupportsExport => true;

    // A database has no equivalent of a directory's naming contexts or containers: a Connected System
    // addresses one database, and object types name their own tables within it.
    public bool SupportsPartitions => false;
    public bool SupportsPartitionContainers => false;

    // References carry the referenced row's anchor, which is the external ID, so there is no second
    // identifier of the kind an LDAP directory needs a DN for.
    public bool SupportsSecondaryExternalId => false;

    // Only the administrator knows which column identifies a row for JIM's purposes: a primary key is a
    // strong suggestion, but views have none and a natural key is often the better anchor.
    public bool SupportsUserSelectedExternalId => true;

    // The catalogue states every column's type, and on Microsoft SQL Server that statement is
    // definitive. On Oracle it is not: Oracle has one numeric type, so NUMBER(10) is the ordinary
    // sequence-backed primary key, NUMBER(19) an ordinary large counter and NUMBER(9,4) a genuinely
    // fractional figure, all under the same name. JIM infers the narrowest safe type from the declared
    // precision and scale, but an estate can always mean something the declaration does not say, and
    // being wrong here puts the built-in numeric Metaverse Attributes out of reach for the whole
    // Connected System. The administrator gets the final word, per attribute, on the Schema tab (#1354).
    public bool SupportsUserSelectedAttributeTypes => true;

    // Plurality is the catalogue's: a multi-valued attribute is one gathered from a related table, so an override
    // would make JIM misread the data (#2186).
    public bool SupportsUserSelectedAttributePlurality => false;

    // A committed transaction is a verified write, so an export needs no confirming import.
    public bool SupportsAutoConfirmExport => true;

    // False for the first release: parallel batches against one database can deadlock on hot pages.
    // The provider seam keeps enabling it later a capability flip rather than a reshape.
    public bool SupportsParallelExport => false;

    public bool SupportsPaging => true;

    // Connections are made over the network; nothing is read from or written to a file path.
    public bool SupportsFilePaths => false;

    // Passwords in a database are an application's own concern, stored however that application chose,
    // so there is no password channel to offer and no policy to discover.
    public bool SupportsPasswordSet => false;
    public bool SupportsPasswordPolicyDiscovery => false;

    // A synchronisation that generates a value exported unchanged to this database asks it, with a parameterised
    // lookup against the Object Type's table, whether the value is already in use (#1941).
    public bool SupportsUniquenessProbe => true;
    public bool SupportsUniquenessRejectionClassification => true;

    // Column names are whatever the schema's designer chose, so no standard vocabulary applies and the
    // Attribute Flow editor matches names against every standard instead.
    #endregion

    #region IConnectorSettings members
    public List<ConnectorSetting> GetSettings()
    {
        // Settings render in declaration order, so this list is also the form an administrator fills in.
        // Conditional settings are declared after the setting that reveals them.
        return new List<ConnectorSetting>
        {
            new() { Name = "Database Server", Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.Heading },
            new() { Name = "Database Server Info", Description = "Enter the details of the database server to connect to. JIM builds the connection string itself from these values.", Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.Label },
            new()
            {
                Name = SqlConnectorConstants.SettingDatabaseType,
                Required = true,
                Description = "Which database server this Connected System runs on. It decides which details are asked for below, and which dialect JIM speaks.",
                Category = ConnectedSystemSettingCategory.Connectivity,
                Type = ConnectedSystemSettingType.DropDown,
                DropDownValues = [SqlConnectorConstants.DatabaseTypeSqlServer, SqlConnectorConstants.DatabaseTypeOracle, SqlConnectorConstants.DatabaseTypePostgreSql]
            },
            new() { Name = SqlConnectorConstants.SettingHost, Required = true, Description = "The database server's hostname or IP address. For a named Microsoft SQL Server instance, use the SERVER\\INSTANCE form.", Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.String },

            // Deliberately optional, and deliberately without a default: the two servers listen on
            // different ports, and Oracle uses a different one again for TCPS, so a single default
            // integer would be wrong for most administrators. Left blank, the dialect's own default applies.
            new() { Name = SqlConnectorConstants.SettingPort, Required = false, Description = "The port the database server listens on. Leave blank to use the default for the database type: 1433 for Microsoft SQL Server, 1521 for Oracle Database, 2484 for Oracle Database with TCPS encryption, or 5432 for PostgreSQL.", Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.Integer },
            new() { Name = SqlConnectorConstants.SettingDatabaseName, RequiredWhenSetting = SqlConnectorConstants.SettingDatabaseType, RequiredWhenValue = SqlConnectorConstants.DatabaseTypeSqlServer, RequiredWhenValues = [SqlConnectorConstants.DatabaseTypeSqlServer, SqlConnectorConstants.DatabaseTypePostgreSql], Description = "The database to connect to on this server.", Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.String },

            // Oracle addresses a database by service name or by SID, never both. The choice is asked
            // first and each field then depends on it, so exactly one of them is ever required. A
            // RequiredGroup would express the either/or, but group validation is not gated by a
            // setting's condition, so an Oracle-only group would block saving a Microsoft SQL Server
            // Connected System.
            new()
            {
                Name = SqlConnectorConstants.SettingOracleDatabaseIdentifiedBy,
                RequiredWhenSetting = SqlConnectorConstants.SettingDatabaseType,
                RequiredWhenValue = SqlConnectorConstants.DatabaseTypeOracle,
                Description = "How this Oracle Database is addressed. Service Name is the modern form and the one to use unless the estate still addresses the database by its System Identifier (SID).",
                Category = ConnectedSystemSettingCategory.Connectivity,
                Type = ConnectedSystemSettingType.DropDown,
                DropDownValues = new List<string> { SqlConnectorConstants.OracleIdentifiedByServiceName, SqlConnectorConstants.OracleIdentifiedBySid }
            },
            new() { Name = SqlConnectorConstants.SettingOracleServiceName, RequiredWhenSetting = SqlConnectorConstants.SettingOracleDatabaseIdentifiedBy, RequiredWhenValue = SqlConnectorConstants.OracleIdentifiedByServiceName, Description = "The Oracle service name, i.e. HRPROD.example.com.", Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.String },
            new() { Name = SqlConnectorConstants.SettingOracleSid, RequiredWhenSetting = SqlConnectorConstants.SettingOracleDatabaseIdentifiedBy, RequiredWhenValue = SqlConnectorConstants.OracleIdentifiedBySid, Description = "The Oracle System Identifier (SID), i.e. HRPROD.", Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.String },

            new() { Name = "Credentials", Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.Heading },
            new() { Name = SqlConnectorConstants.SettingUsername, Required = true, Description = "The database account JIM connects as. Give it the least privilege the Run Profiles need: read-only on an import-only Connected System.", Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.String },
            new() { Name = SqlConnectorConstants.SettingPassword, Required = true, Description = "The password for that database account. Stored encrypted, and never written to a log or a configuration snapshot.", Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.StringEncrypted },

            new() { Name = "Transport Security", Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.Heading },
            new()
            {
                Name = SqlConnectorConstants.SettingSqlServerEncryptConnection,
                DefaultCheckboxValue = true,
                Description = "Encrypt the connection to the database server. On by default. The server's certificate is always validated: against the operating system's certificate bundle, and against any certificates added in Admin > Certificates. When a connection test fails on trust, JIM shows you the certificate the server presented so you can add it there.",
                Category = ConnectedSystemSettingCategory.Connectivity,
                Type = ConnectedSystemSettingType.CheckBox,
                RequiredWhenSetting = SqlConnectorConstants.SettingDatabaseType,
                RequiredWhenValue = SqlConnectorConstants.DatabaseTypeSqlServer,
                RequiredWhenValues = [SqlConnectorConstants.DatabaseTypeSqlServer, SqlConnectorConstants.DatabaseTypePostgreSql]
            },
            new()
            {
                Name = SqlConnectorConstants.SettingOracleEncryption,
                DefaultStringValue = SqlConnectorConstants.DefaultOracleEncryption,
                Description = "How the connection to Oracle Database is protected. Native Network Encryption encrypts the session on the ordinary listener with no certificate at either end, and is how Oracle estates usually encrypt client traffic. TCPS is TLS, needing a separately configured listener (usually port 2484) and a server certificate. One from your own certificate authority works once the root of its chain is trusted in Admin > Certificates: the Oracle driver accepts only the root, not an intermediate or the server's own certificate.",
                Category = ConnectedSystemSettingCategory.Connectivity,
                Type = ConnectedSystemSettingType.DropDown,
                DropDownValues =
                [
                    SqlConnectorConstants.OracleEncryptionNativeNetworkEncryption,
                    SqlConnectorConstants.OracleEncryptionTcps,
                    SqlConnectorConstants.OracleEncryptionNone
                ],
                RequiredWhenSetting = SqlConnectorConstants.SettingDatabaseType,
                RequiredWhenValue = SqlConnectorConstants.DatabaseTypeOracle
            },
            new() { Name = SqlConnectorConstants.SettingConnectionTimeout, Required = true, Description = "How long to wait, in seconds, before giving up on trying to connect.", DefaultIntValue = SqlConnectorConstants.DefaultConnectionTimeoutSeconds, Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.Integer },

            new() { Name = "Date and Time", Category = ConnectedSystemSettingCategory.General, Type = ConnectedSystemSettingType.Heading },
            new()
            {
                Name = SqlConnectorConstants.SettingDatabaseTimeZone,
                Required = true,
                DefaultStringValue = SqlConnectorConstants.DefaultDatabaseTimeZone,
                Description = "The time zone that date and time columns carrying no offset are recorded in. JIM stores every date and time in UTC, so this is what it interprets those columns with on import, and inverts on export. Columns that do carry an offset are unaffected. Enter UTC, or an IANA time zone name such as Europe/London.",
                Category = ConnectedSystemSettingCategory.General,
                Type = ConnectedSystemSettingType.String
            },

            new() { Name = "Type Mapping", Category = ConnectedSystemSettingCategory.General, Type = ConnectedSystemSettingType.Heading },

            // Both opt-ins are checkboxes, which always count as having a value, so making them
            // conditional hides them for Microsoft SQL Server without ever making them required.
            new()
            {
                Name = SqlConnectorConstants.SettingTreatNumber1AsBoolean,
                RequiredWhenSetting = SqlConnectorConstants.SettingDatabaseType,
                RequiredWhenValue = SqlConnectorConstants.DatabaseTypeOracle,
                DefaultCheckboxValue = false,
                Description = "Oracle Database has no boolean column type, so flags are usually held as NUMBER(1). Turn this on if that is what NUMBER(1) columns mean in this database; leave it off and they import as numbers. It applies to every NUMBER(1) column in the schema, so only turn it on where that is true of all of them.",
                Category = ConnectedSystemSettingCategory.General,
                Type = ConnectedSystemSettingType.CheckBox
            },
            new()
            {
                Name = SqlConnectorConstants.SettingTreatRaw16AsGuid,
                RequiredWhenSetting = SqlConnectorConstants.SettingDatabaseType,
                RequiredWhenValue = SqlConnectorConstants.DatabaseTypeOracle,
                DefaultCheckboxValue = false,
                Description = "Oracle Database holds GUIDs in RAW(16) columns, but so it does digests and other binary values, and the catalogue cannot tell them apart. Turn this on if RAW(16) columns in this database hold GUIDs; leave it off and they import as binary values.",
                Category = ConnectedSystemSettingCategory.General,
                Type = ConnectedSystemSettingType.CheckBox
            },

            new() { Name = "Object Type Configuration", Category = ConnectedSystemSettingCategory.Schema, Type = ConnectedSystemSettingType.Heading },
            new()
            {
                Name = SqlConnectorConstants.SettingObjectTypes,
                Required = true,
                Description = ObjectTypesSettingDescription,
                Example = SqlConnectorConstants.ObjectTypesExample,
                Category = ConnectedSystemSettingCategory.Schema,
                Type = ConnectedSystemSettingType.Text
            },

            new() { Name = "Delta Import", Category = ConnectedSystemSettingCategory.Schema, Type = ConnectedSystemSettingType.Heading },
            new()
            {
                // Deliberately not required: a Connected System that only runs Full Imports is not
                // obliged to answer this, and defaulting it would have JIM read changes from a table
                // nobody has said exists.
                Name = SqlConnectorConstants.SettingDeltaImportMode,
                Description = DeltaImportModeSettingDescription,
                Category = ConnectedSystemSettingCategory.Schema,
                Type = ConnectedSystemSettingType.DropDown,
                DropDownValues = new List<string> { SqlConnectorConstants.DeltaImportModeChangeLogTable, SqlConnectorConstants.DeltaImportModeWatermarkColumn }
            }
        };
    }

    /// <summary>
    /// The Object Types setting's description: what the document says. Long, deliberately. It is the only
    /// place an administrator writing the document by hand can learn its shape from inside JIM, and an empty
    /// box with no example is the worst first experience this Connector could offer.
    /// </summary>
    /// <remarks>
    /// The example to start from is the setting's Example, from <see cref="SqlConnectorConstants.ObjectTypesExample"/>,
    /// which the portal shows as a code block beneath the field. It is parsed by the Connector's own unit
    /// tests, so it cannot drift out of step with what the parser accepts.
    /// </remarks>
    private static string ObjectTypesSettingDescription =>
        "Which Connected System Object Types this database holds, and where each one's objects come from, as a JSON document. " +
        "Each object type needs a 'name' and 'anchorColumns' (the column or columns whose values identify a row), and exactly one source: " +
        "a 'table' (a table or a view, optionally qualified with a 'schema') or a 'select' statement where a view cannot be created. " +
        "'columns' declares what a column's type cannot say, which today means naming the object type a column's values point at ('referencesObjectType'); " +
        "JIM never guesses that from a foreign key, but it does suggest one where the database declares it. " +
        "'relatedTables' turns a table of one row per value into a multi-valued attribute: name the attribute, its 'valueColumn', and the 'joinColumns' " +
        "that join a row back to its parent (one per anchor column, in the same order), plus 'referencesObjectType' where those values are references, as group membership is. " +
        "Every other column is discovered and typed automatically. The example below is a complete document to start from.";

    /// <summary>
    /// The Delta Import Mode setting's description: what each mode reads, and what each one can and cannot
    /// observe. What a mode needs of each Object Type is set on that Object Type (on its card in the portal, or
    /// in the Object Types document), so the description names it without showing a document.
    /// </summary>
    /// <remarks>
    /// It carried a JSON example until the portal's Object Types editor (#2570): beneath a drop-down, a document
    /// read as something to paste into the drop-down, which is the confusion the editor exists to remove. The
    /// document fields are named once, at the end, for anyone writing it through REST or PowerShell.
    /// </remarks>
    private static string DeltaImportModeSettingDescription =>
        "How a Delta Import finds out what has changed. Leave it unset where this Connected System only runs Full Imports. " +
        $"'{SqlConnectorConstants.DeltaImportModeChangeLogTable}' reads a table or view your database keeps, with one row per change. " +
        "It is the recommended mode, and the only one that sees a deletion. " +
        $"'{SqlConnectorConstants.DeltaImportModeWatermarkColumn}' reads a last-modified or version column on each table. " +
        "It needs nothing added to the database, but sees only creates and updates, so deletions are found by a Full Import. " +
        "Each Object Type then names its change-log table or its watermark columns, on its card above " +
        "(in the Object Types document, 'changeLog' or 'watermarkColumn').";

    /// <summary>
    /// Validates SqlConnector setting values using custom business logic. Whether the configured Delta Import
    /// Mode can be served is not judged here: that depends on which Object Types are selected, and is answered
    /// by <see cref="ValidateObjectTypeSelection"/> wherever JIM has the schema in hand.
    /// </summary>
    public List<ConnectorSettingValueValidationResult> ValidateSettingValues(List<ConnectedSystemSettingValue> settingValues, ILogger logger)
    {
        logger.Verbose($"ValidateSettingValues() called for {Name}");
        var response = new List<ConnectorSettingValueValidationResult>();

        // generic required, required-group and required-when validation is handled centrally by ConnectorSettingValidator
        // (invoked by the application layer before this method); only SQL-specific rules live here.

        var timeZoneResult = ValidateDatabaseTimeZone(settingValues);
        if (timeZoneResult != null)
            response.Add(timeZoneResult);

        var objectTypesResult = ValidateObjectTypes(settingValues);
        if (objectTypesResult != null)
            response.Add(objectTypesResult);

        // validate that we can actually reach the database with the supplied setting values
        var connectivityResult = TestDatabaseConnectivity(settingValues, logger);
        if (connectivityResult != null)
            response.Add(connectivityResult);

        return response;
    }
    #endregion

    #region IConnectorObjectTypeSelectionValidation members
    /// <summary>
    /// Whether the Object Types selected for synchronisation carry what the configured Delta Import Mode
    /// needs (a 'changeLog' or a 'watermarkColumn', per <see cref="SqlSchemaConfiguration.ValidateDeltaImportMode"/>).
    /// Asked of the values and the schema alone, so it is safe on the schema tab's save path. A document
    /// that does not parse is left to <see cref="ValidateSettingValues"/>, which reports it with the parser's
    /// own account; reporting it here too would show the same error twice.
    /// </summary>
    public List<ConnectorSettingValueValidationResult> ValidateObjectTypeSelection(List<ConnectedSystemSettingValue> settingValues, IReadOnlyCollection<ConnectedSystemObjectType> objectTypes, ILogger logger)
    {
        logger.Verbose($"ValidateObjectTypeSelection() called for {Name}");

        var settingValue = settingValues.SingleOrDefault(sv => sv.Setting.Name == SqlConnectorConstants.SettingObjectTypes);
        if (settingValue == null || string.IsNullOrWhiteSpace(settingValue.StringValue))
            return [];

        var deltaImportMode = ResolveDeltaImportMode(settingValues);
        if (deltaImportMode == SqlDeltaImportMode.NotSet)
            return [];

        SqlSchemaConfiguration configuration;
        try
        {
            configuration = SqlSchemaConfiguration.Parse(settingValue.StringValue);
        }
        catch (SqlSchemaConfigurationException)
        {
            return [];
        }

        var selectedNames = objectTypes
            .Where(objectType => objectType.Selected)
            .Select(objectType => objectType.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        try
        {
            configuration.ValidateDeltaImportMode(deltaImportMode, selectedNames.Contains);
            return [];
        }
        catch (SqlSchemaConfigurationException ex)
        {
            return
            [
                new ConnectorSettingValueValidationResult
                {
                    IsValid = false,
                    ErrorMessage = ex.Message,
                    ErrorDetail = ex.Detail,
                    SettingValue = settingValue,
                    Exception = ex
                }
            ];
        }
    }
    #endregion

    #region IConnectorSchema members
    /// <summary>
    /// Discovers the schema of the object types this Connected System is configured for: their columns
    /// typed by the dialect's own mapping, their related tables as multi-valued attributes, and their
    /// anchors as recommended external IDs.
    /// </summary>
    /// <exception cref="SqlSchemaConfigurationException">The Object Types document is unusable, or names something the database does not have.</exception>
    /// <exception cref="InvalidSettingValuesException">A setting a connection cannot be made without is missing.</exception>
    public async Task<ConnectorSchema> GetSchemaAsync(List<ConnectedSystemSettingValue> settings, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(settings);
        logger.Verbose($"GetSchemaAsync() called for {Name}");

        var provider = TryResolveProvider(settings)
            ?? throw new InvalidSettingValuesException($"Choose a {SqlConnectorConstants.SettingDatabaseType} before discovering the schema.");

        // Parsed before anything is connected to: a document that cannot be used makes the connection
        // pointless, and the administrator's problem is the document either way.
        var configuration = SqlSchemaConfiguration.Parse(GetString(settings, SqlConnectorConstants.SettingObjectTypes));
        var connectionSettings = BuildConnectionSettings(settings);

        // Schema discovery runs on a Blazor Server circuit, and opening a connection is synchronous all
        // the way down (including the certificate-trust retry), so it goes to the thread pool rather
        // than blocking the circuit. Everything after it is genuinely asynchronous.
        using var connection = await Task.Run(() => OpenConnection(provider, connectionSettings, settings, logger));

        var schema = new SqlConnectorSchema(provider, connection, configuration, BuildTypeMappingOptions(settings), logger);
        return await schema.GetSchemaAsync();
    }
    #endregion

    #region IConnectorCatalogue members
    /// <summary>
    /// The catalogue helps write the Object Types document, so that is the setting the portal's catalogue-driven
    /// editor stands in for.
    /// </summary>
    public ConnectorCatalogueDeclaration Catalogue { get; } = new(SqlConnectorConstants.SettingObjectTypes);

    /// <summary>
    /// The tables and views the configured account can see. Tables first, then views, each in the order the
    /// database reports them.
    /// </summary>
    /// <exception cref="InvalidSettingValuesException">A setting a connection cannot be made without is missing or unusable.</exception>
    public async Task<List<ConnectorCatalogueObject>> GetCatalogueObjectsAsync(List<ConnectedSystemSettingValue> settings, ILogger logger, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        logger.Verbose($"GetCatalogueObjectsAsync() called for {Name}");

        var (provider, connection) = await OpenCatalogueConnectionAsync(settings, logger);
        using (connection)
        {
            var objects = await ReadCatalogueObjectsAsync(provider, connection, cancellationToken);
            logger.Debug("GetCatalogueObjectsAsync: the database account can see {ObjectCount} table(s) and view(s)", objects.Count);
            return [.. objects.Select(o => new ConnectorCatalogueObject { SchemaName = o.Object.SchemaName, Name = o.Object.ObjectName, Kind = o.Kind })];
        }
    }

    /// <summary>
    /// One table or view's columns and keys. A name is matched as schema discovery matches it, ignoring case, so
    /// what the catalogue finds is what discovery will find.
    /// </summary>
    /// <exception cref="InvalidSettingValuesException">A setting a connection cannot be made without is missing or unusable.</exception>
    /// <exception cref="ArgumentException">No schema was given and the name is in more than one.</exception>
    public async Task<ConnectorCatalogueObjectDetail?> GetCatalogueObjectAsync(List<ConnectedSystemSettingValue> settings, string? schemaName, string objectName, ILogger logger, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(objectName);
        logger.Verbose($"GetCatalogueObjectAsync() called for {Name}");

        var (provider, connection) = await OpenCatalogueConnectionAsync(settings, logger);
        using (connection)
        {
            var candidates = (await ReadCatalogueObjectsAsync(provider, connection, cancellationToken))
                .Where(candidate => string.Equals(candidate.Object.ObjectName, objectName, StringComparison.OrdinalIgnoreCase))
                .Where(candidate => string.IsNullOrWhiteSpace(schemaName) || string.Equals(candidate.Object.SchemaName, schemaName, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (candidates.Count == 0)
                return null;

            if (candidates.Count > 1)
                throw new ArgumentException(
                    $"'{objectName}' exists in more than one schema ({string.Join(", ", candidates.Select(candidate => candidate.Object.SchemaName))}). Say which schema to read it from.");

            // Everything below is read with the names as the database spells them, which is what its catalogue
            // queries compare against.
            var (resolved, kind) = candidates[0];
            var columns = await SqlCatalogueReader.ReadColumnsAsync(provider, connection, resolved.SchemaName, resolved.ObjectName, cancellationToken);

            // Views declare no keys, so they are not asked.
            var primaryKey = kind == ConnectorCatalogueObjectKind.Table
                ? await SqlCatalogueReader.ReadPrimaryKeyColumnsAsync(provider, connection, resolved.SchemaName, resolved.ObjectName, cancellationToken)
                : [];
            var foreignKeys = kind == ConnectorCatalogueObjectKind.Table
                ? await SqlCatalogueReader.ReadForeignKeysAsync(provider, connection, resolved.SchemaName, resolved.ObjectName, cancellationToken)
                : [];

            return new ConnectorCatalogueObjectDetail
            {
                SchemaName = resolved.SchemaName,
                Name = resolved.ObjectName,
                Kind = kind,
                Columns = [.. columns.Select(ToCatalogueColumn)],
                PrimaryKey = primaryKey,
                ForeignKeys = GroupForeignKeys(foreignKeys)
            };
        }
    }

    /// <summary>
    /// The columns a query would return, learnt from the database without reading a row. The statement is held
    /// to the same rule as an Object Type's 'select', and checked against it before anything is connected to.
    /// </summary>
    /// <exception cref="InvalidSettingValuesException">A setting a connection cannot be made without is missing or unusable.</exception>
    /// <exception cref="ArgumentException">The statement is not a single query, or the database would not accept it.</exception>
    public async Task<ConnectorCatalogueObjectDetail> DescribeStatementAsync(List<ConnectedSystemSettingValue> settings, string statement, ILogger logger, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(statement);
        logger.Verbose($"DescribeStatementAsync() called for {Name}");

        switch (SqlSchemaConfiguration.CheckSelectStatement(statement))
        {
            case SqlSchemaConfiguration.SelectStatementProblem.NotAQuery:
                throw new ArgumentException("The statement does not begin with SELECT or WITH. JIM reads objects with it, so it has to be a query.");
            case SqlSchemaConfiguration.SelectStatementProblem.MoreThanOneStatement:
                throw new ArgumentException("The statement contains a semicolon. It must be a single statement, with no terminator.");
        }

        var (provider, connection) = await OpenCatalogueConnectionAsync(settings, logger);
        using (connection)
        {
            List<SqlDiscoveredColumn> columns;
            try
            {
                columns = await SqlCatalogueReader.ReadStatementColumnsAsync(provider, connection, statement.Trim(), cancellationToken);
            }
            catch (DbException ex)
            {
                throw new ArgumentException($"The database would not accept the statement: {ex.Message}", ex);
            }

            return new ConnectorCatalogueObjectDetail
            {
                Kind = ConnectorCatalogueObjectKind.Statement,
                Columns = [.. columns.Select(ToCatalogueColumn)]
            };
        }
    }

    /// <summary>
    /// Opens a connection for a catalogue read, as schema discovery does: on the thread pool, because opening is
    /// synchronous all the way down and this is asked from a Blazor Server circuit.
    /// </summary>
    private async Task<(ISqlProvider Provider, DbConnection Connection)> OpenCatalogueConnectionAsync(List<ConnectedSystemSettingValue> settings, ILogger logger)
    {
        var provider = TryResolveProvider(settings)
            ?? throw new InvalidSettingValuesException($"Choose a {SqlConnectorConstants.SettingDatabaseType} before browsing the database.");
        var connectionSettings = BuildConnectionSettings(settings);

        var connection = await Task.Run(() => OpenConnection(provider, connectionSettings, settings, logger));
        return (provider, connection);
    }

    private static async Task<List<(SqlCatalogueObject Object, ConnectorCatalogueObjectKind Kind)>> ReadCatalogueObjectsAsync(
        ISqlProvider provider, DbConnection connection, CancellationToken cancellationToken)
    {
        var tables = await SqlCatalogueReader.ReadCatalogueObjectsAsync(provider, connection, provider.TablesCommandText, cancellationToken);
        var views = await SqlCatalogueReader.ReadCatalogueObjectsAsync(provider, connection, provider.ViewsCommandText, cancellationToken);

        return [.. tables.Select(table => (table, ConnectorCatalogueObjectKind.Table)), .. views.Select(view => (view, ConnectorCatalogueObjectKind.View))];
    }

    private static ConnectorCatalogueColumn ToCatalogueColumn(SqlDiscoveredColumn column) => new()
    {
        Name = column.Name,
        DataTypeName = column.ColumnType.TypeName,
        MaxLength = column.ColumnType.MaxLength,
        Precision = column.ColumnType.Precision,
        Scale = column.ColumnType.Scale,
        IsNullable = column.IsNullable
    };

    /// <summary>
    /// The catalogue reports a foreign key one column per row; a composite key is one constraint, so it is one
    /// entry, its columns kept in key order and paired with the columns they reference.
    /// </summary>
    private static List<ConnectorCatalogueForeignKey> GroupForeignKeys(List<SqlDiscoveredForeignKey> foreignKeyColumns) =>
        [.. foreignKeyColumns
            .GroupBy(column => column.ConstraintName, StringComparer.Ordinal)
            .Select(constraint => new ConnectorCatalogueForeignKey
            {
                ConstraintName = constraint.Key,
                Columns = [.. constraint.Select(column => column.ColumnName)],
                ReferencedSchemaName = constraint.First().ReferencedSchema,
                ReferencedObjectName = constraint.First().ReferencedTable,
                ReferencedColumns = [.. constraint.Select(column => column.ReferencedColumn)]
            })];
    #endregion

    #region IConnectorImportUsingCalls members
    /// <summary>
    /// Opens the connection this import run reads through, and resolves everything it will need for
    /// every page: the dialect, the Object Types document, and how zoneless date and time columns are to
    /// be interpreted.
    /// </summary>
    /// <param name="persistedConnectorData">
    /// The watermark the last run left behind, which a Delta Import reads its changes from. A Full
    /// Import reads everything there is regardless, but still records a new one where this Connected
    /// System is configured for Delta Imports, so that the next one has a baseline.
    /// </param>
    /// <exception cref="InvalidSettingValuesException">A setting a connection cannot be made without is missing or unusable.</exception>
    /// <exception cref="SqlSchemaConfigurationException">The Object Types document is unusable.</exception>
    public void OpenImportConnection(List<ConnectedSystemSettingValue> settingValues, string? persistedConnectorData, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(settingValues);
        logger.Verbose($"OpenImportConnection() called for {Name}");

        var provider = TryResolveProvider(settingValues)
            ?? throw new InvalidSettingValuesException($"Choose a {SqlConnectorConstants.SettingDatabaseType} before running an import.");

        // Parsed before connecting, for the same reason schema discovery does: a document that cannot be
        // used makes the connection pointless, and the administrator's problem is the document either way.
        var configuration = SqlSchemaConfiguration.Parse(GetString(settingValues, SqlConnectorConstants.SettingObjectTypes));
        var databaseTimeZone = ResolveDatabaseTimeZone(settingValues);

        _importConnection = OpenConnection(provider, BuildConnectionSettings(settingValues), settingValues, logger);
        _importProvider = provider;
        _importConfiguration = configuration;
        _importDatabaseTimeZone = databaseTimeZone;
        _importDeltaMode = ResolveDeltaImportMode(settingValues);
    }

    /// <summary>
    /// Reads one page of objects per configured Object Type, from the connection
    /// <see cref="OpenImportConnection"/> established.
    /// </summary>
    public Task<ConnectedSystemImportResult> ImportAsync(
        ConnectedSystem connectedSystem,
        ConnectedSystemRunProfile runProfile,
        List<ConnectedSystemPaginationToken> paginationTokens,
        string? persistedConnectorData,
        ILogger logger,
        CancellationToken cancellationToken,
        IConnectorProgress progress)
    {
        ArgumentNullException.ThrowIfNull(connectedSystem);
        ArgumentNullException.ThrowIfNull(runProfile);
        logger.Verbose($"ImportAsync() called for {Name}");

        if (_importConnection == null || _importProvider == null || _importConfiguration == null)
            throw new InvalidOperationException("Must call OpenImportConnection() before ImportAsync()!");

        var import = new SqlConnectorImport(_importProvider, _importConnection, _importConfiguration, _importDatabaseTimeZone, _importDeltaMode,
            connectedSystem, runProfile, paginationTokens, persistedConnectorData, logger, cancellationToken, progress);

        return runProfile.RunType switch
        {
            ConnectedSystemRunType.FullImport => import.GetFullImportObjectsAsync(),
            ConnectedSystemRunType.DeltaImport => import.GetDeltaImportObjectsAsync(),
            _ => throw new InvalidDataException($"Unsupported import run-type: {runProfile.RunType}")
        };
    }

    /// <summary>
    /// Releases the import connection, whether the import succeeded or failed.
    /// </summary>
    /// <returns>
    /// Always null. The only state this Connector carries between runs is the Delta Import watermark,
    /// and that is returned from the first page of the run itself so JIM saves it only once every page
    /// has been read. Returning it here would save it whether the run finished or not.
    /// </returns>
    public string? CloseImportConnection()
    {
        _importConnection?.Dispose();
        _importConnection = null;
        _importProvider = null;
        _importConfiguration = null;
        _importDatabaseTimeZone = TimeZoneInfo.Utc;
        _importDeltaMode = SqlDeltaImportMode.NotSet;

        return null;
    }
    #endregion

    #region IConnectorExportUsingCalls members
    /// <summary>
    /// Opens the connection this export run writes through, and resolves everything it will need for
    /// every batch: the dialect, the Object Types document, and how zoneless date and time columns are
    /// to be written.
    /// </summary>
    /// <param name="persistedConnectorData">
    /// The state the last run left behind. Not read: the only state this Connector carries between runs
    /// is the Delta Import watermark, which an export neither reads nor advances.
    /// </param>
    /// <exception cref="InvalidSettingValuesException">A setting a connection cannot be made without is missing or unusable.</exception>
    /// <exception cref="SqlSchemaConfigurationException">The Object Types document is unusable.</exception>
    public void OpenExportConnection(IList<ConnectedSystemSettingValue> settings, string? persistedConnectorData)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var logger = Log.ForContext<SqlConnector>();
        logger.Verbose($"OpenExportConnection() called for {Name}");

        var settingValues = settings.ToList();

        var provider = TryResolveProvider(settingValues)
            ?? throw new InvalidSettingValuesException($"Choose a {SqlConnectorConstants.SettingDatabaseType} before running an export.");

        // Parsed before connecting, exactly as an import does: a document that cannot be used makes the
        // connection pointless, and the administrator's problem is the document either way.
        var configuration = SqlSchemaConfiguration.Parse(GetString(settingValues, SqlConnectorConstants.SettingObjectTypes));
        var databaseTimeZone = ResolveDatabaseTimeZone(settingValues);

        _exportConnection = OpenConnection(provider, BuildConnectionSettings(settingValues), settingValues, logger);
        _exportProvider = provider;
        _exportConfiguration = configuration;
        _exportDatabaseTimeZone = databaseTimeZone;

        // The same opt-ins schema discovery and import map a column's type with: an export reads the
        // column catalogue to decide how to bind a value, and would otherwise reach a different answer
        // than the schema the administrator configured the Synchronisation Rules against.
        _exportTypeMappingOptions = BuildTypeMappingOptions(settingValues);
    }

    /// <summary>
    /// Applies a batch of Pending Exports, returning one result per Pending Export in the order they
    /// arrived.
    /// </summary>
    /// <param name="progress">
    /// Deliberately unused. An export acts per object, in a transaction each, and JIM already reports
    /// accurate per-batch counts around this call, so a step of this Connector's own would say less than
    /// those counts already do. This is why <see cref="GetPhases"/> declares nothing for an export.
    /// </param>
    public Task<List<ConnectedSystemExportResult>> ExportAsync(IList<PendingExport> pendingExports, CancellationToken cancellationToken, IConnectorProgress progress)
    {
        ArgumentNullException.ThrowIfNull(pendingExports);

        if (_exportConnection == null || _exportProvider == null || _exportConfiguration == null)
            throw new InvalidOperationException("Must call OpenExportConnection() before ExportAsync()!");

        var export = new SqlConnectorExport(_exportProvider, _exportConnection, _exportConfiguration, _exportDatabaseTimeZone,
            _exportTypeMappingOptions, Log.ForContext<SqlConnector>(), ExportInFlightGracePeriod);
        return export.ExecuteAsync(pendingExports, cancellationToken);
    }

    /// <summary>
    /// Releases the export connection, whether the export succeeded or failed.
    /// </summary>
    /// <returns>
    /// Always null. The only state this Connector carries between runs is the Delta Import watermark,
    /// which an export never touches; returning anything here would overwrite what an import persisted.
    /// </returns>
    public string? CloseExportConnection()
    {
        _exportConnection?.Dispose();
        _exportConnection = null;
        _exportProvider = null;
        _exportConfiguration = null;
        _exportDatabaseTimeZone = TimeZoneInfo.Utc;
        _exportTypeMappingOptions = SqlTypeMappingOptions.Default;

        return null;
    }
    #endregion

    #region IConnectorUniquenessProbe members
    /// <summary>
    /// Opens the connection this run's probes search through, exactly as an import opens its own: the same dialect,
    /// the same Object Types document, the password decrypted through the credential protection service and the
    /// server's certificate trusted on the same terms. A database that cannot be reached fails here, once, rather than
    /// on every object.
    /// </summary>
    /// <exception cref="InvalidSettingValuesException">A setting a connection cannot be made without is missing or unusable.</exception>
    /// <exception cref="SqlSchemaConfigurationException">The Object Types document is unusable.</exception>
    public void OpenUniquenessProbeConnection(ConnectedSystem connectedSystem, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(connectedSystem);
        ArgumentNullException.ThrowIfNull(logger);

        CloseUniquenessProbeConnection();

        var settingValues = connectedSystem.SettingValues.ToList();
        var provider = TryResolveProvider(settingValues)
            ?? throw new InvalidSettingValuesException($"Choose a {SqlConnectorConstants.SettingDatabaseType} before probing for values already in use.");

        // Parsed before connecting, as an import does: a document that cannot be used makes the connection pointless.
        var configuration = SqlSchemaConfiguration.Parse(GetString(settingValues, SqlConnectorConstants.SettingObjectTypes));

        _probeConnection = OpenConnection(provider, BuildConnectionSettings(settingValues), settingValues, logger);
        _uniquenessProbe = new SqlConnectorUniquenessProbe(provider, _probeConnection, configuration, logger);

        logger.Debug("OpenUniquenessProbeConnection: Probe connection to the {Database} database open.", provider.DisplayName);
    }

    /// <summary>
    /// Any column can be searched by value, and a multi-valued attribute is searched in its related table.
    /// </summary>
    public bool CanProbeAttribute(string attributeName) => !string.IsNullOrWhiteSpace(attributeName);

    /// <inheritdoc />
    public Task<UniquenessProbeResult> ProbeAsync(UniquenessProbeRequest request, ILogger logger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (_uniquenessProbe == null)
            throw new InvalidOperationException("Must call OpenUniquenessProbeConnection() before ProbeAsync()!");

        return _uniquenessProbe.ProbeAsync(request, cancellationToken);
    }

    /// <summary>
    /// Releases the probe connection. Safe to call when it was never opened, or when opening it failed.
    /// </summary>
    public void CloseUniquenessProbeConnection()
    {
        _uniquenessProbe = null;
        _probeConnection?.Dispose();
        _probeConnection = null;
    }
    #endregion

    #region IConnectorPhases members
    /// <summary>
    /// The steps this Connector performs, so an administrator watching an import can see where the time
    /// is going rather than one message at a time. A Full Import asks the database how many rows there
    /// are before reading any, because that answer is what turns the read into a percentage and a time
    /// remaining; a Delta Import asks what has changed instead, and then reads those rows.
    /// </summary>
    /// <remarks>
    /// Export declares nothing: it acts per object, in a transaction each, and JIM already reports
    /// accurate per-batch counts around the call, so a step would say less than the counts already do.
    /// </remarks>
    public IReadOnlyList<ConnectorPhase> GetPhases(ConnectedSystem connectedSystem, ConnectedSystemRunProfile runProfile)
    {
        return runProfile.RunType switch
        {
            ConnectedSystemRunType.FullImport =>
            [
                new ConnectorPhase(SqlConnectorPhases.Count, SqlConnectorPhases.CountName),
                new ConnectorPhase(SqlConnectorPhases.Fetch, SqlConnectorPhases.FetchName)
            ],
            ConnectedSystemRunType.DeltaImport =>
            [
                new ConnectorPhase(SqlConnectorPhases.QueryChanges, SqlConnectorPhases.QueryChangesName),
                new ConnectorPhase(SqlConnectorPhases.Fetch, SqlConnectorPhases.FetchName)
            ],
            _ => []
        };
    }
    #endregion

    #region IConnectorSecureEndpoint members
    /// <summary>
    /// The database server this system's settings connect to over an encrypted transport, so JIM can look
    /// at the certificate that server presents without any caller naming a host of their own.
    /// </summary>
    /// <returns>
    /// The endpoint, or null where this Connected System is not configured for an encrypted connection,
    /// in which case there is no certificate to look at. That null is the only thing stopping the shared
    /// certificate diagnosis path probing a server this system never connects to over TLS.
    /// </returns>
    public SecureEndpoint? ResolveSecureEndpoint(List<ConnectedSystemSettingValue> settingValues)
    {
        // Nothing encrypted is being attempted, so there is no certificate to look at.
        // Only a TLS-protected transport has a server certificate to look at. Oracle's Native Network
        // Encryption encrypts the session without one, so returning an endpoint for it would send the
        // shared diagnosis path hunting for a certificate that does not exist.
        if (ResolveEncryption(settingValues) != SqlConnectionEncryption.Tls)
            return null;

        var host = GetString(settingValues, SqlConnectorConstants.SettingHost);
        if (string.IsNullOrWhiteSpace(host))
            return null;

        // The dialect decides the port when the administrator leaves it blank, so the probe has to
        // resolve the same one a connection would have used rather than assuming a default of its own.
        var provider = TryResolveProvider(settingValues);
        if (provider == null)
            return null;

        var port = GetInt(settingValues, SqlConnectorConstants.SettingPort) ?? provider.GetDefaultPort(SqlConnectionEncryption.Tls);
        var timeoutSeconds = GetInt(settingValues, SqlConnectorConstants.SettingConnectionTimeout) ?? SqlConnectorConstants.DefaultConnectionTimeoutSeconds;

        return new SecureEndpoint(host, port, TimeSpan.FromSeconds(timeoutSeconds), "database server", provider.SecureTransportName, provider.SecureHandshakeFraming,
            TrustAnchorMustBeRoot: provider.TrustAnchorMustBeRoot);
    }
    #endregion

    #region IConnectorCertificateAware members
    /// <summary>
    /// Sets the certificate provider for JIM Store certificate validation.
    /// </summary>
    public void SetCertificateProvider(ICertificateProvider? certificateProvider)
    {
        _certificateProvider = certificateProvider;
    }
    #endregion

    #region IConnectorCredentialAware members
    /// <summary>
    /// Sets the credential protection service for decrypting stored passwords.
    /// </summary>
    public void SetCredentialProtection(ICredentialProtection? credentialProtection)
    {
        _credentialProtection = credentialProtection;
    }
    #endregion

    #region Connections
    /// <summary>
    /// Opens a connection to the database this Connected System is configured for. A failure is reported
    /// in terms of its cause where the driver hides that beneath a generic error, which is what a
    /// connection test, an Activity or a log line then shows.
    /// </summary>
    /// <remarks>
    /// The description is applied here, at the outermost point, so the certificate handling below still
    /// sees the driver's own exception, as it must to diagnose it.
    /// </remarks>
    /// <exception cref="ServerCertificateRejectedException">The server's certificate was refused, and this says which certificate and why.</exception>
    /// <exception cref="SqlConnectionFailedException">The connection failed, and the driver's message hid the cause; the driver's exception is the inner one.</exception>
    private DbConnection OpenConnection(ISqlProvider provider, SqlConnectionSettings connectionSettings, List<ConnectedSystemSettingValue> settingValues, ILogger logger)
    {
        try
        {
            return OpenTrustingJimCertificateStore(provider, connectionSettings, settingValues, logger);
        }
        catch (DbException ex) when (ex is not SqlConnectionFailedException)
        {
            var description = provider.DescribeConnectionFailure(ex);
            if (description == ex.Message)
                throw;

            throw new SqlConnectionFailedException(description, ex);
        }
    }

    /// <summary>
    /// Opens a connection to the database this Connected System is configured for, supplying JIM's own
    /// certificate store as an additional trust anchor where the driver has a way of taking one.
    /// </summary>
    /// <remarks>
    /// The order matters and is what keeps trust additive. An ordinary connection is attempted first, so
    /// the operating system's certificate bundle always gets the first say and nothing JIM does can
    /// narrow it. Only when that is refused does JIM look at what the server presented, and only a
    /// certificate that JIM's own certificate store vouches for, and that passes every check JIM makes
    /// of it (validity period, the name it was issued for), is then accepted for a second attempt.
    /// </remarks>
    /// <exception cref="ServerCertificateRejectedException">The server's certificate was refused, and this says which certificate and why.</exception>
    private DbConnection OpenTrustingJimCertificateStore(ISqlProvider provider, SqlConnectionSettings connectionSettings, List<ConnectedSystemSettingValue> settingValues, ILogger logger)
    {
        if (provider.ValidatesCertificatesThroughJim && connectionSettings.Encryption == SqlConnectionEncryption.Tls)
            connectionSettings = connectionSettings with { TrustedCertificates = LoadStoreCertificates() };

        try
        {
            return Open(provider, connectionSettings);
        }
        catch (DbException ex) when (connectionSettings.Encryption == SqlConnectionEncryption.Tls)
        {
            // A driver reports a refused certificate as an ordinary connection failure, so before
            // reporting one, go and look at what the server actually presented. No further check that
            // TLS is in use is needed here: ResolveSecureEndpoint returns nothing unless it is.
            List<byte[]>? toHandOver = null;

            var rejection = ServerCertificateDiagnosis.Describe(this, settingValues, _certificateProvider, ex, logger,
                (endpoint, trustedCertificates) =>
                {
                    var reading = ReadServerCertificate(endpoint, trustedCertificates, logger);

                    // Sound on every count JIM checks, which leaves only one explanation for the refusal:
                    // what vouches for it is JIM's certificate store rather than the operating system's
                    // bundle, and the driver only knows about the latter.
                    if (reading is { Diagnostic.FailureReason: ServerCertificateFailureReason.None, Chain: { } chain } &&
                        IsVouchedForByJimCertificateStore(chain, trustedCertificates))
                        toHandOver = WhatToHandTheDriver(provider, chain, trustedCertificates);

                    return reading?.Diagnostic;
                });

            if (rejection != null)
                throw rejection;

            // Nothing to add to what the driver already decided: nothing JIM can vouch for in a form this
            // driver accepts, this attempt was already the retry, or JIM made the decision itself the first time.
            if (toHandOver == null || connectionSettings.PinnedTrustPath != null || provider.ValidatesCertificatesThroughJim)
                throw;

            // A failure to prepare the file is reported as the connection failure it accompanies, rather
            // than replacing the driver's account of what went wrong with a filesystem one.
            if (!TryPrepareTrustedServerCertificates(provider, toHandOver, logger))
                throw;

            logger.Information("The {Transport} connection to {Host} was refused by the driver, but the server's certificate chain is one the JIM certificate store vouches for, so it is being supplied to the driver as an additional trust anchor",
                provider.SecureTransportName, LogSanitiser.Sanitise(connectionSettings.Host));

            return Open(provider, connectionSettings with { PinnedTrustPath = _trustedServerCertificates!.Path });
        }
    }

    /// <summary>
    /// The JIM certificate store, read afresh for each connection so that one added since the last is honoured, and
    /// held until the Connector is disposed because a connection may validate against it for as long as it is open.
    /// </summary>
    private List<X509Certificate2> LoadStoreCertificates()
    {
        var certificates = ServerCertificateDiagnosis.LoadTrustedCertificates(_certificateProvider);
        _storeCertificates.AddRange(certificates);
        return certificates;
    }

    /// <summary>
    /// The certificates to hand the driver for a chain the JIM certificate store vouches for, or null where this
    /// driver could not be satisfied by anything the store holds.
    /// </summary>
    /// <remarks>
    /// A driver that matches exactly gets the server's own certificate, whichever certificate in the chain the store
    /// vouches through. One that accepts only a root (Oracle Database) builds the chain from what it is handed, ignoring
    /// what the server sends, so it gets the trusted root and every intermediate beneath it, and nothing at all unless
    /// the root itself is trusted: an intermediate alone would be refused again.
    /// </remarks>
    private static List<byte[]>? WhatToHandTheDriver(ISqlProvider provider, PresentedServerCertificateChain chain, IReadOnlyCollection<X509Certificate2> trustedCertificates)
    {
        if (!provider.TrustAnchorMustBeRoot)
            return [chain.Leaf.Data];

        // Matched on the whole certificate, not the SHA-1 thumbprint (see CertificateIdentity).
        if (chain.Root == null || !trustedCertificates.Any(c => CertificateIdentity.SameCertificate(c, chain.Root.Data)))
            return null;

        return [chain.Root.Data, .. chain.Intermediates.Select(intermediate => intermediate.Data)];
    }

    /// <summary>
    /// Materialises the certificates for the driver, which will only take a trust anchor as a path.
    /// </summary>
    /// <returns>Whether they are ready to be handed to a connection.</returns>
    private bool TryPrepareTrustedServerCertificates(ISqlProvider provider, List<byte[]> derEncodedCertificates, ILogger logger)
    {
        try
        {
            _trustedServerCertificates?.Dispose();
            _trustedServerCertificates = provider.TrustAnchorMustBeRoot
                ? SqlTrustedServerCertificates.CreateWallet(derEncodedCertificates, logger)
                : SqlTrustedServerCertificates.CreateFile(derEncodedCertificates[0], logger);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException or NotSupportedException or System.Security.SecurityException or CryptographicException)
        {
            _trustedServerCertificates = null;
            logger.Warning(ex, "Could not prepare the certificates from the JIM certificate store for this connection. The connection will use the operating system trust anchors only");
            return false;
        }
    }

    /// <summary>
    /// Looks at the certificate a server presents, connecting again over plain TLS purely to see it.
    /// </summary>
    /// <remarks>
    /// Overridable so the trust decision above can be exercised in tests without standing up a TLS
    /// server; production always reads the real server.
    /// </remarks>
    internal virtual ServerCertificateReading? ReadServerCertificate(SecureEndpoint endpoint, IReadOnlyCollection<X509Certificate2> trustedCertificates, ILogger logger)
    {
        return ServerCertificateProbe.Read(endpoint.Host, endpoint.Port, trustedCertificates, endpoint.Timeout,
            logger, endpoint.ServerDescription, endpoint.SecureTransportName, endpoint.HandshakeFraming, endpoint.TrustAnchorMustBeRoot);
    }

    /// <summary>
    /// Opens one connection, leaving nothing behind when it fails.
    /// </summary>
    private static DbConnection Open(ISqlProvider provider, SqlConnectionSettings connectionSettings)
    {
        var connection = provider.CreateConnection(provider.BuildConnectionString(connectionSettings));

        try
        {
            // Anything the dialect cannot express in a connection string is applied here, while the
            // connection is built but not yet open. Oracle's Native Network Encryption is the case that
            // needs it: without this the connection string would be correct and the session unencrypted.
            provider.ConfigureConnection(connection, connectionSettings);

            connection.Open();

            // And anything the dialect can only apply to a live session is applied here, before a single
            // value crosses the connection. Oracle's session time zone is the case that needs it: the
            // driver has no way to set it before the connection is open, and a local-time-zone column
            // read on an unpinned session comes back in the Worker host's zone rather than the
            // Connected System's.
            provider.ConfigureOpenedConnection(connection, connectionSettings);

            return connection;
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or ArgumentException or SocketException or IOException)
        {
            connection.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Whether the certificate chain a server presented holds something an administrator added in
    /// Admin &gt; Certificates: its root, an intermediate, or the server's own certificate.
    /// </summary>
    /// <remarks>
    /// The same rule as every other connector (<see cref="CertificateStoreTrust"/>), judged on what the
    /// server sent rather than anything JIM downloaded. Deliberately narrower than "would this validate": the
    /// operating system's own anchors are excluded, because a certificate they already vouch for and that a
    /// driver still refused was refused for some other reason, and accepting it anyway would waive that reason.
    /// </remarks>
    private static bool IsVouchedForByJimCertificateStore(PresentedServerCertificateChain chain, IReadOnlyCollection<X509Certificate2> trustedCertificates)
    {
        var sent = chain.All
            .Skip(1)
            .Where(certificate => certificate.Source == ServerCertificateChainElementSource.SentByServer)
            .Select(certificate => X509CertificateLoader.LoadCertificate(certificate.Data))
            .ToList();

        try
        {
            using var certificate = X509CertificateLoader.LoadCertificate(chain.Leaf.Data);
            return CertificateStoreTrust.VouchesFor(certificate, sent, trustedCertificates);
        }
        finally
        {
            foreach (var sentCertificate in sent)
                sentCertificate.Dispose();
        }
    }
    #endregion

    #region private methods
    /// <summary>
    /// Resolves the provider for the configured database type, or null where no usable type is set.
    /// </summary>
    /// <remarks>
    /// Null rather than an exception, for the callers that answer a question rather than doing work:
    /// a half-configured Connected System has no dialect yet, and that is an answer, not a failure.
    /// </remarks>
    private ISqlProvider? TryResolveProvider(List<ConnectedSystemSettingValue> settingValues)
    {
        var databaseType = GetString(settingValues, SqlConnectorConstants.SettingDatabaseType) switch
        {
            SqlConnectorConstants.DatabaseTypeSqlServer => SqlDatabaseType.SqlServer,
            SqlConnectorConstants.DatabaseTypeOracle => SqlDatabaseType.Oracle,
            SqlConnectorConstants.DatabaseTypePostgreSql => SqlDatabaseType.PostgreSql,
            _ => SqlDatabaseType.NotSet
        };

        return databaseType == SqlDatabaseType.NotSet ? null : ProviderFactory(databaseType);
    }

    /// <summary>
    /// Turns the discrete settings an administrator supplied into what a provider needs to build its own
    /// connection string. The password is decrypted here and goes no further than the provider.
    /// </summary>
    /// <exception cref="InvalidSettingValuesException">A setting a connection cannot be made without is missing.</exception>
    private SqlConnectionSettings BuildConnectionSettings(List<ConnectedSystemSettingValue> settingValues)
    {
        var host = GetString(settingValues, SqlConnectorConstants.SettingHost);
        var username = GetString(settingValues, SqlConnectorConstants.SettingUsername);
        var password = GetEncrypted(settingValues, SqlConnectorConstants.SettingPassword);

        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
            throw new InvalidSettingValuesException(
                $"Missing setting values for {SqlConnectorConstants.SettingHost}, {SqlConnectorConstants.SettingUsername} or {SqlConnectorConstants.SettingPassword}.");

        // Decrypt the password if credential protection is available. If it is not, or the value is
        // plain text, it is used as-is.
        var decryptedPassword = _credentialProtection?.Unprotect(password) ?? password;

        var identifiedBy = GetString(settingValues, SqlConnectorConstants.SettingOracleDatabaseIdentifiedBy);

        return new SqlConnectionSettings
        {
            Host = host,
            Port = GetInt(settingValues, SqlConnectorConstants.SettingPort),
            DatabaseName = GetString(settingValues, SqlConnectorConstants.SettingDatabaseName),

            // Only ever one of these is configured: the identification question decides which field the
            // administrator was asked for, so reading both would risk sending a stale value.
            ServiceName = identifiedBy == SqlConnectorConstants.OracleIdentifiedByServiceName ? GetString(settingValues, SqlConnectorConstants.SettingOracleServiceName) : null,
            Sid = identifiedBy == SqlConnectorConstants.OracleIdentifiedBySid ? GetString(settingValues, SqlConnectorConstants.SettingOracleSid) : null,
            Username = username,
            Password = decryptedPassword,
            Encryption = ResolveEncryption(settingValues),
            ConnectionTimeoutSeconds = GetInt(settingValues, SqlConnectorConstants.SettingConnectionTimeout) ?? SqlConnectorConstants.DefaultConnectionTimeoutSeconds,

            // Carried on the connection settings as well as held for the value conversions, because one
            // dialect has to act on it while the connection is being established rather than afterwards:
            // Oracle returns a TIMESTAMP WITH LOCAL TIME ZONE column in the session's time zone, so the
            // session is pinned to this zone as it opens.
            DatabaseTimeZone = ResolveDatabaseTimeZone(settingValues)
        };
    }

    /// <summary>
    /// The time zone a zoneless date and time column is recorded in, as the administrator declared it.
    /// Validated when the Connected System is saved, so a failure here means the setting changed to
    /// something this deployment does not know since; the run fails rather than silently taking UTC and
    /// moving every date by the offset.
    /// </summary>
    /// <exception cref="InvalidSettingValuesException">The configured time zone is not one this deployment recognises.</exception>
    private static TimeZoneInfo ResolveDatabaseTimeZone(List<ConnectedSystemSettingValue> settingValues)
    {
        var timeZone = GetString(settingValues, SqlConnectorConstants.SettingDatabaseTimeZone);

        if (string.IsNullOrWhiteSpace(timeZone))
            return TimeZoneInfo.Utc;

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timeZone);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw new InvalidSettingValuesException(
                $"{SqlConnectorConstants.SettingDatabaseTimeZone} '{timeZone}' is not a time zone this deployment recognises, so date and time columns carrying no offset cannot be interpreted.");
        }
    }

    /// <summary>
    /// Works out how this Connected System's traffic is protected, from whichever encryption setting its
    /// database type asks for.
    /// <para>
    /// The two are asked separately because the answers are not the same shape: SQL Server has one
    /// encrypted transport and so takes a checkbox, while Oracle has two unrelated mechanisms whose
    /// choice decides which listener and port the connection goes to. Both default to encrypted, so a
    /// Connected System is never quietly the least protected thing on the network.
    /// </para>
    /// </summary>
    private static SqlConnectionEncryption ResolveEncryption(List<ConnectedSystemSettingValue> settingValues)
    {
        var databaseType = GetString(settingValues, SqlConnectorConstants.SettingDatabaseType);

        if (databaseType == SqlConnectorConstants.DatabaseTypeOracle)
        {
            // A Connected System created before this setting existed has no stored value, so an absent
            // one means the default rather than no encryption.
            var oracleEncryption = GetString(settingValues, SqlConnectorConstants.SettingOracleEncryption);
            if (string.IsNullOrWhiteSpace(oracleEncryption))
                oracleEncryption = SqlConnectorConstants.DefaultOracleEncryption;

            return oracleEncryption switch
            {
                SqlConnectorConstants.OracleEncryptionTcps => SqlConnectionEncryption.Tls,
                SqlConnectorConstants.OracleEncryptionNone => SqlConnectionEncryption.None,
                _ => SqlConnectionEncryption.OracleNativeNetworkEncryption
            };
        }

        // Microsoft SQL Server and PostgreSQL, and the fallback while a database type has not been chosen yet: encrypted
        // unless an administrator has deliberately cleared the checkbox.
        return GetCheckbox(settingValues, SqlConnectorConstants.SettingSqlServerEncryptConnection) == false
            ? SqlConnectionEncryption.None
            : SqlConnectionEncryption.Tls;
    }

    /// <summary>
    /// Checks that the time zone an administrator named is one this deployment knows, because a zoneless
    /// date and time column cannot be interpreted without it and a typo would otherwise only surface
    /// mid-import.
    /// </summary>
    private static ConnectorSettingValueValidationResult? ValidateDatabaseTimeZone(List<ConnectedSystemSettingValue> settingValues)
    {
        var settingValue = settingValues.SingleOrDefault(sv => sv.Setting.Name == SqlConnectorConstants.SettingDatabaseTimeZone);
        var timeZone = settingValue?.StringValue;

        // Required, so a missing value is already reported by the generic validator; there is nothing
        // here to add to that.
        if (settingValue == null || string.IsNullOrWhiteSpace(timeZone))
            return null;

        try
        {
            TimeZoneInfo.FindSystemTimeZoneById(timeZone);
            return null;
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return ConnectorSettingValueValidationResult.Failure(settingValue,
                JimMessage.Create(ConnectorMessageCatalogues.Connectors, nameof(ConnectorMessages.SqlTimeZoneUnknown), SqlConnectorConstants.SettingDatabaseTimeZone, timeZone), ex);
        }
    }

    /// <summary>
    /// How this Connected System's Delta Imports find out what has changed, or
    /// <see cref="SqlDeltaImportMode.NotSet"/> where nobody has said. Not set is an answer rather than a
    /// failure: a Connected System that only runs Full Imports never needs one.
    /// </summary>
    private static SqlDeltaImportMode ResolveDeltaImportMode(List<ConnectedSystemSettingValue> settingValues)
    {
        return GetString(settingValues, SqlConnectorConstants.SettingDeltaImportMode) switch
        {
            SqlConnectorConstants.DeltaImportModeChangeLogTable => SqlDeltaImportMode.ChangeLogTable,
            SqlConnectorConstants.DeltaImportModeWatermarkColumn => SqlDeltaImportMode.WatermarkColumn,
            _ => SqlDeltaImportMode.NotSet
        };
    }

    /// <summary>
    /// Checks that the Object Types document can be used, so that a Connected System is never saved
    /// with configuration that schema discovery or a Delta Import would then refuse. A missing document
    /// is left alone: the setting is required, and the generic validator has already said so.
    /// </summary>
    private static ConnectorSettingValueValidationResult? ValidateObjectTypes(List<ConnectedSystemSettingValue> settingValues)
    {
        var settingValue = settingValues.SingleOrDefault(sv => sv.Setting.Name == SqlConnectorConstants.SettingObjectTypes);
        if (settingValue == null || string.IsNullOrWhiteSpace(settingValue.StringValue))
            return null;

        try
        {
            // Whether the document can serve the configured Delta Import Mode is a question about the
            // selected Object Types, so it is asked by ValidateObjectTypeSelection wherever JIM has the
            // schema in hand, and by the import itself as a backstop; here the document only has to parse.
            SqlSchemaConfiguration.Parse(settingValue.StringValue);
            return null;
        }
        catch (SqlSchemaConfigurationException ex)
        {
            return new ConnectorSettingValueValidationResult
            {
                IsValid = false,
                ErrorMessage = ex.Message,
                ErrorDetail = ex.Detail,
                SettingValue = settingValue,
                Exception = ex
            };
        }
    }

    /// <summary>
    /// The per-Connected System choices that change how a column's SQL type maps onto a JIM attribute
    /// type. Both are Oracle-only opt-ins, and both are off unless an administrator turned them on.
    /// </summary>
    private static SqlTypeMappingOptions BuildTypeMappingOptions(List<ConnectedSystemSettingValue> settingValues)
    {
        return new SqlTypeMappingOptions
        {
            TreatSingleDigitNumberAsBoolean = GetCheckbox(settingValues, SqlConnectorConstants.SettingTreatNumber1AsBoolean) ?? false,
            TreatRaw16AsGuid = GetCheckbox(settingValues, SqlConnectorConstants.SettingTreatRaw16AsGuid) ?? false
        };
    }

    /// <summary>
    /// Opens a connection and runs the dialect's cheapest statement on it, so that configuration which
    /// cannot reach its database is never saved.
    /// </summary>
    /// <returns>The problem to report, or null where the database answered.</returns>
    private ConnectorSettingValueValidationResult? TestDatabaseConnectivity(List<ConnectedSystemSettingValue> settingValues, ILogger logger)
    {
        try
        {
            var provider = TryResolveProvider(settingValues);
            if (provider == null)
                return Failure(settingValues, SqlConnectorConstants.SettingDatabaseType,
                    JimMessage.Create(ConnectorMessageCatalogues.Connectors, nameof(ConnectorMessages.SqlChooseDatabaseType), SqlConnectorConstants.SettingDatabaseType));

            var connectionSettings = BuildConnectionSettings(settingValues);

            using var connection = OpenConnection(provider, connectionSettings, settingValues, logger);
            using var command = provider.CreateCommand(connection, provider.ConnectivityTestCommandText);
            command.ExecuteScalar();

            return null;
        }
        catch (InvalidSettingValuesException)
        {
            return Failure(settingValues, SqlConnectorConstants.SettingHost,
                JimMessage.Create(ConnectorMessageCatalogues.Connectors, nameof(ConnectorMessages.SqlMissingConnectionValues),
                    SqlConnectorConstants.SettingHost, SqlConnectorConstants.SettingUsername, SqlConnectorConstants.SettingPassword));
        }
        catch (ServerCertificateRejectedException ex)
        {
            // Already carries the certificate and what to do about it, which is what the portal renders.
            return ex.Detail is { } detail
                ? Failure(settingValues, SqlConnectorConstants.SettingHost, detail, ex)
                : Failure(settingValues, SqlConnectorConstants.SettingHost, ex.Message, ex);
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or ArgumentException or NotSupportedException or SocketException or IOException or TimeoutException)
        {
            // The driver's own account of the failure is what an administrator needs (a refused login, an
            // unknown database, an unreachable host all read differently), and it never contains the
            // credential: JIM hands the password to the driver's connection string builder and nowhere else.
            // Warning, not Error: this is settings validation, and an administrator naming a host that
            // cannot be reached is an ordinary, expected outcome which JIM handles and reports back on the
            // settings form. At Error, every mistyped hostname became an application error in the service
            // log; it also aborted twelve unrelated Run Profiles in the Scenario 016 matrix, because the
            // integration harness treats any Error line as a scenario failure and the matrix deliberately
            // provokes this path to prove validation rejects bad settings. The exception is still logged,
            // so nothing is lost for diagnosis.
            logger.Warning(ex, "TestDatabaseConnectivity failed");
            return Failure(settingValues, SqlConnectorConstants.SettingHost,
                JimMessage.Create(ConnectorMessageCatalogues.Connectors, nameof(ConnectorMessages.SqlConnectFailed), ex.Message), ex);
        }
    }

    /// <summary>
    /// Builds a failed validation result, attached to the setting the problem belongs to where there is one.
    /// </summary>
    private static ConnectorSettingValueValidationResult Failure(List<ConnectedSystemSettingValue> settingValues, string settingName, JimMessage message, Exception? exception = null) =>
        ConnectorSettingValueValidationResult.Failure(settingValues.SingleOrDefault(sv => sv.Setting.Name == settingName), message, exception);

    private static ConnectorSettingValueValidationResult Failure(List<ConnectedSystemSettingValue> settingValues, string settingName, string errorMessage, Exception? exception = null)
    {
        return new ConnectorSettingValueValidationResult
        {
            IsValid = false,
            ErrorMessage = errorMessage,
            SettingValue = settingValues.SingleOrDefault(sv => sv.Setting.Name == settingName),
            Exception = exception
        };
    }

    private static string? GetString(List<ConnectedSystemSettingValue> settingValues, string settingName) =>
        settingValues.SingleOrDefault(sv => sv.Setting.Name == settingName)?.StringValue;

    private static string? GetEncrypted(List<ConnectedSystemSettingValue> settingValues, string settingName) =>
        settingValues.SingleOrDefault(sv => sv.Setting.Name == settingName)?.StringEncryptedValue;

    private static int? GetInt(List<ConnectedSystemSettingValue> settingValues, string settingName) =>
        settingValues.SingleOrDefault(sv => sv.Setting.Name == settingName)?.IntValue;

    private static bool? GetCheckbox(List<ConnectedSystemSettingValue> settingValues, string settingName) =>
        settingValues.SingleOrDefault(sv => sv.Setting.Name == settingName)?.CheckboxValue;
    #endregion

    #region IDisposable members
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (_disposed) return;

        if (disposing)
        {
            // Belt and braces: the Worker closes an import or export connection explicitly, but a
            // Connector disposed without that must not leave a session open on a customer's database.
            _importConnection?.Dispose();
            _importConnection = null;

            _exportConnection?.Dispose();
            _exportConnection = null;

            _probeConnection?.Dispose();
            _probeConnection = null;
            _uniquenessProbe = null;

            _trustedServerCertificates?.Dispose();
            _trustedServerCertificates = null;

            foreach (var certificate in _storeCertificates)
                certificate.Dispose();
            _storeCertificates.Clear();
        }

        _disposed = true;
    }
    #endregion
}
