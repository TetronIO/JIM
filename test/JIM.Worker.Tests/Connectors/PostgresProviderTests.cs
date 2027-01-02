// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Connectors.Sql;
using JIM.Connectors.Sql.Providers;
using JIM.Models.Core;
using JIM.Models.Staging;
using Npgsql;
using NpgsqlTypes;
using System.Net.Security;

namespace JIM.Worker.Tests.Connectors;

/// <summary>
/// Covers the PostgreSQL dialect behind <see cref="ISqlProvider"/>: the SQL it writes, how it binds values, and how it
/// opens a connection. What only a real server shows is in <see cref="PostgresProviderDatabaseTests"/>.
/// </summary>
[TestFixture]
public class PostgresProviderTests
{
    private PostgresProvider _provider = null!;

    [SetUp]
    public void SetUp() => _provider = new PostgresProvider();

    [Test]
    public void Create_PostgreSql_ReturnsThisProvider()
    {
        Assert.That(SqlProviderFactory.Create(SqlDatabaseType.PostgreSql), Is.TypeOf<PostgresProvider>());
    }

    #region Parameters

    [Test]
    public void CreateParameter_Text_IsSentUntyped()
    {
        // Typed as text, PostgreSQL refuses it for an enum or jsonb column and a char(n) value misses its own row.
        var parameter = (NpgsqlParameter)_provider.CreateParameter("value", "active");

        Assert.That(parameter.NpgsqlDbType, Is.EqualTo(NpgsqlDbType.Unknown));
    }

    [Test]
    public void CreateParameter_Null_UsesDbNull()
    {
        Assert.That(_provider.CreateParameter("value", null).Value, Is.EqualTo(DBNull.Value));
    }

