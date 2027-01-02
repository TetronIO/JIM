// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Connectors.Http;
using JIM.Models.Connectors;
using JIM.Models.Core;
using JIM.Utilities;
using Npgsql;
using Npgsql.PostgresTypes;
using Npgsql.Schema;
using NpgsqlTypes;
using Serilog;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Security.Authentication;

namespace JIM.Connectors.Sql.Providers;

/// <summary>
/// The PostgreSQL dialect: double-quoted identifiers, '@'-prefixed parameters, LIMIT for paging and a RETURNING
/// clause for generated keys. Talks to the server through the fully managed Npgsql driver.
/// </summary>
/// <remarks>
/// JIM's own database uses the same driver in the same process, so nothing here may touch a process-wide Npgsql
/// switch, and nothing may depend on how one is set: JIM turns on <c>Npgsql.EnableLegacyTimestampBehavior</c> for
/// itself, which changes the <see cref="DateTimeKind"/> a <c>timestamptz</c> is read with. Every date and time below
/// is therefore bound with its type stated, and read by callers that honour its kind.
/// </remarks>
internal class PostgresProvider : SqlProviderBase
{
    /// <summary>
    /// PostgreSQL negotiates TLS over its ordinary port.
    /// </summary>
    private const int DefaultPort = 5432;

    private const string SessionTimeZone = "UTC";

    private const string InfinityReason =
        "the column holds PostgreSQL's special value '{0}', which is not a date JIM can hold. " +
        "JIM will not import an invented date in its place; store a date or NULL, or expose the column through a view that converts it.";

    private const string DateOutOfRangeReason =
        "the column holds a date outside the years 1 to 9999, which JIM cannot hold. Correct the value, or expose the column through a view that converts it.";

    private const string NotANumberReason =
        "the column holds a value that is not a finite number ('NaN' or an infinity), which a Decimal attribute cannot hold. Correct the value, or expose the column through a view that converts it.";

    public override SqlDatabaseType DatabaseType => SqlDatabaseType.PostgreSql;

    public override string DisplayName => "PostgreSQL";

    public override string ParameterPrefix => "@";

    public override string ConnectivityTestCommandText => "SELECT 1";

    public override int GetDefaultPort(SqlConnectionEncryption encryption) => DefaultPort;

    /// <summary>
    /// A PostgreSQL client asks for TLS in plain text before the handshake, so a bare TLS handshake is dropped.
    /// </summary>
    public override SecureHandshakeFraming SecureHandshakeFraming => SecureHandshakeFraming.PostgreSqlSslRequest;

    /// <inheritdoc />
    public override bool ValidatesCertificatesThroughJim => true;

    public override SqlGeneratedKeyRetrieval GeneratedKeyRetrieval => SqlGeneratedKeyRetrieval.ResultSet;

    /// <summary>
    /// Every collation PostgreSQL ships is deterministic, so text that differs in case is different text.
    /// </summary>
    public override bool TextComparesExactlyByDefault => true;

    protected override char OpenQuote => '"';

    protected override char CloseQuote => '"';

    #region Parameters

    /// <summary>
    /// Binds a value, stating the type of text and of a date and time rather than leaving Npgsql to infer it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Text is sent untyped</b>, which has the server read it as whatever it is compared with or written to. Sent as
    /// <c>text</c>, PostgreSQL refuses to write it to an <c>enum</c> or <c>jsonb</c> column, and a <c>char(10)</c> value
    /// read out of a row no longer matches that row because the two types treat trailing spaces differently.
    /// </para>
    /// <para>
    /// <b>A date and time is sent as the column's own type.</b> Inferred, a UTC value is sent as <c>timestamptz</c>, and
    /// PostgreSQL then converts a zoneless column in the session's time zone to compare the two: measured with a
    /// session in Tokyo, a Delta Import matched none of the rows that had changed.
    /// <see cref="ConfigureOpenedConnection"/> also holds the session to UTC, so a column the catalogue cannot
    /// describe compares correctly too.
    /// </para>
    /// </remarks>
    public override DbParameter CreateParameter(string parameterName, object? value, SqlColumnType? columnType = null)
    {
        SqlIdentifier.ValidateParameterName(parameterName, nameof(parameterName));

        return value switch
        {
            null or DBNull => new NpgsqlParameter(parameterName, DBNull.Value),
            string text => new NpgsqlParameter(parameterName, NpgsqlDbType.Unknown) { Value = text },
            DateTimeOffset instant => new NpgsqlParameter(parameterName, NpgsqlDbType.TimestampTz) { Value = instant.UtcDateTime },
            DateTime dateTime => CreateDateTimeParameter(parameterName, dateTime, columnType),
            _ => new NpgsqlParameter(parameterName, value)
        };
    }

