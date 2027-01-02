// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Connectors.Sql;
using JIM.Connectors.Sql.Providers;
using JIM.Models.Core;
using JIM.Models.Staging;
using JIM.Utilities;
using Microsoft.Data.SqlClient;
using Npgsql;
using NUnit.Framework;
using Serilog.Core;
using Serilog.Events;
using System.Collections.ObjectModel;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;

namespace JIM.Worker.Tests.Connectors;

/// <summary>
/// A stand-in for a database server behind <see cref="ISqlProvider"/>, so the JIM SQL Connector's
/// connection handling can be exercised without one. The Connector never touches a driver type
/// directly, which is what makes this substitution possible at all.
/// </summary>
internal sealed class FakeSqlProvider : SqlProviderBase
{
    /// <summary>
    /// Thrown by <see cref="DbConnection.Open"/> instead of connecting, which is how an unreachable
    /// server or a refused login is expressed here.
    /// </summary>
    internal Exception? OpenFailure { get; init; }

    /// <summary>
    /// When set, a connection succeeds only once it has been built with a pinned server certificate,
    /// which is how a driver that refuses a certificate the operating system's bundle does not vouch
    /// for, and accepts it once told to, is expressed here.
    /// </summary>
    internal bool SucceedsOnlyWithAPinnedCertificate { get; init; }

    /// <summary>
    /// Whether this dialect's driver accepts only a root certificate authority as its trust anchor. Settable so a
    /// test can stand in for Oracle Database, whose driver is handed a wallet of the chain rather than one certificate.
    /// </summary>
    internal bool RequiresRootTrustAnchor { get; init; }

    /// <summary>
    /// What the connectivity query returns when the connection opens.
    /// </summary>
    internal object? ConnectivityTestResult { get; init; } = 1;

    /// <summary>
    /// Whether this dialect compares text exactly where a column states no collation. Settable so a test can
    /// stand in for Oracle Database, which does.
    /// </summary>
    internal bool TextComparesExactlyByDefaultOverride { get; init; }

    public override bool TextComparesExactlyByDefault => TextComparesExactlyByDefaultOverride;

    /// <summary>
    /// The command text every command created through this provider was given, in order, so a test can
    /// assert that the Connector ran the dialect's own connectivity query rather than one of its own.
    /// </summary>
    internal List<string> ExecutedCommandTexts { get; } = [];

    /// <summary>
    /// Every command this stand-in was asked to run, with the values bound to it and the transaction it
    /// was enlisted in, so an export test can assert what was written, that it was written as bound
    /// parameters, and that it was written inside the object's own transaction.
    /// </summary>
    internal List<FakeExecutedCommand> ExecutedCommands { get; } = [];

    /// <summary>
    /// Every command that was not a schema-catalogue query, which for an export is exactly the
    /// statements it wrote. An export reads the column catalogue before it writes anything, so a test
    /// asserting on what was written filters those reads out rather than counting them as writes.
    /// </summary>
    internal IReadOnlyList<FakeExecutedCommand> ExecutedStatements =>
        [.. ExecutedCommands.Where(command => !IsCatalogueQuery(command.CommandText))];

    /// <summary>
    /// The text of every command that was not a schema-catalogue query, in order.
    /// </summary>
    internal IReadOnlyList<string> ExecutedStatementTexts =>
        [.. ExecutedCommandTexts.Where(commandText => !IsCatalogueQuery(commandText))];

    /// <summary>
    /// How many times the column catalogue was read, which is what tells a plan resolved once per
    /// Object Type from one resolved per object.
    /// </summary>
    internal int ColumnCatalogueReadCount => ExecutedCommandTexts.Count(commandText => commandText == ColumnsCommandText);

    private bool IsCatalogueQuery(string commandText) =>
        commandText == TablesCommandText ||
        commandText == ViewsCommandText ||
        commandText == ColumnsCommandText ||
        commandText == PrimaryKeyColumnsCommandText ||
        commandText == ForeignKeyColumnsCommandText ||
        commandText == ColumnIgnoresCaseQuery;

    /// <summary>
    /// Every transaction this stand-in handed out, so a test can assert that one was committed on
    /// success and rolled back on failure.
    /// </summary>
    internal List<FakeDbTransaction> Transactions { get; } = [];

    /// <summary>
    /// When set, every command beyond this many fails, which is how a database that goes away part way
    /// through a run is expressed here.
    /// </summary>
    internal int? FailAfterCommandCount { get; set; }

    /// <summary>
    /// When set, any command whose text contains this fails, which is how one object's write failing
    /// while its neighbours succeed is expressed here.
    /// </summary>
    internal string? FailWhenCommandTextContains { get; set; }

    /// <summary>
    /// The message and SQLSTATE the failure <see cref="FailWhenCommandTextContains"/> raises, when set, so a
    /// test can stand in for a particular database refusal (a duplicate key, say) rather than a generic one. Raised as
    /// PostgreSQL's driver raises it, the one exception of the supported drivers a test can construct.
    /// </summary>
    internal (string Message, string SqlState)? FailureDetail { get; set; }

    /// <summary>
    /// Called with each command's text just before the stand-in runs it, so a test can act at the moment a statement
    /// is in flight (cancelling the run it belongs to, say).
    /// </summary>
    internal Action<string>? BeforeExecute { get; set; }

    /// <summary>
    /// When set, any command whose text contains this reports that it affected no row, without raising.
    /// That is how a statement the database accepted but applied to nothing is expressed here: a row an
    /// UPDATE or a DELETE keys on that is no longer there, or an INSERT a trigger silently discards.
    /// </summary>
    internal string? AffectsNoRowsWhenCommandTextContains { get; set; }

    /// <summary>
    /// The key this stand-in database generates for an inserted row, handed back through whichever
    /// mechanism <see cref="GeneratedKeyRetrievalMode"/> declares.
    /// </summary>
    internal object? GeneratedKey { get; set; }

    /// <summary>
    /// How this stand-in hands a generated key back. Settable so both dialects' mechanisms are
    /// exercisable without a database server.
    /// </summary>
    internal SqlGeneratedKeyRetrieval GeneratedKeyRetrievalMode { get; init; } = SqlGeneratedKeyRetrieval.ResultSet;

    /// <summary>
    /// Every connection string built through this provider, so a test can assert what the Connector
    /// asked for without a driver parsing it first.
    /// </summary>
    internal List<SqlConnectionSettings> BuiltConnectionSettings { get; } = [];

    /// <summary>
    /// Every connection this provider handed out, so a test can assert that one was released rather
    /// than left open on the stand-in database.
    /// </summary>
    internal List<FakeDbConnection> OpenConnections { get; } = [];

    /// <summary>
    /// The tables, views, columns and foreign keys this stand-in database declares, which is what
    /// schema discovery reads. Empty unless a test populates it.
    /// </summary>
    internal FakeSqlCatalogue Catalogue { get; } = new();

    /// <summary>
    /// The settings every connection was configured with before being opened, so a test can assert that
    /// the Connector gives the dialect its chance to configure the connection object itself.
    /// </summary>
    internal List<SqlConnectionSettings> ConfiguredConnectionSettings { get; } = [];

    /// <summary>
    /// The settings every connection was configured with once it was open, which is the only point a
    /// session setting such as Oracle Database's session time zone can be applied at.
    /// </summary>
    internal List<SqlConnectionSettings> ConfiguredOpenConnectionSettings { get; } = [];

    /// <summary>
    /// What state each connection was actually in when the dialect was given its post-open chance, so a
    /// test can prove the hook is not simply the pre-open one called a second time.
    /// </summary>
    internal List<ConnectionState> ConnectionStatesWhenConfiguredOpen { get; } = [];

    /// <summary>
    /// Whether this stand-in database compares text case-sensitively, as Oracle Database does by default. Off, it
    /// compares the way Microsoft SQL Server's default collation does: without regard to case.
    /// </summary>
    internal bool CaseSensitiveCollation { get; init; }

    /// <summary>
    /// Whether this stand-in can say how a column compares text, as Microsoft SQL Server can from its catalogue. Off,
    /// it stands for a dialect that cannot (Oracle Database, as JIM reads it).
    /// </summary>
    internal bool CanReportColumnCollation { get; init; } = true;

    /// <summary>
    /// The stand-in for the dialect's "does this column ignore case" catalogue query.
    /// </summary>
    internal const string ColumnIgnoresCaseQuery = "FAKE CATALOGUE: COLUMN IGNORES CASE";

    public override string? ColumnIgnoresCaseCommandText => CanReportColumnCollation ? ColumnIgnoresCaseQuery : null;

    /// <summary>
    /// Which dialect this stand-in speaks. Settable so a test can exercise the Oracle type-mapping
    /// opt-ins, which are the one place schema discovery's answer depends on the database server.
    /// </summary>
    internal SqlDatabaseType DialectUnderTest { get; init; } = SqlDatabaseType.SqlServer;

    public override SqlDatabaseType DatabaseType => DialectUnderTest;

    public override string DisplayName => "Fake Database";

    public override string ParameterPrefix => "@";

    public override string ConnectivityTestCommandText => "SELECT 1";

    public override SqlGeneratedKeyRetrieval GeneratedKeyRetrieval => GeneratedKeyRetrievalMode;

    public override bool TrustAnchorMustBeRoot => RequiresRootTrustAnchor;