    [TestCase("timestamp without time zone", NpgsqlDbType.Timestamp, DateTimeKind.Unspecified)]
    [TestCase("timestamp with time zone", NpgsqlDbType.TimestampTz, DateTimeKind.Utc)]
    public void CreateParameter_ADateTimeComparedWithAColumn_IsSentAsTheColumnsType(string typeName, NpgsqlDbType expected, DateTimeKind expectedKind)
    {
        var value = new DateTime(2027, 1, 2, 3, 4, 5, DateTimeKind.Utc);

        var parameter = (NpgsqlParameter)_provider.CreateParameter("jimWatermark", value, new SqlColumnType(typeName));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(parameter.NpgsqlDbType, Is.EqualTo(expected));
            Assert.That(parameter.Value, Is.EqualTo(value));
            Assert.That(((DateTime)parameter.Value!).Kind, Is.EqualTo(expectedKind));
        }
    }

    [Test]
    public void CreateParameter_ADateTimeComparedWithADateColumn_IsSentAsADate()
    {
        var parameter = (NpgsqlParameter)_provider.CreateParameter("jimWatermark", new DateTime(2027, 1, 2, 0, 0, 0, DateTimeKind.Utc), new SqlColumnType("date"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(parameter.NpgsqlDbType, Is.EqualTo(NpgsqlDbType.Date));
            Assert.That(parameter.Value, Is.EqualTo(new DateOnly(2027, 1, 2)));
        }
    }

    [Test]
    public void NeedsColumnTypeToBind_OnlyForADateTime()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_provider.NeedsColumnTypeToBind(DateTime.UtcNow), Is.True);
            Assert.That(_provider.NeedsColumnTypeToBind("text"), Is.False);
        }
    }

    #endregion

    #region Connections

    [Test]
    public void BuildConnectionString_Encrypted_RequiresTlsInAUtcSession()
    {
        var builder = new NpgsqlConnectionStringBuilder(_provider.BuildConnectionString(Settings(SqlConnectionEncryption.Tls)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(builder.SslMode, Is.EqualTo(SslMode.Require));
            Assert.That(builder.GssEncryptionMode, Is.EqualTo(GssEncryptionMode.Disable), "Kerberos encryption would stand in for the TLS asked for, with no certificate checked.");
            Assert.That(builder.Timezone, Is.EqualTo("UTC"));
            Assert.That(builder.Port, Is.EqualTo(5432));
            Assert.That(builder.Pooling, Is.False);
        }
    }

    [Test]
    public void BuildConnectionString_Unencrypted_DoesNotAttemptTls()
    {
        var builder = new NpgsqlConnectionStringBuilder(_provider.BuildConnectionString(Settings(SqlConnectionEncryption.None)));

        Assert.That(builder.SslMode, Is.EqualTo(SslMode.Disable));
    }

    [Test]
    public void BuildConnectionString_APasswordCarryingConnectionStringSyntax_StaysAPassword()
    {
        var settings = Settings(SqlConnectionEncryption.Tls) with { Password = "p;SSL Mode=Disable;Host=evil" };

        var builder = new NpgsqlConnectionStringBuilder(_provider.BuildConnectionString(settings));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(builder.Password, Is.EqualTo("p;SSL Mode=Disable;Host=evil"));
            Assert.That(builder.SslMode, Is.EqualTo(SslMode.Require));
            Assert.That(builder.Host, Is.EqualTo("db.example.com"));
        }
    }

    [Test]
    public void BuildConnectionString_NoDatabaseName_IsRefused()
    {
        // PostgreSQL would otherwise connect to a database named after the account.
        Assert.Throws<ArgumentException>(() => _provider.BuildConnectionString(Settings(SqlConnectionEncryption.Tls) with { DatabaseName = " " }));
    }

    [TestCase("db.example.com,other.example.com")]
    [TestCase("/var/run/postgresql")]
    public void BuildConnectionString_AHostThatIsNotOneServer_IsRefused(string host)
    {
        Assert.Throws<ArgumentException>(() => _provider.BuildConnectionString(Settings(SqlConnectionEncryption.Tls) with { Host = host }));
    }

    [Test]
    public void CreateConnection_BeforeJimsValidationIsInstalled_RefusesEveryCertificate()
    {
        // SSL Mode=Require accepts any certificate by itself, so the connection has to start out refusing, even one
        // the platform found nothing wrong with.
        using var connection = (NpgsqlConnection)_provider.CreateConnection(_provider.BuildConnectionString(Settings(SqlConnectionEncryption.Tls)));
        var options = new SslClientAuthenticationOptions();

        connection.SslClientAuthenticationOptionsCallback!(options);

        Assert.That(options.RemoteCertificateValidationCallback!(this, null, null, SslPolicyErrors.None), Is.False);
    }

    [Test]
    public void EnsureSessionIsInUtc_AnotherTimeZone_IsRefused()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => PostgresProvider.EnsureSessionIsInUtc("UTC"), Throws.Nothing);
            Assert.That(() => PostgresProvider.EnsureSessionIsInUtc("Asia/Tokyo"), Throws.InvalidOperationException.With.Message.Contains("Asia/Tokyo"));
        }
    }

    private static SqlConnectionSettings Settings(SqlConnectionEncryption encryption) => new()
    {
        Host = "db.example.com",
        DatabaseName = "hr",
        Username = "jim_sync",
        Password = "sup3rs3cret",
        Encryption = encryption
    };

    #endregion

    #region Statements

    [Test]
    public void QuoteIdentifier_AnEmbeddedQuote_IsDoubled()
    {
        Assert.That(_provider.QuoteIdentifier("a\"b"), Is.EqualTo("\"a\"\"b\""));
    }

    [Test]
    public void BuildKeysetPageCommandText_ACompositeAnchor_ComparesTheRow()
    {
        var commandText = _provider.BuildKeysetPageCommandText(new SqlKeysetPageRequest
        {
            SchemaName = "hr",
            ObjectName = "people",
            SelectColumns = ["a", "b"],
            AnchorColumns = ["a", "b"],
            PageSizeParameterName = "size",
            LastAnchorParameterNames = ["p0", "p1"]
        });

        Assert.That(commandText, Is.EqualTo("SELECT \"a\", \"b\" FROM \"hr\".\"people\" WHERE (\"a\", \"b\") > (@p0, @p1) ORDER BY \"a\", \"b\" LIMIT @size"));
    }

    [Test]
    public void BuildInsertReturningGeneratedKeyCommandText_ReturnsTheKey()
    {
        var commandText = _provider.BuildInsertReturningGeneratedKeyCommandText(new SqlInsertCommand
        {
            SchemaName = "hr",
            ObjectName = "people",
            Columns = [new SqlColumnParameter("name", "p0")],
            GeneratedKeyColumn = "id",
            GeneratedKeyParameterName = "key"
        });

        Assert.That(commandText, Is.EqualTo("INSERT INTO \"hr\".\"people\" (\"name\") VALUES (@p0) RETURNING \"id\""));
    }

    #endregion

    #region Type mapping

    [TestCase("character varying", AttributeDataType.Text)]
    [TestCase("character", AttributeDataType.Text)]
    [TestCase("enum", AttributeDataType.Text)]
    [TestCase("citext", AttributeDataType.Text)]
    [TestCase("jsonb", AttributeDataType.Text)]
    [TestCase("smallint", AttributeDataType.Number)]
    [TestCase("integer", AttributeDataType.Number)]
    [TestCase("bigint", AttributeDataType.LongNumber)]
    [TestCase("numeric", AttributeDataType.Decimal)]
    [TestCase("double precision", AttributeDataType.Decimal)]
    [TestCase("boolean", AttributeDataType.Boolean)]
    [TestCase("date", AttributeDataType.DateTime)]
    [TestCase("timestamp without time zone", AttributeDataType.DateTime)]
    [TestCase("timestamp with time zone", AttributeDataType.DateTime)]
    [TestCase("uuid", AttributeDataType.Guid)]
    [TestCase("bytea", AttributeDataType.Binary)]
    public void MapColumnType_ANameTheCatalogueReports_IsMapped(string typeName, AttributeDataType expected)
    {
        Assert.That(_provider.MapColumnType(new SqlColumnType(typeName), new SqlTypeMappingOptions()), Is.EqualTo(expected));
    }

    [TestCase("bit", Description = "A string of bits in PostgreSQL, not a true or false.")]
    [TestCase("integer[]")]
    [TestCase("interval")]
    [TestCase("public.mood_range")]
    public void MapColumnType_ATypeWithNoEquivalent_IsRefused(string typeName)
    {
        Assert.Throws<SqlTypeMappingException>(() => _provider.MapColumnType(new SqlColumnType(typeName), new SqlTypeMappingOptions()));
    }

    [TestCase("timestamp without time zone", 0, DateTimeResolution.Second)]
    [TestCase("timestamp with time zone", 3, DateTimeResolution.Millisecond)]
    [TestCase("timestamp without time zone", null, DateTimeResolution.Microsecond)]
    [TestCase("date", null, DateTimeResolution.Day)]
    public void ColumnDateTimeResolution_FollowsTheColumnsPrecision(string typeName, int? digits, DateTimeResolution expected)
    {
        // PostgreSQL rounds what it cannot hold up, into the next second, so export has to floor to this first.
        Assert.That(_provider.ColumnDateTimeResolution(new SqlColumnType(typeName, Scale: digits)), Is.EqualTo(expected));
    }

    #endregion
}
