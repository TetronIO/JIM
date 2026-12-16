// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using JIM.Models.Core;
using JIM.Models.Security;
using JIM.Web.Authentication;
using JIM.Web.Controllers.Api;
using JIM.Web.Models.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NUnit.Framework;

namespace JIM.Web.Api.Tests;

/// <summary>
/// <c>POST /api/v1/auth/sso-configuration-test</c> (#3151): for administrators only, it reports every check in English,
/// and never returns the secret it was given.
/// </summary>
[TestFixture]
public class AuthControllerSsoConfigurationTestTests
{
    private const string Secret = "a-proposed-secret-9f3c";

    [Test]
    public void TestSsoConfiguration_IsAPostForAdministratorsOnly()
    {
        var method = typeof(AuthController).GetMethod(nameof(AuthController.TestSsoConfigurationAsync))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(method.GetCustomAttribute<HttpPostAttribute>()?.Template, Is.EqualTo("sso-configuration-test"));
            Assert.That(method.GetCustomAttribute<AuthorizeAttribute>()?.Roles, Is.EqualTo("Administrator"));
            Assert.That(method.GetCustomAttribute<AllowAnonymousAttribute>(), Is.Null);
        }
    }

    [Test]
    public async Task TestSsoConfigurationAsync_ReportsEveryCheckInEnglishAsync()
    {
        var dto = await TestAsync(new SsoConfigurationTestRequest { ClientId = "" });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(dto.Passed, Is.False);
            Assert.That(dto.Checks.Select(c => c.Check), Is.EqualTo(Enum.GetValues<SsoConfigurationCheckKind>()));
            var required = dto.Checks.Single(c => c.Check == SsoConfigurationCheckKind.RequiredValues);
            Assert.That(required.Outcome, Is.EqualTo(SsoConfigurationCheckOutcome.Failed));
            Assert.That(required.Settings, Is.EqualTo(new[] { Constants.Config.SsoClientId }));
            Assert.That(required.Summary, Is.EqualTo("1 required setting has no value."));
            Assert.That(required.Fix, Is.Not.Null.And.Not.Empty);
            Assert.That(dto.FailedCount, Is.EqualTo(dto.Checks.Count(c => c.Outcome == SsoConfigurationCheckOutcome.Failed)));
        }
    }

    [Test]
    public async Task TestSsoConfigurationAsync_NeverReturnsTheSecretAsync()
    {
        var dto = await TestAsync(new SsoConfigurationTestRequest { Secret = Secret });

        Assert.That(JsonSerializer.Serialize(dto), Does.Not.Contain(Secret));
    }

    [Test]
    public async Task TestSsoConfigurationAsync_NoBody_IsABadRequestAsync()
    {
        var result = await CreateController().TestSsoConfigurationAsync(null, CreateTester(), CancellationToken.None);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
    }

    [Test]
    public void SsoConfigurationTestRequest_LimitsEveryValueItTakes()
    {
        var unbounded = typeof(SsoConfigurationTestRequest).GetProperties()
            .Where(p => p.GetCustomAttribute<System.ComponentModel.DataAnnotations.StringLengthAttribute>() == null)
            .Select(p => p.Name);

        Assert.That(unbounded, Is.Empty);
    }

    private static async Task<SsoConfigurationTestDto> TestAsync(SsoConfigurationTestRequest request)
    {
        var result = await CreateController().TestSsoConfigurationAsync(request, CreateTester(), CancellationToken.None);
        return (SsoConfigurationTestDto)((OkObjectResult)result).Value!;
    }

    private static AuthController CreateController() => new();

    private static SsoConfigurationTester CreateTester()
    {
        var running = new Dictionary<string, string?>
        {
            [Constants.Config.SsoAuthority] = "https://idp.example.com/realms/jim",
            [Constants.Config.SsoClientId] = "jim-portal",
            [Constants.Config.SsoSecret] = "running-secret",
            [Constants.Config.SsoClaimType] = "sub",
            [Constants.Config.SsoMvAttribute] = "Subject Identifier",
            [Constants.Config.SsoInitialAdmin] = "admin"
        };
        return new SsoConfigurationTester(() => new NotFoundHandler(), _ => Task.FromResult<MetaverseAttribute?>(null), name => running.GetValueOrDefault(name));
    }

    /// <summary>An identity provider with nothing published.</summary>
    private sealed class NotFoundHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