    public override int GetDefaultPort(SqlConnectionEncryption encryption) => 1433;

    protected override char OpenQuote => '[';

    protected override char CloseQuote => ']';

    public override DbParameter CreateParameter(string parameterName, object? value, SqlColumnType? columnType = null)
    {
        SqlIdentifier.ValidateParameterName(parameterName, nameof(parameterName));
        return new FakeDbParameter { ParameterName = parameterName, Value = value ?? DBNull.Value, ColumnType = columnType };
    }

    /// <summary>
    /// Microsoft SQL Server's answer, which this stand-in otherwise speaks: a DateTime's binding depends
    /// on the column it meets. Asking here is what makes an import read the column types it compares
    /// against, so every date-valued test exercises that path.
    /// </summary>
    public override bool NeedsColumnTypeToBind(object? value) => value is DateTime;

    /// <summary>
    /// Nothing to bind where the key comes back as a result set, and an output parameter where it comes
    /// back through one; exactly the split the two real dialects make.
    /// </summary>
    public override DbParameter? CreateGeneratedKeyParameter(string parameterName, AttributeDataType keyType)
    {
        SqlIdentifier.ValidateParameterName(parameterName, nameof(parameterName));

        return GeneratedKeyRetrievalMode == SqlGeneratedKeyRetrieval.ResultSet
            ? null
            : new FakeDbParameter { ParameterName = parameterName, Direction = ParameterDirection.Output };
    }

    public override string BuildConnectionString(SqlConnectionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        BuiltConnectionSettings.Add(settings);
        return $"Fake;Host={settings.Host}";
    }

    public override DbConnection CreateConnection(string connectionString)
    {
        var connection = new FakeDbConnection(this, connectionString);
        OpenConnections.Add(connection);
        return connection;
    }

    public override void ConfigureConnection(DbConnection connection, SqlConnectionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ConfiguredConnectionSettings.Add(settings);
    }

    public override void ConfigureOpenedConnection(DbConnection connection, SqlConnectionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(settings);

        ConfiguredOpenConnectionSettings.Add(settings);
        ConnectionStatesWhenConfiguredOpen.Add(connection.State);
    }

    /// <summary>
    /// When set, how this dialect describes a failed connection, standing in for a driver (Oracle's) that
    /// hides the cause beneath a generic error.
    /// </summary>
    internal Func<DbException, string>? ConnectionFailureDescription { get; init; }

    public override string DescribeConnectionFailure(DbException exception) =>
        ConnectionFailureDescription?.Invoke(exception) ?? base.DescribeConnectionFailure(exception);

    /// <summary>
    /// The Microsoft SQL Server page shape, because this stand-in quotes and prefixes the way that
    /// dialect does. The real dialects' generation is asserted in their own tests; what matters here is
    /// that the Connector asks the provider for a page rather than writing SQL of its own.
    /// </summary>
    public override string BuildKeysetPageCommandText(SqlKeysetPageRequest request)
    {
        ValidateKeysetPageRequest(request);

        var select = $"SELECT TOP ({GetParameterPlaceholder(request.PageSizeParameterName)}) {BuildColumnList(request.SelectColumns)}";
        var from = $"FROM {BuildFromClause(request)}";
        var where = BuildKeysetWhereClause(request);
        var orderBy = BuildAnchorOrderByClause(request.AnchorColumns);

        return $"{select} {from}{where} {orderBy}";
    }

    /// <summary>
    /// The Microsoft SQL Server shape, or the Oracle one, according to which mechanism this stand-in is
    /// declaring. The real dialects' generation is asserted in their own tests; what matters here is
    /// that the Connector asks the provider for the statement rather than writing SQL of its own.
    /// </summary>
    public override string BuildInsertReturningGeneratedKeyCommandText(SqlInsertCommand command)
    {
        ValidateInsertReturningGeneratedKeyCommand(command);

        return GeneratedKeyRetrievalMode == SqlGeneratedKeyRetrieval.ResultSet
            ? $"INSERT INTO {QualifyObjectName(command.SchemaName, command.ObjectName)} " +
              $"({BuildInsertColumnList(command.Columns)}) " +
              $"OUTPUT INSERTED.{QuoteIdentifier(command.GeneratedKeyColumn!)} " +
              $"VALUES ({BuildInsertValueList(command.Columns)})"
            : $"INSERT INTO {QualifyObjectName(command.SchemaName, command.ObjectName)} " +
              $"({BuildInsertColumnList(command.Columns)}) " +
              $"VALUES ({BuildInsertValueList(command.Columns)}) " +
              $"RETURNING {QuoteIdentifier(command.GeneratedKeyColumn!)} INTO {GetParameterPlaceholder(command.GeneratedKeyParameterName!)}";
    }

    /// <summary>
    /// The value conversions of the dialect this stand-in is speaking, delegated to that dialect's own
    /// provider rather than reimplemented here. GUID byte order and the driver's own value types are
    /// the two things a database server genuinely differs on, and a stand-in that passed either through
    /// unchanged would let a test assert a round trip that no real driver performs.
    /// </summary>
    private static readonly SqlServerProvider SqlServerValues = new();

    private static readonly OracleProvider OracleValues = new();

    private ISqlProvider Values => DialectUnderTest == SqlDatabaseType.Oracle ? OracleValues : SqlServerValues;

    public override object? ConvertFromDriverValue(object? value) => Values.ConvertFromDriverValue(value);

    public override Guid ConvertToGuid(object value) => Values.ConvertToGuid(value);

    public override object ConvertFromGuid(Guid value) => Values.ConvertFromGuid(value);

    // Catalogue queries are the real providers' own SQL, which no stand-in database could answer. These
    // stand in for them as recognisable tokens, so a test can still assert that discovery asked the
    // dialect for its catalogue rather than inventing a query of its own.
    public override string TablesCommandText => "FAKE CATALOGUE: TABLES";

    public override string ViewsCommandText => "FAKE CATALOGUE: VIEWS";

    public override string ColumnsCommandText => "FAKE CATALOGUE: COLUMNS";

    public override string PrimaryKeyColumnsCommandText => "FAKE CATALOGUE: PRIMARY KEY COLUMNS";

    public override string ForeignKeyColumnsCommandText => "FAKE CATALOGUE: FOREIGN KEY COLUMNS";
}

/// <summary>
/// Materialises the JIM SQL Connector's declared settings the way JIM does when a Connected System is
/// created, so a test sees the same defaults an administrator would, and supplies values for them.
/// </summary>
internal static class SqlConnectorSettingValues
{
    internal static List<ConnectedSystemSettingValue> Create(SqlConnector connector)
    {
        return connector.GetSettings().Select(setting =>
        {
            var definitionSetting = new ConnectorDefinitionSetting
            {
                Name = setting.Name,
                Description = setting.Description,
                Category = setting.Category,
                Type = setting.Type,
                DefaultCheckboxValue = setting.DefaultCheckboxValue,
                DefaultStringValue = setting.DefaultStringValue,
                DefaultIntValue = setting.DefaultIntValue,
                DropDownValues = setting.DropDownValues,
                Required = setting.Required,
                RequiredGroup = setting.RequiredGroup,
                RequiredGroupCardinality = setting.RequiredGroupCardinality,
                RequiredWhenSetting = setting.RequiredWhenSetting,
                RequiredWhenValue = setting.RequiredWhenValue,
                RequiredWhenValues = setting.RequiredWhenValues
            };

            var settingValue = new ConnectedSystemSettingValue { Setting = definitionSetting };

            if (definitionSetting is { Type: ConnectedSystemSettingType.CheckBox, DefaultCheckboxValue: { } defaultCheckboxValue })
                settingValue.CheckboxValue = defaultCheckboxValue;

            if (definitionSetting.Type is ConnectedSystemSettingType.String or ConnectedSystemSettingType.DropDown or ConnectedSystemSettingType.File &&
                !string.IsNullOrEmpty(definitionSetting.DefaultStringValue))
                settingValue.StringValue = definitionSetting.DefaultStringValue;

            if (definitionSetting is { Type: ConnectedSystemSettingType.Integer, DefaultIntValue: { } defaultIntValue })
                settingValue.IntValue = defaultIntValue;

            return settingValue;
        }).ToList();
    }

    /// <summary>
    /// A complete, valid Microsoft SQL Server configuration.
    /// </summary>
    internal static List<ConnectedSystemSettingValue> CreateSqlServer(SqlConnector connector, bool encrypt = true)
    {
        var settingValues = Create(connector);
        SetString(settingValues, SqlConnectorConstants.SettingDatabaseType, SqlConnectorConstants.DatabaseTypeSqlServer);
        SetString(settingValues, SqlConnectorConstants.SettingHost, "db.example.com");
        SetString(settingValues, SqlConnectorConstants.SettingDatabaseName, "HR");
        SetString(settingValues, SqlConnectorConstants.SettingUsername, "jim_sync");
        SetEncrypted(settingValues, SqlConnectorConstants.SettingPassword, "sup3rs3cret");
        SetCheckbox(settingValues, SqlConnectorConstants.SettingSqlServerEncryptConnection, encrypt);
        SetString(settingValues, SqlConnectorConstants.SettingObjectTypes, SqlConnectorConstants.ObjectTypesExample);
        return settingValues;
    }