    private static NpgsqlParameter CreateDateTimeParameter(string parameterName, DateTime value, SqlColumnType? columnType)
    {
        var utc = value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value;

        if (columnType != null && SqlTypeMapper.Normalise(columnType.TypeName) == "DATE")
            return new NpgsqlParameter(parameterName, NpgsqlDbType.Date) { Value = DateOnly.FromDateTime(utc) };

        // Without a column to go by, the value's own kind is the only statement there is of what it means.
        var isInstant = columnType == null ? utc.Kind == DateTimeKind.Utc : SqlTypeMapper.CarriesAnOffset(columnType);

        return isInstant
            ? new NpgsqlParameter(parameterName, NpgsqlDbType.TimestampTz) { Value = DateTime.SpecifyKind(utc, DateTimeKind.Utc) }
            : new NpgsqlParameter(parameterName, NpgsqlDbType.Timestamp) { Value = DateTime.SpecifyKind(utc, DateTimeKind.Unspecified) };
    }

    /// <summary>
    /// A DateTime is the one value whose right binding depends on the column; see <see cref="CreateParameter"/>.
    /// </summary>
    public override bool NeedsColumnTypeToBind(object? value) => value is DateTime;

    public override DbParameter? CreateGeneratedKeyParameter(string parameterName, AttributeDataType keyType)
    {
        // The RETURNING clause returns the generated key as a result set, so there is nothing to bind.
        return null;
    }

    #endregion

    #region Connections

    public override string BuildConnectionString(SqlConnectionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ValidateHost(settings.Host);

        // Left out, PostgreSQL connects to a database named after the account, which is never what was meant.
        if (string.IsNullOrWhiteSpace(settings.DatabaseName))
            throw new ArgumentException("A PostgreSQL connection needs a database name.", nameof(settings));

        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = settings.Host,
            Port = settings.Port ?? DefaultPort,
            Database = settings.DatabaseName,

            // Require, not VerifyFull: Npgsql refuses a validation callback with the verifying modes, and the callback
            // is how JIM's own certificate store is consulted. On its own Require accepts any certificate, which is
            // why CreateConnection installs a callback that refuses everything until a real one replaces it.
            SslMode = settings.Encryption == SqlConnectionEncryption.Tls ? SslMode.Require : SslMode.Disable,

            // Preferred by default, and it would carry the session over Kerberos encryption instead of the TLS asked for.
            GssEncryptionMode = GssEncryptionMode.Disable,

            Timezone = SessionTimeZone,
            ApplicationName = ApplicationName,

            // Names the column in a duplicate key refusal, which is how Unique Value Generation knows what to revise.
            IncludeErrorDetail = true,

            // Off for the same reasons as every other dialect; see SqlServerProvider.BuildConnectionString.
            Pooling = false
        };

        if (!string.IsNullOrWhiteSpace(settings.Username))
            builder.Username = settings.Username;

        if (!string.IsNullOrEmpty(settings.Password))
            builder.Password = settings.Password;

        if (settings.ConnectionTimeoutSeconds.HasValue)
            builder.Timeout = settings.ConnectionTimeoutSeconds.Value;

