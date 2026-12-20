// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application;
using JIM.Application.Hosting;
using JIM.Application.Interfaces;
using JIM.Application.Services;
using JIM.Data;
using JIM.PostgresData;
using JIM.Scheduler;
using Microsoft.EntityFrameworkCore;

// FIPS mode is checked before anything else runs, so a service asked for FIPS mode never performs a cryptographic
// operation outside it. Logging is not set up yet, so a refusal goes to standard error, which the container runtime
// or systemd records.
var fipsMode = FipsModeGuard.Check();
if (fipsMode.Problem != null)
{
    Console.Error.WriteLine($"JIM.Scheduler refused to start: {fipsMode.Problem}");
    return FipsModeGuard.RefusedExitCode;
}

var host = Host.CreateDefaultBuilder(args)
    .ConfigureLogging(logging =>
    {
        // Suppress EF Core SQL query logging (matches Web and Worker configuration)
        logging.AddFilter("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.None);
    })
    .ConfigureServices((hostContext, services) =>
    {
        // Database connection — uses shared connection string builder
        var connectionString = JimDbContext.BuildConnectionString();

        // DbContextFactory — each CreateDbContext() call gets a fresh connection
        services.AddDbContextFactory<JimDbContext>(options =>
            options.UseNpgsql(connectionString)
                .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
                // Both suppressions are explained in JimDbContext.OnConfiguring. The
                // PendingModelChangesWarning one is load-bearing: the Npgsql legacy timestamp
                // switch makes the runtime model differ from the migrations by 99 DateTime
                // columns, so removing it stops this service booting.
                .ConfigureWarnings(warnings => warnings.Ignore(
                    Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.PendingModelChangesWarning,
                    Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.MultipleCollectionIncludeWarning)));

        // Data Protection + Credential Protection: the one configuration every JIM service shares.
        services.AddJimDataProtection();
        services.AddSingleton<ICredentialProtectionService, CredentialProtectionService>();

        // Repository — transient, one per JimApplication instance
        services.AddTransient<IRepository>(sp =>
        {
            var factory = sp.GetRequiredService<IDbContextFactory<JimDbContext>>();
            var context = factory.CreateDbContext();
            return new PostgresDataRepository(context);
        });

        // JimApplication — transient, each unit of work gets its own instance
        services.AddTransient<JimApplication>(sp =>
        {
            var repo = sp.GetRequiredService<IRepository>();
            var syncRepo = repo.Sync;
            var jim = new JimApplication(repo, syncRepository: syncRepo);
            jim.CredentialProtection = sp.GetService<ICredentialProtectionService>();
            return jim;
        });

        // Factory
        services.AddSingleton<IJimApplicationFactory, JimApplicationFactory>();

        // Database notification listener — a single long-lived LISTEN connection (outside the pool)
        // that wakes the Scheduler the moment a Worker Task changes, rather than waiting for the
        // next polling cycle (issue #307)
        services.AddSingleton<IDatabaseNotificationListener>(_ =>
            new PostgresNotificationListener(JimDbContext.BuildListenerConnectionString()));

        // Scheduler hosted service
        services.AddHostedService<Scheduler>();
    })
    .Build();

// The exit code tells the container runtime, or systemd, whether the Scheduler stopped because it failed.
return await HostRunner.RunAsync(host);