    /// <summary>
    /// A complete, valid Oracle Database configuration. A null encryption mode stands for an
    /// administrator who never answered the question at all.
    /// </summary>
    internal static List<ConnectedSystemSettingValue> CreateOracle(SqlConnector connector, string? encryptionMode)
    {
        var settingValues = Create(connector);
        SetString(settingValues, SqlConnectorConstants.SettingDatabaseType, SqlConnectorConstants.DatabaseTypeOracle);
        SetString(settingValues, SqlConnectorConstants.SettingHost, "hr.example.com");
        SetString(settingValues, SqlConnectorConstants.SettingOracleDatabaseIdentifiedBy, SqlConnectorConstants.OracleIdentifiedByServiceName);
        SetString(settingValues, SqlConnectorConstants.SettingOracleServiceName, "HRPDB");
        SetString(settingValues, SqlConnectorConstants.SettingUsername, "jim_sync");
        SetEncrypted(settingValues, SqlConnectorConstants.SettingPassword, "sup3rs3cret");
        SetString(settingValues, SqlConnectorConstants.SettingOracleEncryption, encryptionMode);
        SetString(settingValues, SqlConnectorConstants.SettingObjectTypes, SqlConnectorConstants.ObjectTypesExample);
        return settingValues;
    }

    internal static void SetString(List<ConnectedSystemSettingValue> settingValues, string name, string? value) =>
        Find(settingValues, name).StringValue = value;

    internal static void SetEncrypted(List<ConnectedSystemSettingValue> settingValues, string name, string? value) =>
        Find(settingValues, name).StringEncryptedValue = value;

    internal static void SetInt(List<ConnectedSystemSettingValue> settingValues, string name, int? value) =>
        Find(settingValues, name).IntValue = value;

    internal static void SetCheckbox(List<ConnectedSystemSettingValue> settingValues, string name, bool value) =>
        Find(settingValues, name).CheckboxValue = value;

    internal static ConnectedSystemSettingValue Find(List<ConnectedSystemSettingValue> settingValues, string name) =>
        settingValues.Single(sv => sv.Setting.Name == name);
}

/// <summary>
/// A column as a schema catalogue would report it.
/// </summary>
internal sealed record FakeCatalogueColumn(
    string Name,
    string DataTypeName,
    int? Precision = null,
    int? Scale = null,
    int? MaxLength = null,
    bool IsNullable = true,
    bool? CaseExact = null);

/// <summary>
/// A foreign key column as a schema catalogue would report it.
/// </summary>
internal sealed record FakeCatalogueForeignKey(
    string ConstraintName,
    string ColumnName,
    string? ReferencedSchema,
    string ReferencedTable,
    string ReferencedColumn);

/// <summary>
/// The tables, views, columns and foreign keys a <see cref="FakeSqlProvider"/> answers catalogue
/// queries from, plus the columns any administrator-supplied SELECT statement returns.
/// </summary>
internal sealed class FakeSqlCatalogue
{
    private readonly Dictionary<string, List<FakeCatalogueColumn>> _columns = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<FakeCatalogueForeignKey>> _foreignKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> _primaryKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<FakeCatalogueColumn>> _selectStatementColumns = new(StringComparer.Ordinal);

    internal List<(string? SchemaName, string ObjectName)> Tables { get; } = [];

    internal List<(string? SchemaName, string ObjectName)> Views { get; } = [];

    internal void AddTable(string? schemaName, string objectName, params FakeCatalogueColumn[] columns)
    {
        Tables.Add((schemaName, objectName));
        _columns[Key(schemaName, objectName)] = [.. columns];
    }

    internal void AddView(string? schemaName, string objectName, params FakeCatalogueColumn[] columns)
    {
        Views.Add((schemaName, objectName));
        _columns[Key(schemaName, objectName)] = [.. columns];
    }

    /// <summary>
    /// Declares a table's primary key, its columns in key order.
    /// </summary>
    internal void AddPrimaryKey(string? schemaName, string objectName, params string[] columnNames)
    {
        _primaryKeys[Key(schemaName, objectName)] = [.. columnNames];
    }

    internal IReadOnlyList<string> GetPrimaryKey(string? schemaName, string objectName) =>
        _primaryKeys.TryGetValue(Key(schemaName, objectName), out var columnNames) ? columnNames : [];

    internal void AddForeignKey(string? schemaName, string objectName, FakeCatalogueForeignKey foreignKey)
    {
        var key = Key(schemaName, objectName);
        if (!_foreignKeys.TryGetValue(key, out var foreignKeys))
            _foreignKeys[key] = foreignKeys = [];

        foreignKeys.Add(foreignKey);
    }

    /// <summary>
    /// Declares what an administrator-supplied SELECT statement returns. Keyed on the statement itself,
    /// because that is all discovery has to go on for a query with no catalogue entry.
    /// </summary>
    internal void AddSelectStatement(string statement, params FakeCatalogueColumn[] columns)
    {
        _selectStatementColumns[statement] = [.. columns];
    }

    internal IReadOnlyList<FakeCatalogueColumn> GetColumns(string? schemaName, string objectName) =>
        _columns.TryGetValue(Key(schemaName, objectName), out var columns) ? columns : [];

    internal IReadOnlyList<FakeCatalogueForeignKey> GetForeignKeys(string? schemaName, string objectName) =>
        _foreignKeys.TryGetValue(Key(schemaName, objectName), out var foreignKeys) ? foreignKeys : [];

    internal IReadOnlyList<FakeCatalogueColumn>? GetSelectStatementColumns(string statement) =>
        _selectStatementColumns.TryGetValue(statement, out var columns) ? columns : null;

    /// <summary>
    /// The rows a table or view holds, which is what an import reads. Kept separate from the catalogue
    /// entries above, because schema discovery and import ask this stand-in different questions.
    /// </summary>
    internal List<FakeSqlDataTable> DataTables { get; } = [];

    internal void AddRows(string? schemaName, string objectName, string[] columns, params object?[][] rows)
    {
        DataTables.Add(new FakeSqlDataTable(schemaName, objectName, columns, [.. rows]));
    }

    private static string Key(string? schemaName, string objectName) => $"{schemaName}.{objectName}";
}

/// <summary>
/// A numeric value as a driver hands it over, which for an exact numeric column is not necessarily as a
/// decimal. An ordinary value in a row stands for a driver that answers with whatever CLR type the value
/// already is; this stands for one that does not.
/// </summary>
/// <remarks>
/// <para>
/// ODP.NET chooses the CLR type a <c>NUMBER</c> column materialises as from the column's declared
/// precision and scale rather than from the value. Measured against Oracle Database Free 23ai with
/// Oracle.ManagedDataAccess.Core 23.26.300: scale 0 gives Int16, Int32, Int64 or Decimal by precision,
/// a precision of 7 or less with a scale gives Single, 8 to 15 gives Double, and 16 or more gives
/// Decimal. Microsoft.Data.SqlClient makes the same kind of distinction for <c>float</c> and
/// <c>real</c>.
/// </para>
/// <para>
/// <b>The values these tests use are wider than the bands ODP.NET currently applies Single and Double
/// at.</b> That is deliberate. Those bands happen to line up with what
/// <see cref="Convert.ToDecimal(object?, IFormatProvider?)"/> preserves (7 significant digits from a
/// Single, 15 from a Double), so no value a NUMBER(7,s) or NUMBER(15,s) column can hold was found to
/// read back wrongly. The alignment is an undocumented property of one driver version, not a guarantee
/// JIM has; what the Connector must do is read a Decimal-mapped column as a decimal whatever the driver
/// inferred, and that is what these values make observable.
/// </para>
/// </remarks>
internal sealed class FakeDriverNumber
{
    private readonly decimal? _exact;
    private readonly object? _inferred;
    private readonly Func<Exception>? _refusal;

    private FakeDriverNumber(decimal? exact, object? inferred, Type fieldType, Func<Exception>? refusal = null)
    {
        _exact = exact;
        _inferred = inferred;
        _refusal = refusal;
        FieldType = fieldType;
    }

    /// <summary>
    /// An exact numeric column the driver infers a Double for, as ODP.NET does for a NUMBER with a scale
    /// and a precision of 8 to 15.
    /// </summary>
    internal static FakeDriverNumber InferredAsADouble(decimal exact) => new(exact, (double)exact, typeof(double));

    /// <summary>
    /// An exact numeric column the driver infers a Single for, as ODP.NET does for a NUMBER with a scale
    /// and a precision of 7 or less.
    /// </summary>
    internal static FakeDriverNumber InferredAsASingle(decimal exact) => new(exact, (float)exact, typeof(float));

    /// <summary>
    /// A genuinely approximate binary column (Microsoft SQL Server's <c>float</c> and <c>real</c>,
    /// Oracle's <c>BINARY_FLOAT</c> and <c>BINARY_DOUBLE</c>). Both drivers refuse to hand one over as a
    /// decimal, because it is not one.
    /// </summary>
    internal static FakeDriverNumber Approximate(double value) =>
        new(null, value, typeof(double), () => new InvalidCastException("Specified cast is not valid."));