        return builder.ConnectionString;
    }

    /// <summary>
    /// Creates a connection that refuses every server certificate until <see cref="ConfigureConnection"/> gives it
    /// JIM's own validation, so that forgetting to cannot open an encrypted connection to an unverified server.
    /// </summary>
    public override DbConnection CreateConnection(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        return new NpgsqlConnection(connectionString)
        {
            SslClientAuthenticationOptionsCallback = options => options.RemoteCertificateValidationCallback = (_, _, _, _) => false
        };
    }

    /// <summary>
    /// Validates the server's certificate by the rule JIM's HTTP Connectors use: the operating system's trust anchors,
    /// then JIM's certificate store, with the name and validity period checked either way.
    /// </summary>
    public override void ConfigureConnection(DbConnection connection, SqlConnectionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(settings);

        if (settings.Encryption != SqlConnectionEncryption.Tls)
            return;

        var validator = new TrustedCertificateValidator(settings.TrustedCertificates, Log.Logger);
        ((NpgsqlConnection)connection).SslClientAuthenticationOptionsCallback = options =>
            options.RemoteCertificateValidationCallback = (_, certificate, chain, errors) =>
                validator.Validate(certificate as System.Security.Cryptography.X509Certificates.X509Certificate2, chain, errors);
    }

    /// <summary>
    /// Refuses a session that is not in UTC, and has Npgsql read the database's types afresh. The connection asks for UTC as it opens, which outranks the server's, the
    /// database's and the account's own defaults; a connection pooler between the two can still drop the request.
    /// </summary>
    public override void ConfigureOpenedConnection(DbConnection connection, SqlConnectionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(connection);

        if (connection.State != ConnectionState.Open)
            throw new InvalidOperationException("A PostgreSQL session's time zone can only be checked once the connection is open.");

        var postgresConnection = (NpgsqlConnection)connection;
        EnsureSessionIsInUtc(postgresConnection.Timezone);

        // Npgsql remembers a database's types for the life of the process, so a type created since JIM first connected
        // (a new enum, or one dropped and recreated) could not be read until JIM was restarted.
        postgresConnection.ReloadTypes();
    }

    internal static void EnsureSessionIsInUtc(string timeZone)
    {
        if (!string.Equals(timeZone, SessionTimeZone, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"The PostgreSQL session is in time zone '{timeZone}' although JIM asked for UTC, so dates and times could be compared wrongly and a Delta Import could miss changes. The connection is refused instead. " +
                "If JIM connects through a connection pooler, have it pass the TimeZone setting through, or connect to the server directly.");
    }

    /// <summary>
    /// Npgsql keeps the reason a TLS handshake failed in an inner exception.
    /// </summary>
    public override string DescribeConnectionFailure(DbException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        return exception.InnerException is AuthenticationException handshake
            ? $"{exception.Message.TrimEnd('.')}: {handshake.Message}"
            : exception.Message;
    }

    #endregion

    #region Import and export statements

    public override string BuildKeysetPageCommandText(SqlKeysetPageRequest request)
    {
        ValidateKeysetPageRequest(request);

        return $"SELECT {BuildColumnList(request.SelectColumns)} FROM {BuildFromClause(request)}{BuildKeysetWhereClause(request)} " +
               $"{BuildAnchorOrderByClause(request.AnchorColumns)} LIMIT {GetParameterPlaceholder(request.PageSizeParameterName)}";
    }

    /// <summary>
    /// A row comparison for a composite anchor: the same rows as the written-out form the other dialects need, and one
    /// PostgreSQL can answer by seeking an index on the anchor rather than filtering from its start.
    /// </summary>
    protected override string BuildKeysetPredicate(IReadOnlyList<string> anchorColumns, IReadOnlyList<string> lastAnchorParameterNames)
    {
        return anchorColumns.Count == 1
            ? base.BuildKeysetPredicate(anchorColumns, lastAnchorParameterNames)
            : $"({BuildColumnList(anchorColumns)}) > ({string.Join(", ", lastAnchorParameterNames.Select(GetParameterPlaceholder))})";
    }

    public override string BuildInsertReturningGeneratedKeyCommandText(SqlInsertCommand command)
    {
        ValidateInsertReturningGeneratedKeyCommand(command);

        return $"INSERT INTO {QualifyObjectName(command.SchemaName, command.ObjectName)} " +
               $"({BuildInsertColumnList(command.Columns)}) " +
               $"VALUES ({BuildInsertValueList(command.Columns)}) " +
               $"RETURNING {QuoteIdentifier(command.GeneratedKeyColumn!)}";
    }

    /// <summary>
    /// Cast to text first: PostgreSQL has no lower-casing for an <c>enum</c> column and refuses the statement.
    /// </summary>
    public override string BuildLowerCaseExpression(string expression) => $"LOWER(CAST({expression} AS text))";

    #endregion

    #region Values

    /// <summary>
    /// Reads every column itself, because PostgreSQL's types hold values that no CLR type does.
    /// </summary>
    /// <remarks>
    /// Npgsql reads <c>infinity</c> as 9999-12-31 and <c>-infinity</c> as 0001-01-01, and its switch to stop it is
    /// process-wide. The stored number underneath is asked for instead, which tells them apart from a real 9999-12-31.
    /// </remarks>
    public override bool TryReadValue(DbDataReader reader, int ordinal, out object? value)
    {
        ArgumentNullException.ThrowIfNull(reader);

        var typeName = SqlTypeMapper.Normalise(reader.GetDataTypeName(ordinal));

        value = typeName switch
        {
            "DATE" => ReadDate(reader, ordinal),
            "TIMESTAMP WITHOUT TIME ZONE" or "TIMESTAMP WITH TIME ZONE" => ReadTimestamp(reader, ordinal),
            "NUMERIC" => ReadNumeric(reader, ordinal),
            "REAL" or "DOUBLE PRECISION" => ReadFloatingPoint(reader, ordinal),
            _ => reader.GetValue(ordinal)
        };

        return true;
    }

    private static object ReadDate(DbDataReader reader, int ordinal)
    {
        switch (reader.GetFieldValue<int>(ordinal))
        {
            case int.MaxValue:
                return Infinity("infinity");
            case int.MinValue:
                return Infinity("-infinity");
        }

        try
        {
            // A DateTime, because that is what the rest of the Connector knows a date as.
            return reader.GetFieldValue<DateOnly>(ordinal).ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or InvalidCastException or OverflowException)
        {
            return new SqlUnreadableValue(null, DateOutOfRangeReason);
        }
    }

    private static object ReadTimestamp(DbDataReader reader, int ordinal)
    {
        switch (reader.GetFieldValue<long>(ordinal))
        {
            case long.MaxValue:
                return Infinity("infinity");
            case long.MinValue:
                return Infinity("-infinity");
        }

        try
        {
            return reader.GetValue(ordinal);
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or InvalidCastException or OverflowException)
        {
            return new SqlUnreadableValue(null, DateOutOfRangeReason);
        }
    }

    private static object ReadNumeric(DbDataReader reader, int ordinal)
    {
        try
        {
            return reader.GetDecimal(ordinal);
        }
        catch (InvalidCastException)
        {
            return new SqlUnreadableValue("NaN", NotANumberReason);
        }
        catch (OverflowException)
        {
            // Npgsql reports a number too wide and an infinity alike, so the reason covers the width, the likelier one.
            return new SqlUnreadableValue(null, SqlValueReader.DecimalRangeAdvice + " PostgreSQL's numeric 'Infinity' is reported the same way.");
        }
    }

    private static object ReadFloatingPoint(DbDataReader reader, int ordinal)
    {
        var value = reader.GetValue(ordinal);
        var isFinite = value switch
        {
            float single => float.IsFinite(single),
            double number => double.IsFinite(number),
            _ => true
        };

        return isFinite ? value : new SqlUnreadableValue(Convert.ToString(value, CultureInfo.InvariantCulture), NotANumberReason);
    }

    private static SqlUnreadableValue Infinity(string stored) =>
        new(stored, string.Format(CultureInfo.InvariantCulture, InfinityReason, stored));

    public override Guid ConvertToGuid(object value)
    {
        ArgumentNullException.ThrowIfNull(value);

        return value switch
        {
            Guid guid => guid,
            string text => IdentifierParser.FromString(text),

            // PostgreSQL has no byte order of its own for a GUID held as bytea; RFC 4122 is how its uuid type is written.
            byte[] bytes => IdentifierParser.FromRfc4122Bytes(bytes),
            _ => throw new ArgumentException($"A PostgreSQL GUID column returned an unexpected value of type {value.GetType().Name}.", nameof(value))
        };
    }

    public override object ConvertFromGuid(Guid value) => value;

    #endregion

    #region Schema catalogue

    // pg_catalog throughout rather than information_schema, which shows constraints only to an account that can write
    // to the table: a read-only account, which is what JIM's documentation recommends, would be offered no keys.

    /// <summary>
    /// What every listing and lookup excludes: PostgreSQL's own schemas and other sessions' temporary tables.
    /// </summary>
    private const string UserSchemasOnly = "n.nspname NOT IN ('pg_catalog', 'information_schema') AND n.nspname NOT LIKE 'pg\\_toast%' AND n.nspname NOT LIKE 'pg\\_temp\\_%'";

    private const string VisibleToTheAccount = "has_schema_privilege(n.oid, 'USAGE') AND has_any_column_privilege(c.oid, 'SELECT, INSERT, UPDATE')";

    // Ordinary, partitioned and foreign tables. A partition is left out: its rows are read through its parent.
    public override string TablesCommandText => BuildObjectsCommandText("c.relkind IN ('r', 'p', 'f') AND NOT c.relispartition");

    // Views and materialised views.
    public override string ViewsCommandText => BuildObjectsCommandText("c.relkind IN ('v', 'm')");

    private static string BuildObjectsCommandText(string kinds) =>
        $"SELECT n.nspname AS {SqlCatalogueColumns.SchemaName}, c.relname AS {SqlCatalogueColumns.ObjectName} " +
        "FROM pg_catalog.pg_class c " +
        "INNER JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace " +
        $"WHERE {kinds} AND {UserSchemasOnly} AND {VisibleToTheAccount} " +
        "ORDER BY n.nspname, c.relname";

    /// <summary>
    /// Whether a column's collation ignores case. <c>citext</c> always does; otherwise only a collation created for it
    /// (an ICU collation of strength one or two) can. Read through JSON because PostgreSQL 17 renamed the column.
    /// </summary>
    private const string IgnoresCase =
        "(t.typname = 'citext' OR (NOT co.collisdeterministic AND " +
        "COALESCE(to_jsonb(co) ->> 'colllocale', to_jsonb(co) ->> 'colliculocale', '') ~* '(ks-level[12]|colstrength=(primary|secondary))'))";

    public override string ColumnsCommandText =>
        $"SELECT a.attname AS {SqlCatalogueColumns.ColumnName}, " +

        // An enum is named as what it is, because its own name says nothing; an extension's type by its bare name,
        // because format_type adds a schema to one that is not on the search path.
        "CASE WHEN t.typtype = 'e' THEN 'enum' WHEN t.typname = 'citext' THEN 'citext' ELSE pg_catalog.format_type(t.oid, NULL) END " +
        $"AS {SqlCatalogueColumns.DataTypeName}, " +
        $"CASE WHEN t.typname IN ('varchar', 'bpchar') AND base.typmod > 4 THEN base.typmod - 4 END AS {SqlCatalogueColumns.MaxLength}, " +
        $"CASE WHEN t.typname = 'numeric' AND base.typmod > 4 THEN ((base.typmod - 4) >> 16) & 65535 END AS {SqlCatalogueColumns.NumericPrecision}, " +

        // The fractional seconds a date and time holds ride in the scale, as they do for SQL Server (#2153). A
        // numeric's scale is an eleven-bit signed number.
        "CASE WHEN t.typname = 'numeric' AND base.typmod > 4 THEN (((base.typmod - 4) & 2047) # 1024) - 1024 " +
        $"WHEN t.typname IN ('timestamp', 'timestamptz') AND base.typmod >= 0 THEN base.typmod END AS {SqlCatalogueColumns.NumericScale}, " +
        $"CASE WHEN a.attnotnull THEN 'NO' ELSE 'YES' END AS {SqlCatalogueColumns.IsNullable}, " +
        $"CAST(a.attnum AS int) AS {SqlCatalogueColumns.OrdinalPosition}, " +
        $"CASE WHEN a.attcollation = 0 THEN NULL WHEN {IgnoresCase} THEN 'NO' ELSE 'YES' END AS {SqlCatalogueColumns.CaseExact} " +
        "FROM pg_catalog.pg_attribute a " +
        "INNER JOIN pg_catalog.pg_class c ON c.oid = a.attrelid " +
        "INNER JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace " +

        // A domain is read as the type it is built on, however many domains deep.
        "CROSS JOIN LATERAL (WITH RECURSIVE resolved(typid, typmod) AS (" +
        "SELECT a.atttypid, a.atttypmod " +
        "UNION ALL SELECT d.typbasetype, d.typtypmod FROM resolved r INNER JOIN pg_catalog.pg_type d ON d.oid = r.typid WHERE d.typtype = 'd') " +
        "SELECT r.typid, r.typmod FROM resolved r INNER JOIN pg_catalog.pg_type d ON d.oid = r.typid WHERE d.typtype <> 'd') base " +
        "INNER JOIN pg_catalog.pg_type t ON t.oid = base.typid " +
        "LEFT JOIN pg_catalog.pg_collation co ON co.oid = a.attcollation " +
        $"WHERE n.nspname = @{SqlCatalogueParameters.SchemaName} AND c.relname = @{SqlCatalogueParameters.ObjectName} " +
        "AND c.relkind IN ('r', 'p', 'f', 'v', 'm') AND a.attnum > 0 AND NOT a.attisdropped " +
        "AND pg_catalog.has_column_privilege(c.oid, a.attnum, 'SELECT, INSERT, UPDATE') " +
        "ORDER BY a.attnum";

    public override string PrimaryKeyColumnsCommandText =>
        $"SELECT a.attname AS {SqlCatalogueColumns.ColumnName}, " +
        $"CAST(k.position AS int) AS {SqlCatalogueColumns.OrdinalPosition}, " +
        $"con.conname AS {SqlCatalogueColumns.ConstraintName} " +
        "FROM pg_catalog.pg_constraint con " +
        "INNER JOIN pg_catalog.pg_class c ON c.oid = con.conrelid " +
        "INNER JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace " +
        "CROSS JOIN LATERAL unnest(con.conkey) WITH ORDINALITY AS k(attnum, position) " +
        "INNER JOIN pg_catalog.pg_attribute a ON a.attrelid = con.conrelid AND a.attnum = k.attnum " +
        $"WHERE con.contype = 'p' AND n.nspname = @{SqlCatalogueParameters.SchemaName} AND c.relname = @{SqlCatalogueParameters.ObjectName} " +
        "ORDER BY k.position";

    public override string ForeignKeyColumnsCommandText =>
        $"SELECT con.conname AS {SqlCatalogueColumns.ConstraintName}, " +
        $"a.attname AS {SqlCatalogueColumns.ColumnName}, " +
        $"rn.nspname AS {SqlCatalogueColumns.ReferencedSchema}, " +
        $"rc.relname AS {SqlCatalogueColumns.ReferencedTable}, " +
        $"ra.attname AS {SqlCatalogueColumns.ReferencedColumn}, " +
        $"CAST(k.position AS int) AS {SqlCatalogueColumns.OrdinalPosition} " +
        "FROM pg_catalog.pg_constraint con " +
        "INNER JOIN pg_catalog.pg_class c ON c.oid = con.conrelid " +
        "INNER JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace " +
        "INNER JOIN pg_catalog.pg_class rc ON rc.oid = con.confrelid " +
        "INNER JOIN pg_catalog.pg_namespace rn ON rn.oid = rc.relnamespace " +
        "CROSS JOIN LATERAL unnest(con.conkey, con.confkey) WITH ORDINALITY AS k(attnum, refattnum, position) " +
        "INNER JOIN pg_catalog.pg_attribute a ON a.attrelid = con.conrelid AND a.attnum = k.attnum " +
        "INNER JOIN pg_catalog.pg_attribute ra ON ra.attrelid = con.confrelid AND ra.attnum = k.refattnum " +

        // A foreign key to a partitioned table is recorded again for each partition; only the declared one is wanted.
        $"WHERE con.contype = 'f' AND con.conparentid = 0 AND n.nspname = @{SqlCatalogueParameters.SchemaName} AND c.relname = @{SqlCatalogueParameters.ObjectName} " +
        "ORDER BY con.conname, k.position";

    /// <summary>
    /// Whether comparing the column as it stands ignores case. A <c>citext</c> column whose extension is off the
    /// account's search path does not: PostgreSQL cannot see its operators and compares it, silently, as text.
    /// </summary>
    public override string ColumnIgnoresCaseCommandText =>
        $"SELECT CASE WHEN {IgnoresCase} AND pg_catalog.pg_type_is_visible(t.oid) THEN 1 ELSE 0 END " +
        "FROM pg_catalog.pg_attribute a " +
        "INNER JOIN pg_catalog.pg_type t ON t.oid = a.atttypid " +
        "LEFT JOIN pg_catalog.pg_collation co ON co.oid = a.attcollation " +
        $"WHERE a.attrelid = to_regclass(@{SqlCatalogueParameters.ObjectName}) AND a.attname = @{SqlCatalogueParameters.ColumnName} AND NOT a.attisdropped";

    /// <summary>
    /// Describes a statement's column as the catalogue would describe a table's. Npgsql names an enum by its own name
    /// and reports a date and time's fractional digits as its precision.
    /// </summary>
    public override SqlColumnType DescribeStatementColumn(DbColumn column)
    {
        ArgumentNullException.ThrowIfNull(column);

        var described = base.DescribeStatementColumn(column);
        if (column is not NpgsqlDbColumn { PostgresType: { } postgresType })
            return described;

        if (postgresType is PostgresEnumType)
            return described with { TypeName = "enum" };

        if (postgresType.Name == "citext")
            return described with { TypeName = "citext" };

        return SqlTypeMapper.Normalise(described.TypeName).StartsWith("TIMESTAMP", StringComparison.Ordinal)
            ? described with { Precision = null, Scale = described.Precision }
            : described;
    }

    #endregion
}
