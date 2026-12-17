// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.PostgresData;
using Npgsql;
using NUnit.Framework;

namespace JIM.Worker.Tests.Notifications;

[TestFixture]
public class PostgresNotificationListenerTests
{
    [Test]
    public void GetReconnectDelay_FirstAttempt_ReturnsOneSecond()
    {
        Assert.That(PostgresNotificationListener.GetReconnectDelay(1), Is.EqualTo(TimeSpan.FromSeconds(1)));
    }

    [Test]
    public void GetReconnectDelay_SubsequentAttempts_DoubleEachTime()
    {
        Assert.That(PostgresNotificationListener.GetReconnectDelay(2), Is.EqualTo(TimeSpan.FromSeconds(2)));
        Assert.That(PostgresNotificationListener.GetReconnectDelay(3), Is.EqualTo(TimeSpan.FromSeconds(4)));
        Assert.That(PostgresNotificationListener.GetReconnectDelay(4), Is.EqualTo(TimeSpan.FromSeconds(8)));
    }

    [Test]
    public void GetReconnectDelay_LargeAttempts_CapAtSixtySeconds()
    {
        Assert.That(PostgresNotificationListener.GetReconnectDelay(7), Is.EqualTo(TimeSpan.FromSeconds(60)));
        Assert.That(PostgresNotificationListener.GetReconnectDelay(100), Is.EqualTo(TimeSpan.FromSeconds(60)));
        Assert.That(PostgresNotificationListener.GetReconnectDelay(int.MaxValue), Is.EqualTo(TimeSpan.FromSeconds(60)));
    }

    [Test]
    public void GetReconnectDelay_ZeroOrNegativeAttempt_ReturnsOneSecond()
    {
        Assert.That(PostgresNotificationListener.GetReconnectDelay(0), Is.EqualTo(TimeSpan.FromSeconds(1)));
        Assert.That(PostgresNotificationListener.GetReconnectDelay(-5), Is.EqualTo(TimeSpan.FromSeconds(1)));
    }

    [Test]
    public void ValidateChannelName_ValidChannelNames_DoNotThrow()
    {
        Assert.That(() => PostgresNotificationListener.ValidateChannelName("jim_worker_task_change"), Throws.Nothing);
        Assert.That(() => PostgresNotificationListener.ValidateChannelName("jim_activity_progress"), Throws.Nothing);
    }

    [Test]
    public void ValidateChannelName_InvalidChannelNames_Throw()
    {
        Assert.Throws<ArgumentException>(() => PostgresNotificationListener.ValidateChannelName("bad name"));
        Assert.Throws<ArgumentException>(() => PostgresNotificationListener.ValidateChannelName("bad\"name"));
        Assert.Throws<ArgumentException>(() => PostgresNotificationListener.ValidateChannelName("bad;drop table"));
        Assert.Throws<ArgumentException>(() => PostgresNotificationListener.ValidateChannelName(""));
        Assert.Throws<ArgumentException>(() => PostgresNotificationListener.ValidateChannelName("UPPERCASE"));
    }

    [Test]
    public void BuildListenerConnectionString_DisablesPoolingAndSetsKeepalive()
    {
        TestUtilities.SetEnvironmentVariables();

        var connectionString = JimDbContext.BuildListenerConnectionString();

        // Parsed rather than matched as text: the TLS settings are applied through NpgsqlConnectionStringBuilder, which
        // normalises how keywords and values are written.
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(builder.Pooling, Is.False);
            Assert.That(builder.KeepAlive, Is.EqualTo(30));
            Assert.That(connectionString, Does.Not.Contain("Minimum Pool Size"));
        }
    }
}