    /// <summary>
    /// An exact numeric column holding more significant digits than a CLR decimal has. The driver has
    /// already committed to the column as a decimal, so the refusal is about this value rather than about
    /// the accessor. ODP.NET raises an <see cref="InvalidCastException"/> for it and
    /// Microsoft.Data.SqlClient an <see cref="OverflowException"/>; both were observed against the live
    /// containers, and neither says which column or row it came from.
    /// </summary>
    internal static FakeDriverNumber BeyondDecimal(bool asOracleReportsIt) =>
        new(null, null, typeof(decimal), asOracleReportsIt
            ? () => new InvalidCastException("Specified cast is not valid.")
            : () => new OverflowException("Conversion overflows."));

    /// <summary>
    /// The CLR type <see cref="DbDataReader.GetFieldType"/> reports for the column.
    /// </summary>
    internal Type FieldType { get; }

    /// <summary>
    /// What this stand-in orders and matches on, which is the value rather than the driver's rendering
    /// of it.
    /// </summary>
    internal object? SortValue => _exact ?? _inferred;

    /// <summary>
    /// What <see cref="DbDataReader.GetValue"/> answers with: the driver's own rendering where it has
    /// one, and the refusal where the value is beyond anything it can render.
    /// </summary>
    internal object ReadValue() => _inferred ?? throw _refusal!();

    /// <summary>
    /// What <see cref="DbDataReader.GetDecimal"/> answers with: the value the column holds, or the
    /// driver's refusal where it will not hand this column over as a decimal at all.
    /// </summary>
    internal decimal ReadDecimal() => _exact ?? throw _refusal!();
}

/// <summary>
/// A value held in a Microsoft SQL Server legacy <c>datetime</c> column, together with the comparison
/// rules the server applies to one. An ordinary <see cref="DateTime"/> in a row stands for a column
/// whose values survive every conversion unchanged; this stands for the one that does not (#1451).
/// </summary>
/// <remarks>
/// <para>
/// datetime stores the time of day in 1/300-second ticks. Three renderings of one stored value
/// disagree, each measured against SQL Server 2022 with Microsoft.Data.SqlClient 7.1.0:
/// </para>
/// <list type="bullet">
/// <item>SqlClient hands it back rounded to the millisecond: one tick reads as .003, two as .007.</item>
/// <item>Compared with a datetime2 parameter, the server converts the column rather than the
/// parameter, and from compatibility level 130 exactly: one tick is .0033333, two are .0066667.</item>
/// <item>Compared with a parameter bound as datetime, the parameter is rounded onto the same grid and
/// the two meet exactly.</item>
/// </list>
/// <para>
/// So a value read out of the column and bound back as datetime2 is not equal to the row it came from,
/// which is the whole defect. How a parameter binds is asked of the real
/// <see cref="SqlServerProvider"/> rather than restated here, so the Connector's tests exercise the
/// dialect's actual rule end to end.
/// </para>
/// </remarks>
internal sealed class FakeSqlServerDateTime : IComparable
{
    private const double SqlTicksPerMillisecond = 0.3;

    private readonly DateTime _date;
    private readonly int _sqlTicks;

    private FakeSqlServerDateTime(DateTime date, int sqlTicks)
    {
        _date = date;
        _sqlTicks = sqlTicks;
    }

    /// <summary>
    /// A value as the column stores it: rounded onto the 1/300-second grid, the way both the server
    /// and SqlClient round a value into a datetime.
    /// </summary>
    internal static FakeSqlServerDateTime Stored(DateTime value)
    {
        var sqlTicks = (int)(value.TimeOfDay.Ticks / (double)TimeSpan.TicksPerMillisecond * SqlTicksPerMillisecond + 0.5);
        return new FakeSqlServerDateTime(value.Date, sqlTicks);
    }

    /// <summary>
    /// What a parameter compares as: on the grid where the real dialect binds it as datetime, and as
    /// the value itself (a datetime2) otherwise.
    /// </summary>
    internal static object? AsBound(FakeDbParameter parameter)
    {
        var value = parameter.Value == DBNull.Value ? null : parameter.Value;

        if (value is not DateTime dateTime)
            return value;

        var binding = (SqlParameter)new SqlServerProvider().CreateParameter(parameter.ParameterName, dateTime, parameter.ColumnType);
        return binding.SqlDbType == SqlDbType.DateTime ? Stored(dateTime) : dateTime;
    }

    /// <summary>
    /// What <see cref="DbDataReader.GetValue"/> answers with: SqlClient's rendering, rounded to the
    /// millisecond.
    /// </summary>
    internal DateTime ReadValue() =>
        DateTime.SpecifyKind(_date.AddMilliseconds((long)(_sqlTicks / SqlTicksPerMillisecond + 0.5)), DateTimeKind.Unspecified);

    /// <summary>
    /// What the server compares the column as against a datetime2 parameter: the exact conversion.
    /// </summary>
    private DateTime ExactValue => _date.AddTicks((long)Math.Round(_sqlTicks * (TimeSpan.TicksPerSecond / 300d), MidpointRounding.AwayFromZero));

    /// <summary>
    /// Compares a column value with another column value (on the grid), or with a parameter bound as
    /// datetime2 (by the exact conversion).
    /// </summary>
    internal int CompareTo(object? other) => other switch
    {
        FakeSqlServerDateTime stored => (_date, _sqlTicks).CompareTo((stored._date, stored._sqlTicks)),
        DateTime dateTime => ExactValue.CompareTo(dateTime),
        _ => throw new ArgumentException($"A datetime column cannot be compared with a {other?.GetType().Name ?? "null"}.", nameof(other))
    };

    int IComparable.CompareTo(object? obj) => CompareTo(obj);

    public override string ToString() => ReadValue().ToString("O", CultureInfo.InvariantCulture);
}

/// <summary>
/// A table or view holding rows, as an import reads it.
/// </summary>
internal sealed record FakeSqlDataTable(string? SchemaName, string ObjectName, string[] Columns, List<object?[]> Rows)
{
    internal int IndexOf(string columnName)
    {
        var ordinal = Array.FindIndex(Columns, column => string.Equals(column, columnName, StringComparison.OrdinalIgnoreCase));
        return ordinal >= 0 ? ordinal : throw new IndexOutOfRangeException(columnName);
    }
}

/// <summary>
/// The connection a <see cref="FakeSqlProvider"/> hands out. It opens, or fails the way a driver does.
/// </summary>
internal sealed class FakeDbConnection : DbConnection
{
    private readonly FakeSqlProvider _provider;
    private ConnectionState _state = ConnectionState.Closed;

    internal FakeDbConnection(FakeSqlProvider provider, string connectionString)
    {
        _provider = provider;
        ConnectionString = connectionString;
    }

    [AllowNull]
    public override string ConnectionString { get; set; }

    public override string Database => "fake";

    public override string DataSource => "fake";

    public override string ServerVersion => "1.0";

    public override ConnectionState State => _state;

    public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();

    public override void Close() => _state = ConnectionState.Closed;

    public override void Open()
    {
        // The settings this connection was built from are the ones most recently handed to the provider,
        // which is what lets a pinned certificate change the outcome.
        var pinned = _provider.BuiltConnectionSettings.LastOrDefault()?.PinnedTrustPath != null;

        if (_provider.SucceedsOnlyWithAPinnedCertificate && !pinned)
            throw _provider.OpenFailure ?? new FakeDbException("The server's certificate is not trusted.");

        if (!_provider.SucceedsOnlyWithAPinnedCertificate && _provider.OpenFailure != null)
            throw _provider.OpenFailure;

        _state = ConnectionState.Open;
    }

    /// <summary>
    /// Hands out a transaction that records what became of it, which is how an export test tells a
    /// committed object from a rolled-back one.
    /// </summary>
    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
    {
        var transaction = new FakeDbTransaction(this, isolationLevel);
        _provider.Transactions.Add(transaction);
        return transaction;
    }

    protected override DbCommand CreateDbCommand() => new FakeDbCommand(_provider);

    /// <summary>
    /// Stated explicitly, so that "was this connection released?" is answered by this double rather than
    /// by whatever the base class happens to do with Close on dispose.
    /// </summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
            Close();

        base.Dispose(disposing);
    }
}

/// <summary>
/// The command a <see cref="FakeSqlProvider"/> hands out. It records what it was asked to run and
/// answers with the provider's canned result.
/// </summary>
internal sealed class FakeDbCommand : DbCommand
{
    private readonly FakeSqlProvider _provider;

    internal FakeDbCommand(FakeSqlProvider provider)
    {
        _provider = provider;
    }

    [AllowNull]
    public override string CommandText { get; set; } = string.Empty;

    public override int CommandTimeout { get; set; }

    public override CommandType CommandType { get; set; }

    public override bool DesignTimeVisible { get; set; }

    public override UpdateRowSource UpdatedRowSource { get; set; }

    protected override DbConnection? DbConnection { get; set; }

    protected override DbParameterCollection DbParameterCollection { get; } = new FakeDbParameterCollection();

    protected override DbTransaction? DbTransaction { get; set; }

    public override void Cancel()
    {
    }

    public override int ExecuteNonQuery()
    {
        Record();

        // Oracle's mechanism: the generated key arrives in a bound output parameter rather than a
        // result set, so the stand-in database fills it in exactly where the driver would.
        var generatedKey = FindGeneratedKeyOutputParameter();
        if (generatedKey != null)
            generatedKey.Value = _provider.GeneratedKey;

        return AffectsNoRows ? 0 : 1;
    }

