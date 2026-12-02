// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System;
using JIM.Application.Diagnostics;
using JIM.Connectors;
using NUnit.Framework;

namespace JIM.Worker.Tests;

/// <summary>
/// Global test setup that runs once for all tests in this assembly.
/// Enables performance diagnostics for all tests, and registers the built-in Connectors' message catalogues so a
/// Connector's message reads in its English whichever fixture runs first (in a host, <c>JimApplication</c> registers them).
/// </summary>
[SetUpFixture]
public class GlobalTestSetup
{
    private static DiagnosticListener? _diagnosticListener;

    [OneTimeSetUp]
    public void GlobalSetup()
    {
        BuiltInConnectorCatalogues.EnsureRegistered();

        // Enable diagnostics with a 50ms threshold for tests (lower than production 100ms)
        // This helps identify even moderately slow operations during testing
        _diagnosticListener = Diagnostics.EnableLogging(slowOperationThresholdMs: 50);

        Console.WriteLine("═══════════════════════════════════════════════════════════");
        Console.WriteLine("🔍 Performance Diagnostics ENABLED for JIM.Worker.Tests");
        Console.WriteLine("   Slow operation threshold: 50ms");
        Console.WriteLine("═══════════════════════════════════════════════════════════");
    }

    [OneTimeTearDown]
    public void GlobalTearDown()
    {
        _diagnosticListener?.Dispose();
        Console.WriteLine("═══════════════════════════════════════════════════════════");
        Console.WriteLine("🔍 Performance Diagnostics DISABLED");
        Console.WriteLine("═══════════════════════════════════════════════════════════");
    }
}
