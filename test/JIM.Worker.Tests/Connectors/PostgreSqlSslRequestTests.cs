// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Connectors.Sql;

namespace JIM.Worker.Tests.Connectors;

[TestFixture]
public class PostgreSqlSslRequestTests
{
    [TestCase('S', true)]
    [TestCase('N', false)]
    public void Negotiate_TheServersAnswer_DecidesWhetherTheHandshakeBegins(char answer, bool expected)
    {
        using var stream = new ScriptedStream((byte)answer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(PostgreSqlSslRequest.Negotiate(stream), Is.EqualTo(expected));
            Assert.That(stream.Written.ToArray(), Is.EqualTo(new byte[] { 0, 0, 0, 8, 4, 210, 22, 47 }));
        }
    }

    [Test]
    public void Negotiate_NotAPostgreSqlServer_Throws()
    {
        using var stream = new ScriptedStream((byte)'H');
        Assert.Throws<IOException>(() => PostgreSqlSslRequest.Negotiate(stream));
    }

    [Test]
    public void Negotiate_ConnectionClosed_Throws()
    {
        using var stream = new ScriptedStream();
        Assert.Throws<IOException>(() => PostgreSqlSslRequest.Negotiate(stream));
    }

    /// <summary>
    /// A connection whose far end sends fixed bytes, keeping what is written to it apart.
    /// </summary>
    private sealed class ScriptedStream(params byte[] answer) : MemoryStream(answer)
    {
        internal MemoryStream Written { get; } = new();

        public override bool CanWrite => true;

        public override void Write(ReadOnlySpan<byte> buffer) => Written.Write(buffer);
    }
}