    /// <summary>
    /// Whether this stand-in database has been told that this statement matches nothing. A statement
    /// that affected no row is the one failure a driver never raises, which is exactly why the Connector
    /// has to read the count back.
    /// </summary>
    private bool AffectsNoRows =>
        _provider.AffectsNoRowsWhenCommandTextContains is { } marker && CommandText.Contains(marker, StringComparison.Ordinal);

    public override object? ExecuteScalar()
    {
        Record();

        // Microsoft SQL Server's mechanism: the insert returns the generated key as a single-row
        // result set, which ADO.NET reads with a scalar execute.
        if (CommandText.StartsWith("INSERT ", StringComparison.OrdinalIgnoreCase))
            return _provider.GeneratedKey;

        // Whether the column compares text without regard to case: one for yes, zero for no.
        if (CommandText == FakeSqlProvider.ColumnIgnoresCaseQuery)
            return _provider.CaseSensitiveCollation ? 0 : 1;

        var dataTable = ResolveDataTable();

        // A count over a source this stand-in holds rows for, honouring any watermark the command
        // restricted it to, so that a Delta Import's expected count is the one it actually reads.
        if (CommandText.StartsWith("SELECT COUNT", StringComparison.OrdinalIgnoreCase))
            return dataTable == null
                ? throw new FakeDbException($"This stand-in database has nothing to count for: {CommandText}")
                : FilterByChangeColumn(dataTable, dataTable.Rows).Count;

        return _provider.ConnectivityTestResult;
    }

    /// <summary>
    /// Records what this command was asked to run, with the values bound to it and the transaction it
    /// was enlisted in, and fails where the stand-in database has been told to stop answering.
    /// </summary>
    private void Record()
    {
        _provider.ExecutedCommandTexts.Add(CommandText);

        var bound = Enumerable.Range(0, DbParameterCollection.Count)
            .Select(index => (FakeDbParameter)DbParameterCollection[index])
            .ToList();

        var parameters = bound.ToDictionary(parameter => parameter.ParameterName, parameter => parameter.Value == DBNull.Value ? null : parameter.Value, StringComparer.OrdinalIgnoreCase);
        var columnTypes = bound.ToDictionary(parameter => parameter.ParameterName, parameter => parameter.ColumnType, StringComparer.OrdinalIgnoreCase);

        _provider.ExecutedCommands.Add(new FakeExecutedCommand(CommandText, parameters, Transaction as FakeDbTransaction, columnTypes));
        _provider.BeforeExecute?.Invoke(CommandText);

        if (_provider.FailWhenCommandTextContains is { } failureMarker && CommandText.Contains(failureMarker, StringComparison.Ordinal))
            throw _provider.FailureDetail is { } detail
                ? new PostgresException(detail.Message, "ERROR", "ERROR", detail.SqlState)
                : new FakeDbException($"The stand-in database refused: {CommandText}");

        if (_provider.FailAfterCommandCount is { } limit && _provider.ExecutedCommandTexts.Count > limit)
            throw new FakeDbException("The connection to the stand-in database was lost.");
    }

    /// <summary>
    /// The output parameter a generated key comes back through, or null where this command has none.
    /// </summary>
    private DbParameter? FindGeneratedKeyOutputParameter()
    {
        return Enumerable.Range(0, DbParameterCollection.Count)
            .Select(index => DbParameterCollection[index])
            .FirstOrDefault(parameter => parameter.Direction == ParameterDirection.Output);
    }

    public override void Prepare()
    {
    }

    protected override DbParameter CreateDbParameter() => new FakeDbParameter();

    /// <summary>
    /// Answers a schema-catalogue query, or an administrator-supplied SELECT statement, from the
    /// provider's stand-in catalogue. Which query it is, is decided by matching the command text against
    /// the dialect's own catalogue command texts, which is exactly the coupling under test: discovery
    /// must ask the provider rather than write SQL of its own.
    /// </summary>
    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
    {
        Record();
        var catalogue = _provider.Catalogue;

        if (CommandText == _provider.TablesCommandText)
            return FakeDbDataReader.ForObjects(catalogue.Tables);

        if (CommandText == _provider.ViewsCommandText)
            return FakeDbDataReader.ForObjects(catalogue.Views);

        if (CommandText == _provider.ColumnsCommandText)
            return FakeDbDataReader.ForColumns(catalogue.GetColumns(GetBoundValue(SqlCatalogueParameters.SchemaName), GetBoundValue(SqlCatalogueParameters.ObjectName)!));

        if (CommandText == _provider.ForeignKeyColumnsCommandText)
            return FakeDbDataReader.ForForeignKeys(catalogue.GetForeignKeys(GetBoundValue(SqlCatalogueParameters.SchemaName), GetBoundValue(SqlCatalogueParameters.ObjectName)!));

        if (CommandText == _provider.PrimaryKeyColumnsCommandText)
            return FakeDbDataReader.ForPrimaryKey(catalogue.GetPrimaryKey(GetBoundValue(SqlCatalogueParameters.SchemaName), GetBoundValue(SqlCatalogueParameters.ObjectName)!));

        var selectStatementColumns = catalogue.GetSelectStatementColumns(CommandText);
        if (selectStatementColumns != null)
        {
            // A statement with no catalogue entry is read for its shape alone, so it must never be asked
            // for rows.
            Assert.That(behavior.HasFlag(CommandBehavior.SchemaOnly), Is.True,
                "An administrator-supplied SELECT statement is executed only to learn its columns, so it must be run schema-only.");

            return FakeDbDataReader.ForStatementShape(selectStatementColumns);
        }

        var dataTable = ResolveDataTable();

        // The highest value a column holds, which is where a Delta Import's watermark comes from.
        var maxColumn = MaxColumnPattern.Match(CommandText);
        if (maxColumn.Success)
        {
            if (dataTable == null)
                throw new FakeDbException($"This stand-in database has nothing to read a maximum from for: {CommandText}");

            var ordinal = dataTable.IndexOf(maxColumn.Groups["column"].Value);
            var highest = dataTable.Rows.Count == 0 ? null : dataTable.Rows.Max(row => row[ordinal]);

            return FakeDbDataReader.ForRows([maxColumn.Groups["column"].Value], [[highest]]);
        }

        if (dataTable != null)
        {
            var membership = MembershipPredicatePattern.Match(CommandText);
            return membership.Success ? ReadMatchingValues(dataTable, membership) : ReadRows(dataTable);
        }

        throw new FakeDbException($"This stand-in database has nothing to answer with for: {CommandText}");
    }

    private string? GetBoundValue(string parameterName)
    {
        var index = DbParameterCollection.IndexOf(parameterName);
        return index < 0 ? null : DbParameterCollection[index].Value as string;
    }

    #region Reading rows

    /// <summary>
    /// Which source this command reads, found by matching the dialect's own qualified name against the
    /// command text. The source a statement returns rows from is the one its first FROM names: a
    /// Watermark Column page names its related tables further on, inside correlated subqueries, and
    /// those decide which parents are returned rather than what is returned.
    /// </summary>
    private FakeSqlDataTable? ResolveDataTable()
    {
        FakeSqlDataTable? match = null;
        var matchedIndex = int.MaxValue;

        foreach (var dataTable in _provider.Catalogue.DataTables)
        {
            // Matched with its FROM, so EMPLOYEE_PHONES is never mistaken for EMPLOYEES and neither is
            // taken from a subquery that merely mentions it.
            var index = CommandText.IndexOf($"FROM {_provider.QualifyObjectName(dataTable.SchemaName, dataTable.ObjectName)}", StringComparison.Ordinal);

            if (index >= 0 && index < matchedIndex)
            {
                match = dataTable;
                matchedIndex = index;
            }
        }

        return match;
    }

    /// <summary>
    /// Finds the table a related-table existence test reads, by the qualified name the command text
    /// gave it.
    /// </summary>
    private FakeSqlDataTable ResolveRelatedDataTable(string qualifiedName)
    {
        return _provider.Catalogue.DataTables.FirstOrDefault(dataTable =>
                   string.Equals(_provider.QualifyObjectName(dataTable.SchemaName, dataTable.ObjectName), qualifiedName, StringComparison.Ordinal))
               ?? throw new FakeDbException($"This stand-in database holds no related table called {qualifiedName}.");
    }

    /// <summary>
    /// Answers a keyset page or a related-table gather from the rows this stand-in holds.
    /// </summary>
    /// <remarks>
    /// Deliberately the smallest interpreter that can answer both: it reads the ordering and the join
    /// columns out of the generated command text, and takes every value from a bound parameter. What it
    /// therefore proves is what these tests are about, that the Connector ordered by the anchor, bound
    /// the previous page's boundary, and keyed the gather on the page's anchors. Whether the predicate
    /// SQL itself is correct is a question for the providers' own tests, against a real dialect.
    /// </remarks>
    private DbDataReader ReadRows(FakeSqlDataTable dataTable)
    {
        var orderByColumns = ParseOrderByColumns();
        return orderByColumns.Count > 0 ? ReadPage(dataTable, orderByColumns) : ReadRelatedRows(dataTable);
    }

    /// <summary>
    /// Answers a uniqueness probe (#1941): the distinct values of one column that equal any bound value, compared
    /// the way the stand-in's collation compares text, ignoring trailing spaces as Microsoft SQL Server compares text.
    /// </summary>
    private DbDataReader ReadMatchingValues(FakeSqlDataTable dataTable, Match membership)
    {
        var column = membership.Groups["column"].Value;
        var ordinal = dataTable.IndexOf(column);
        var bound = membership.Groups["parameter"].Captures.Select(capture => BoundValue(capture.Value)).OfType<string>().ToList();

        // Lower-cased on both sides compares without regard to case whatever the collation.
        var comparer = _provider.CaseSensitiveCollation && !membership.Groups["lower"].Success ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

        var matching = dataTable.Rows
            .Select(row => row[ordinal])
            .OfType<string>()
            .Where(value => bound.Any(candidate => comparer.Equals(value.TrimEnd(' '), candidate.TrimEnd(' '))))
            .Distinct(StringComparer.Ordinal)
            .Select(value => new object?[] { value });

        return FakeDbDataReader.ForRows([column], matching);
    }

    private DbDataReader ReadPage(FakeSqlDataTable dataTable, IReadOnlyList<string> anchorColumns)
    {
        var anchorOrdinals = anchorColumns.Select(dataTable.IndexOf).ToArray();
        var lastAnchor = BoundValuesWithPrefix(SqlConnectorImport.AnchorParameterPrefix);

        var rows = FilterByChangeColumn(dataTable, dataTable.Rows)
            .Where(row => lastAnchor.Count == 0 || CompareAnchors(row, anchorOrdinals, lastAnchor) > 0)
            .ToList();

        rows.Sort((left, right) => CompareRows(left, right, anchorOrdinals));

        var pageSizeIndex = DbParameterCollection.IndexOf(SqlConnectorImport.PageSizeParameterName);
        Assert.That(pageSizeIndex, Is.GreaterThanOrEqualTo(0), "A page must be limited by a bound page size, never by reading everything and discarding.");
        var pageSize = Convert.ToInt32(DbParameterCollection[pageSizeIndex].Value, CultureInfo.InvariantCulture);

        return FakeDbDataReader.ForRows(dataTable.Columns, rows.Take(pageSize));
    }

    private DbDataReader ReadRelatedRows(FakeSqlDataTable dataTable)
    {
        // Each bound join parameter is named for the page row and the anchor column it carries, so the
        // tuples the Connector asked for can be reconstructed exactly.
        var joinColumns = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match match in JoinPredicatePattern.Matches(CommandText))
            joinColumns[match.Groups["parameter"].Value] = match.Groups["column"].Value;

        Assert.That(joinColumns, Is.Not.Empty, "A related table must be gathered against the page's anchors, never read whole.");

        // One tuple of (column ordinal, bound value) per anchor the page asked about, in column order.
        var anchorTuples = joinColumns
            .GroupBy(join => join.Key[..join.Key.LastIndexOf('_')])
            .Select(group => group
                .OrderBy(join => join.Key, StringComparer.Ordinal)
                .Select(join => (Ordinal: dataTable.IndexOf(join.Value), Value: BoundValue(join.Key)))
                .ToList())
            .ToList();

        // A row satisfying several of the OR'd predicates is still one row, as it is from a real database.
        var wanted = dataTable.Rows
            .Where(row => anchorTuples.Any(tuple => tuple.All(part => JoinMatches(row[part.Ordinal], part.Value))))
            .ToList();

        return FakeDbDataReader.ForRows(dataTable.Columns, wanted);
    }

    /// <summary>
    /// Whether a join or anchor predicate holds, comparing text the way the stand-in's collation does: without regard
    /// to case unless it is case-sensitive.
    /// </summary>
    private bool JoinMatches(object? rowValue, object? boundValue) =>
        rowValue is string rowText && boundValue is string boundText
            ? string.Equals(rowText, boundText, _provider.CaseSensitiveCollation ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)
            : CompareValues(rowValue, boundValue) == 0;

    /// <summary>
    /// The columns the command orders by, which for a keyset page are exactly its anchor columns.
    /// </summary>
    private List<string> ParseOrderByColumns()
    {
        var index = CommandText.IndexOf("ORDER BY ", StringComparison.Ordinal);
        if (index < 0)
            return [];

        return [.. CommandText[(index + "ORDER BY ".Length)..]
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(column => column.Trim('[', ']'))];
    }

    private List<object?> BoundValuesWithPrefix(string prefix)
    {
        return [.. Enumerable.Range(0, DbParameterCollection.Count)
            .Select(index => DbParameterCollection[index])
            .Where(parameter => parameter.ParameterName.StartsWith(prefix, StringComparison.Ordinal))
            .OrderBy(parameter => parameter.ParameterName, StringComparer.Ordinal)
            .Select(parameter => FakeSqlServerDateTime.AsBound((FakeDbParameter)parameter))];
    }

    /// <summary>
    /// A bound value as the database compares it, which for a date and time depends on the type the
    /// dialect bound it as; see <see cref="FakeSqlServerDateTime"/>.
    /// </summary>
    private object? BoundValue(string parameterName)
    {
        var index = DbParameterCollection.IndexOf(parameterName);
        return index < 0 ? null : FakeSqlServerDateTime.AsBound((FakeDbParameter)DbParameterCollection[index]);
    }

    private static int CompareAnchors(object?[] row, int[] anchorOrdinals, IReadOnlyList<object?> lastAnchor)
    {
        for (var index = 0; index < anchorOrdinals.Length; index++)
        {
            var comparison = CompareValues(row[anchorOrdinals[index]], lastAnchor[index]);
            if (comparison != 0)
                return comparison;
        }

        return 0;
    }

    private static int CompareRows(object?[] left, object?[] right, int[] anchorOrdinals)
    {
        // The first anchor column that differs decides the order; all equal means the rows tie.
        return anchorOrdinals
            .Select(ordinal => CompareValues(left[ordinal], right[ordinal]))
            .FirstOrDefault(comparison => comparison != 0);
    }

    private static int CompareValues(object? leftValue, object? rightValue)
    {
        // A database orders and matches on the value it holds, not on the CLR type its driver happens to
        // render that value as, so a value declared in driver-shaped form is compared on what it holds.
        var left = leftValue is FakeDriverNumber leftNumber ? leftNumber.SortValue : leftValue;
        var right = rightValue is FakeDriverNumber rightNumber ? rightNumber.SortValue : rightValue;

        if (left == null || right == null)
            return left == null && right == null ? 0 : left == null ? -1 : 1;

        // A legacy datetime column compares by SQL Server's rules, which depend on what it meets.
        if (left is FakeSqlServerDateTime leftStored)
            return leftStored.CompareTo(right);

        if (right is FakeSqlServerDateTime rightStored)
            return -rightStored.CompareTo(left);

        // A numeric anchor read back out of a pagination token need not return as the CLR type the row
        // holds (an int column's boundary parses back as an int, a decimal one as a decimal), so numbers
        // are compared numerically rather than by type.
        if (IsNumeric(left) && IsNumeric(right))
            return Convert.ToDecimal(left, CultureInfo.InvariantCulture).CompareTo(Convert.ToDecimal(right, CultureInfo.InvariantCulture));

        // A binary anchor (an Oracle RAW(16) key is the one that matters) orders by its bytes, as both
        // dialects do. No byte array implements IComparable, so the default comparer would throw.
        if (left is byte[] leftBytes && right is byte[] rightBytes)
            return leftBytes.AsSpan().SequenceCompareTo(rightBytes);

        return Comparer<object>.Default.Compare(left, right);
    }

    private static bool IsNumeric(object value)
    {
        return Type.GetTypeCode(value.GetType()) is TypeCode.Byte or TypeCode.SByte or TypeCode.Int16 or TypeCode.UInt16
            or TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Int64 or TypeCode.UInt64
            or TypeCode.Single or TypeCode.Double or TypeCode.Decimal;
    }

    /// <summary>
    /// Applies the watermark a Delta Import restricted its read to, so that a test can tell a command
    /// that asked for changes from one that read everything. A row qualifies on its own watermark or on
    /// any of the related-table existence tests the command carries, which is exactly the OR the
    /// Connector asked the database for.
    /// </summary>
    private List<object?[]> FilterByChangeColumn(FakeSqlDataTable dataTable, IEnumerable<object?[]> rows)
    {
        var changePredicate = ChangePredicatePattern.Match(CommandText);
        if (!changePredicate.Success)
            return [.. rows];

        var ordinal = dataTable.IndexOf(changePredicate.Groups["column"].Value);
        var watermark = BoundValue(SqlConnectorImport.WatermarkParameterName);
        var relatedChanges = ParseRelatedChangePredicates();

        return [.. rows.Where(row =>
            CompareValues(row[ordinal], watermark) > 0 ||
            relatedChanges.Any(relatedChange => HasChangedRelatedRow(dataTable, row, relatedChange)))];
    }

    /// <summary>
    /// The related-table existence tests a Watermark Column page carries, read back out of the command
    /// text it generated: which table, how it correlates to the parent, and which watermark (if any) its
    /// rows are compared against.
    /// </summary>
    private List<FakeRelatedChangePredicate> ParseRelatedChangePredicates()
    {
        var predicates = new Dictionary<string, FakeRelatedChangePredicate>(StringComparer.Ordinal);

        foreach (Match match in RelatedSourcePattern.Matches(CommandText))
            predicates[match.Groups["alias"].Value] = new FakeRelatedChangePredicate(match.Groups["source"].Value);

        foreach (Match match in RelatedCorrelationPattern.Matches(CommandText))
            predicates[match.Groups["alias"].Value].Correlations.Add((match.Groups["related"].Value, match.Groups["parent"].Value));

        foreach (Match match in RelatedWatermarkPattern.Matches(CommandText))
        {
            var predicate = predicates[match.Groups["alias"].Value];
            predicate.WatermarkColumn = match.Groups["column"].Value;
            predicate.Watermark = BoundValue(match.Groups["parameter"].Value);
        }

        return [.. predicates.Values];
    }

    /// <summary>
    /// Whether a related table holds a row belonging to this parent that has changed beyond the
    /// watermark bound for it. A predicate carrying no watermark is satisfied by the row existing at
    /// all, which is what JIM asks for where it holds no watermark for that related table yet.
    /// </summary>
    private bool HasChangedRelatedRow(FakeSqlDataTable parentTable, object?[] parentRow, FakeRelatedChangePredicate predicate)
    {
        var relatedTable = ResolveRelatedDataTable(predicate.Source);

        Assert.That(predicate.Correlations, Is.Not.Empty,
            "A related table must be correlated to the parent it belongs to, or it would select every object whenever anything changed in it.");

        return relatedTable.Rows.Any(relatedRow =>
            predicate.Correlations.All(correlation =>
                CompareValues(relatedRow[relatedTable.IndexOf(correlation.RelatedColumn)], parentRow[parentTable.IndexOf(correlation.ParentColumn)]) == 0) &&
            (predicate.WatermarkColumn == null || CompareValues(relatedRow[relatedTable.IndexOf(predicate.WatermarkColumn)], predicate.Watermark) > 0));
    }

    private static readonly Regex MembershipPredicatePattern = new(
        @"^SELECT DISTINCT \[(?<column>[^\]]+)\] FROM .+ WHERE (?:(?<lower>LOWER\(\[\k<column>\]\))|\[\k<column>\]) IN \((?:(?:LOWER\()?@(?<parameter>\w+)\)?(?:, )?)+\)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Singleline);

    private static readonly Regex JoinPredicatePattern = new(
        @"\[(?<column>[^\]]+)\]\s*=\s*@(?<parameter>" + SqlConnectorImport.JoinParameterPrefix + @"\d+_\d+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ChangePredicatePattern = new(
        @"\[(?<column>[^\]]+)\]\s*>\s*@" + SqlConnectorImport.WatermarkParameterName + @"(?!\d)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex RelatedSourcePattern = new(
        @"FROM (?<source>\[[^\]]+\](?:\.\[[^\]]+\])?) \[(?<alias>" + SqlRelatedChangeSource.AliasPrefix + @"\d+)\]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex RelatedCorrelationPattern = new(
        @"\[(?<alias>" + SqlRelatedChangeSource.AliasPrefix + @"\d+)\]\.\[(?<related>[^\]]+)\] = \[" + SqlKeysetPageRequest.SourceAlias + @"\]\.\[(?<parent>[^\]]+)\]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex RelatedWatermarkPattern = new(
        @"\[(?<alias>" + SqlRelatedChangeSource.AliasPrefix + @"\d+)\]\.\[(?<column>[^\]]+)\] > @(?<parameter>\w+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex MaxColumnPattern = new(
        @"^SELECT MAX\(\[(?<column>[^\]]+)\]\)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    #endregion
}

/// <summary>
/// One related-table existence test, as a <see cref="FakeDbCommand"/> reads it back out of the command
/// text it was given.
/// </summary>
internal sealed class FakeRelatedChangePredicate
{
    internal FakeRelatedChangePredicate(string source)
    {
        Source = source;
    }

    /// <summary>
    /// The related table's qualified name, exactly as the dialect rendered it.
    /// </summary>
    internal string Source { get; }

    /// <summary>
    /// How a related row is matched to its parent: the related table's column, and the parent's.
    /// </summary>
    internal List<(string RelatedColumn, string ParentColumn)> Correlations { get; } = [];

    /// <summary>
    /// The related table's own watermark column, or null where the test is existence alone.
    /// </summary>
    internal string? WatermarkColumn { get; set; }

    internal object? Watermark { get; set; }
}

/// <summary>
/// One statement a <see cref="FakeDbCommand"/> was asked to run, with the values bound to it and the
/// transaction it was enlisted in.
/// </summary>
/// <param name="CommandText">The statement, exactly as the Connector generated it.</param>
/// <param name="Parameters">The bound values, by parameter name. A value that reached the database any other way is a value interpolated into the statement.</param>
/// <param name="Transaction">The transaction the statement ran in, or null where it ran outside one.</param>
/// <param name="ColumnTypes">The column type the Connector said each bound value meets, by parameter name; null where it said nothing.</param>
internal sealed record FakeExecutedCommand(
    string CommandText,
    IReadOnlyDictionary<string, object?> Parameters,
    FakeDbTransaction? Transaction,
    IReadOnlyDictionary<string, SqlColumnType?> ColumnTypes);

/// <summary>
/// A transaction that records what became of it, so an export test can tell a committed object from a
/// rolled-back one without a database server.
/// </summary>
internal sealed class FakeDbTransaction : DbTransaction
{
    private readonly DbConnection _connection;

    internal FakeDbTransaction(DbConnection connection, IsolationLevel isolationLevel)
    {
        _connection = connection;
        IsolationLevel = isolationLevel;
    }

    internal bool Committed { get; private set; }

    internal bool RolledBack { get; private set; }

    public override IsolationLevel IsolationLevel { get; }

    protected override DbConnection DbConnection => _connection;

    public override void Commit() => Committed = true;

    public override void Rollback() => RolledBack = true;
}

/// <summary>
/// The parameter collection a <see cref="FakeDbCommand"/> carries, which supports lookup by name so a
/// catalogue query's bound schema and object names can be read back.
/// </summary>
internal sealed class FakeDbParameterCollection : DbParameterCollection
{
    private readonly List<DbParameter> _parameters = [];

    public override int Count => _parameters.Count;

    public override object SyncRoot { get; } = new();

    public override int Add(object value)
    {
        _parameters.Add((DbParameter)value);
        return _parameters.Count - 1;
    }

    public override void AddRange(Array values) => throw new NotSupportedException();

    public override void Clear() => _parameters.Clear();

    public override bool Contains(object value) => _parameters.Contains(value);

    public override bool Contains(string value) => IndexOf(value) >= 0;

    public override void CopyTo(Array array, int index) => throw new NotSupportedException();

    public override System.Collections.IEnumerator GetEnumerator() => _parameters.GetEnumerator();

    public override int IndexOf(object value) => _parameters.IndexOf((DbParameter)value);

    public override int IndexOf(string parameterName) =>
        _parameters.FindIndex(parameter => string.Equals(parameter.ParameterName, parameterName, StringComparison.OrdinalIgnoreCase));

    public override void Insert(int index, object value) => _parameters.Insert(index, (DbParameter)value);

    public override void Remove(object value) => _parameters.Remove((DbParameter)value);

    public override void RemoveAt(int index) => _parameters.RemoveAt(index);

    public override void RemoveAt(string parameterName) => _parameters.RemoveAt(IndexOf(parameterName));

    protected override DbParameter GetParameter(int index) => _parameters[index];

    protected override DbParameter GetParameter(string parameterName) => _parameters[IndexOf(parameterName)];

    protected override void SetParameter(int index, DbParameter value) => _parameters[index] = value;

    protected override void SetParameter(string parameterName, DbParameter value) => _parameters[IndexOf(parameterName)] = value;
}

/// <summary>
/// A bound parameter. Values only ever arrive here, never in command text, which is the contract the
/// catalogue queries are asserted against.
/// </summary>
internal sealed class FakeDbParameter : DbParameter
{
    public override DbType DbType { get; set; }

    public override ParameterDirection Direction { get; set; } = ParameterDirection.Input;

    public override bool IsNullable { get; set; } = true;

    [AllowNull]
    public override string ParameterName { get; set; } = string.Empty;

    public override int Size { get; set; }

    [AllowNull]
    public override string SourceColumn { get; set; } = string.Empty;

    public override bool SourceColumnNullMapping { get; set; }

    public override object? Value { get; set; }

    /// <summary>
    /// The declared type of the column the Connector said this value meets, or null where it said
    /// nothing. What a real dialect would bind the value as follows from it; see
    /// <see cref="FakeSqlServerDateTime"/>.
    /// </summary>
    internal SqlColumnType? ColumnType { get; init; }

    public override void ResetDbType()
    {
    }
}

/// <summary>
/// A result set of rows in memory, shaped like the one a schema catalogue would return. It also reports
/// its column schema, which is how the shape of an administrator-supplied SELECT statement is read.
/// </summary>
internal sealed class FakeDbDataReader : DbDataReader, IDbColumnSchemaGenerator
{
    private readonly string[] _columnNames;
    private readonly List<object?[]> _rows;
    private readonly List<DbColumn> _columnSchema;
    private int _rowIndex = -1;

    private FakeDbDataReader(string[] columnNames, List<object?[]> rows, List<DbColumn>? columnSchema = null)
    {
        _columnNames = columnNames;
        _rows = rows;
        _columnSchema = columnSchema ?? [];
    }

    internal static FakeDbDataReader Empty() => new([], []);

    internal static FakeDbDataReader ForObjects(IEnumerable<(string? SchemaName, string ObjectName)> objects)
    {
        return new FakeDbDataReader(
            [SqlCatalogueColumns.SchemaName, SqlCatalogueColumns.ObjectName],
            objects.Select(o => new object?[] { o.SchemaName, o.ObjectName }).ToList());
    }

    internal static FakeDbDataReader ForColumns(IEnumerable<FakeCatalogueColumn> columns)
    {
        var ordinal = 0;
        return new FakeDbDataReader(
        [
            SqlCatalogueColumns.ColumnName,
            SqlCatalogueColumns.DataTypeName,
            SqlCatalogueColumns.MaxLength,
            SqlCatalogueColumns.NumericPrecision,
            SqlCatalogueColumns.NumericScale,
            SqlCatalogueColumns.IsNullable,
            SqlCatalogueColumns.OrdinalPosition,
            SqlCatalogueColumns.CaseExact
        ],
            columns.Select(column => new object?[]
            {
                column.Name,
                column.DataTypeName,
                column.MaxLength,
                column.Precision,
                column.Scale,
                column.IsNullable ? "YES" : "NO",
                ++ordinal,
                column.CaseExact switch { true => "YES", false => "NO", null => null }
            }).ToList());
    }

    internal static FakeDbDataReader ForPrimaryKey(IEnumerable<string> columnNames)
    {
        var ordinal = 0;
        return new FakeDbDataReader(
            [SqlCatalogueColumns.ColumnName, SqlCatalogueColumns.OrdinalPosition, SqlCatalogueColumns.ConstraintName],
            columnNames.Select(columnName => new object?[] { columnName, ++ordinal, "PK" }).ToList());
    }

    internal static FakeDbDataReader ForForeignKeys(IEnumerable<FakeCatalogueForeignKey> foreignKeys)
    {
        var ordinal = 0;
        return new FakeDbDataReader(
        [
            SqlCatalogueColumns.ConstraintName,
            SqlCatalogueColumns.ColumnName,
            SqlCatalogueColumns.ReferencedSchema,
            SqlCatalogueColumns.ReferencedTable,
            SqlCatalogueColumns.ReferencedColumn,
            SqlCatalogueColumns.OrdinalPosition
        ],
            foreignKeys.Select(foreignKey => new object?[]
            {
                foreignKey.ConstraintName,
                foreignKey.ColumnName,
                foreignKey.ReferencedSchema,
                foreignKey.ReferencedTable,
                foreignKey.ReferencedColumn,
                ++ordinal
            }).ToList());
    }

    /// <summary>
    /// A result set of table rows, as an import reads one.
    /// </summary>
    internal static FakeDbDataReader ForRows(string[] columnNames, IEnumerable<object?[]> rows) => new(columnNames, [.. rows]);

    internal static FakeDbDataReader ForStatementShape(IEnumerable<FakeCatalogueColumn> columns)
    {
        var columnSchema = columns.Select(column => (DbColumn)new FakeDbColumn(column)).ToList();
        return new FakeDbDataReader(columnSchema.Select(column => column.ColumnName).ToArray(), [], columnSchema);
    }

    public ReadOnlyCollection<DbColumn> GetColumnSchema() => new(_columnSchema);

    public override int FieldCount => _columnNames.Length;

    public override bool HasRows => _rows.Count > 0;

    public override bool IsClosed => false;

    public override int Depth => 0;

    public override int RecordsAffected => -1;

    public override object this[int ordinal] => GetValue(ordinal);

    public override object this[string name] => GetValue(GetOrdinal(name));

    public override bool Read() => ++_rowIndex < _rows.Count;

    public override Task<bool> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(Read());

    public override bool NextResult() => false;

    public override int GetOrdinal(string name)
    {
        var ordinal = Array.FindIndex(_columnNames, columnName => string.Equals(columnName, name, StringComparison.OrdinalIgnoreCase));
        return ordinal >= 0 ? ordinal : throw new IndexOutOfRangeException(name);
    }

    public override string GetName(int ordinal) => _columnNames[ordinal];

    public override object GetValue(int ordinal) => Cell(ordinal) switch
    {
        null => DBNull.Value,
        FakeDriverNumber number => number.ReadValue(),
        FakeSqlServerDateTime stored => stored.ReadValue(),
        var value => value
    };

    public override bool IsDBNull(int ordinal) => Cell(ordinal) == null;

    /// <summary>
    /// The value this row holds for a column, before any driver rendering is applied to it.
    /// </summary>
    private object? Cell(int ordinal) => _rows[_rowIndex][ordinal];

    public override string GetString(int ordinal) => (string)GetValue(ordinal);

    public override int GetInt32(int ordinal) => Convert.ToInt32(GetValue(ordinal), System.Globalization.CultureInfo.InvariantCulture);

    public override long GetInt64(int ordinal) => Convert.ToInt64(GetValue(ordinal), System.Globalization.CultureInfo.InvariantCulture);

    public override bool GetBoolean(int ordinal) => Convert.ToBoolean(GetValue(ordinal), System.Globalization.CultureInfo.InvariantCulture);

    public override byte GetByte(int ordinal) => Convert.ToByte(GetValue(ordinal), System.Globalization.CultureInfo.InvariantCulture);

    public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();

    public override char GetChar(int ordinal) => Convert.ToChar(GetValue(ordinal), System.Globalization.CultureInfo.InvariantCulture);

    public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();

    public override string GetDataTypeName(int ordinal) => GetFieldType(ordinal).Name;

    public override DateTime GetDateTime(int ordinal) => Convert.ToDateTime(GetValue(ordinal), System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Faithful to both real drivers rather than obliging: a column the driver does not materialise as a
    /// decimal is refused rather than converted, which is what makes the Connector's fall back to the
    /// driver's own value for an approximate binary column worth testing at all.
    /// </summary>
    public override decimal GetDecimal(int ordinal) => Cell(ordinal) switch
    {
        FakeDriverNumber number => number.ReadDecimal(),
        decimal value => value,
        var value => throw new InvalidCastException($"Unable to cast object of type '{value?.GetType().Name}' to type 'System.Decimal'.")
    };

    public override double GetDouble(int ordinal) => Convert.ToDouble(GetValue(ordinal), System.Globalization.CultureInfo.InvariantCulture);

    public override Type GetFieldType(int ordinal) => Cell(ordinal) switch
    {
        FakeDriverNumber number => number.FieldType,
        FakeSqlServerDateTime => typeof(DateTime),
        null => typeof(DBNull),
        var value => value.GetType()
    };

    public override float GetFloat(int ordinal) => Convert.ToSingle(GetValue(ordinal), System.Globalization.CultureInfo.InvariantCulture);

    public override Guid GetGuid(int ordinal) => (Guid)GetValue(ordinal);

    public override short GetInt16(int ordinal) => Convert.ToInt16(GetValue(ordinal), System.Globalization.CultureInfo.InvariantCulture);

    public override int GetValues(object[] values) => throw new NotSupportedException();

    public override System.Collections.IEnumerator GetEnumerator() => _rows.GetEnumerator();
}

/// <summary>
/// A column of a result set, as a driver reports one for a statement that has no catalogue entry.
/// </summary>
internal sealed class FakeDbColumn : DbColumn
{
    internal FakeDbColumn(FakeCatalogueColumn column)
    {
        ColumnName = column.Name;
        DataTypeName = column.DataTypeName;
        NumericPrecision = column.Precision;
        NumericScale = column.Scale;
        ColumnSize = column.MaxLength;
        AllowDBNull = column.IsNullable;
    }
}

/// <summary>
/// Holds on to what the Connector logged, so a test can assert on the one outcome that is reported to
/// the administrator rather than returned: a write the database accepted but applied to nothing, which
/// the Connector deliberately succeeds and warns about.
/// </summary>
internal sealed class CapturedLogSink : ILogEventSink
{
    private readonly List<LogEvent> _logEvents = [];

    public void Emit(LogEvent logEvent)
    {
        ArgumentNullException.ThrowIfNull(logEvent);

        lock (_logEvents)
            _logEvents.Add(logEvent);
    }

    /// <summary>
    /// Every warning logged so far, rendered as the administrator would read it.
    /// </summary>
    internal IReadOnlyList<string> Warnings
    {
        get
        {
            lock (_logEvents)
                return [.. _logEvents
                    .Where(logEvent => logEvent.Level == LogEventLevel.Warning)
                    .Select(logEvent => logEvent.RenderMessage(CultureInfo.InvariantCulture))];
        }
    }
}

/// <summary>
/// A driver-shaped failure. Both priority 1 drivers report connection failures as a
/// <see cref="DbException"/>, so this is what an unreachable server or a refused login looks like to
/// the Connector.
/// </summary>
internal sealed class FakeDbException : DbException
{
    private readonly string? _sqlState;

    internal FakeDbException(string message, string? sqlState = null) : base(message)
    {
        _sqlState = sqlState;
    }

    /// <summary>
    /// A failure whose cause the driver keeps in an inner exception, as ODP.NET does.
    /// </summary>
    internal FakeDbException(string message, Exception innerException) : base(message, innerException)
    {
    }

    public override string? SqlState => _sqlState;
}
