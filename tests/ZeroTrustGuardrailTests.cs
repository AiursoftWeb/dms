using System.CommandLine;
using System.Net;
using System.Reflection;
using System.Text.Json;
using Aiursoft.AiurProtocol.Exceptions;
using Aiursoft.AiurProtocol.Models;
using Aiursoft.CommandFramework;
using Aiursoft.DMS.Client;
using Aiursoft.DMS.Controllers;
using Aiursoft.DMS.Services.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Aiursoft.DMS.Tests;

[TestClass]
public sealed class ZeroTrustGuardrailTests
{
    [TestMethod]
    public void HumanDmsApiControllersMustAcceptHumanApiSchemesUnlessExplicitlySecretOnly()
    {
        var schemes = LocalApiAuthenticationDefaults.HumanApiSchemes
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.Ordinal);
        Assert.Contains(DmsKeyAuthenticationHandler.SchemeName, schemes);
        Assert.Contains(SshAuthenticationService.Scheme, schemes);

        // Secret controllers intentionally remain DmsKey-only; any other DmsHuman API controller must accept HumanApiSchemes.
        var secretOnlyControllers = new HashSet<string>(StringComparer.Ordinal)
        {
            nameof(BoxSecretsController),
            nameof(DatabaseSecretsController)
        };
        var anonymousDmsApiControllers = new HashSet<string>(StringComparer.Ordinal)
        {
            nameof(SshAuthenticationController)
        };

        var verifiedHumanSchemeControllers = new HashSet<string>(StringComparer.Ordinal);
        var verifiedSecretOnlyControllers = new HashSet<string>(StringComparer.Ordinal);

        var controllers = typeof(Startup).Assembly
            .GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false } && typeof(ControllerBase).IsAssignableFrom(type))
            .ToList();

        foreach (var controller in controllers)
        {
            var routeTemplates = controller.GetCustomAttributes<RouteAttribute>(inherit: true)
                .Select(attribute => attribute.Template.TrimStart('/'))
                .ToList();
            var isDmsHumanRoute = routeTemplates.Any(template =>
                template.StartsWith("api/v1/dms", StringComparison.OrdinalIgnoreCase));

            var controllerAuthorize = controller.GetCustomAttributes<AuthorizeAttribute>(inherit: true).ToList();
            var actionAuthorize = controller
                .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
                .SelectMany(method => method.GetCustomAttributes<AuthorizeAttribute>(inherit: true))
                .ToList();
            var allAuthorize = controllerAuthorize.Concat(actionAuthorize).ToList();
            var humanAuthorize = allAuthorize
                .Where(attribute => string.Equals(attribute.Policy, "DmsHuman", StringComparison.Ordinal))
                .ToList();

            if (isDmsHumanRoute && !anonymousDmsApiControllers.Contains(controller.Name))
            {
                Assert.IsTrue(humanAuthorize.Count > 0,
                    $"{controller.Name} is routed under api/v1/dms but does not declare [Authorize(..., Policy = \"DmsHuman\")].");
            }

            foreach (var authorize in humanAuthorize)
            {
                if (secretOnlyControllers.Contains(controller.Name))
                {
                    Assert.AreEqual(DmsKeyAuthenticationHandler.SchemeName, authorize.AuthenticationSchemes,
                        $"Secret controller {controller.Name} must remain restricted to {DmsKeyAuthenticationHandler.SchemeName}.");
                    verifiedSecretOnlyControllers.Add(controller.Name);
                }
                else
                {
                    Assert.AreEqual(LocalApiAuthenticationDefaults.HumanApiSchemes, authorize.AuthenticationSchemes,
                        $"Human API controller {controller.Name} must use LocalApiAuthenticationDefaults.HumanApiSchemes so --zero-trust SSH sessions work. " +
                        "If it intentionally handles raw secrets and must remain DmsKey-only, add it explicitly to secretOnlyControllers and add a 401 SSH-session integration test.");
                    verifiedHumanSchemeControllers.Add(controller.Name);
                }
            }
        }

        Assert.IsTrue(secretOnlyControllers.SetEquals(verifiedSecretOnlyControllers),
            "Secret-only controller allowlist must exactly match existing DmsKey-only DmsHuman controllers.");
        Assert.Contains(nameof(DmsApiController), verifiedHumanSchemeControllers);
        Assert.Contains(nameof(DmsArtifactsController), verifiedHumanSchemeControllers);
    }

    [TestMethod]
    public void AgentApiControllersMustRemainRestrictedToDmsKey()
    {
        var agentControllers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var controller in typeof(Startup).Assembly
                     .GetTypes()
                     .Where(type => type is { IsClass: true, IsAbstract: false } && typeof(ControllerBase).IsAssignableFrom(type)))
        {
            var agentAuthorize = controller.GetCustomAttributes<AuthorizeAttribute>(inherit: true)
                .Concat(controller.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
                    .SelectMany(method => method.GetCustomAttributes<AuthorizeAttribute>(inherit: true)))
                .Where(attribute => string.Equals(attribute.Policy, "DmsAgent", StringComparison.Ordinal))
                .ToList();

            foreach (var authorize in agentAuthorize)
            {
                Assert.AreEqual(DmsKeyAuthenticationHandler.SchemeName, authorize.AuthenticationSchemes,
                    $"Agent controller {controller.Name} must only accept {DmsKeyAuthenticationHandler.SchemeName}.");
                agentControllers.Add(controller.Name);
            }
        }

        Assert.Contains(nameof(AgentArtifactsController), agentControllers);
        Assert.Contains(nameof(AgentChannelController), agentControllers);
    }

    [TestMethod]
    public void DmsCommandHandlerFormatsEveryHttpStatusCodeConsistentlyAndNeverMasksHttpErrorsAsUnreachable()
    {
        var statuses = new[]
        {
            HttpStatusCode.BadRequest,
            HttpStatusCode.Unauthorized,
            HttpStatusCode.Forbidden,
            HttpStatusCode.NotFound,
            HttpStatusCode.Conflict,
            HttpStatusCode.Gone,
            HttpStatusCode.TooManyRequests,
            HttpStatusCode.InternalServerError,
            HttpStatusCode.BadGateway,
            HttpStatusCode.ServiceUnavailable
        };

        foreach (var status in statuses)
        {
            foreach (var zeroTrust in new[] { false, true })
            {
                var fromHttpClient = DmsCommandHandler.FormatError(
                    new HttpRequestException("Response status code does not indicate success.", null, status), zeroTrust);
                var fromAiurProtocol = DmsCommandHandler.FormatError(
                    new AiurHttpResponseException(status, "Protocol error"), zeroTrust);

                Assert.AreEqual(fromAiurProtocol, fromHttpClient,
                    $"HttpRequestException and AiurHttpResponseException diverged for HTTP {(int)status} (zeroTrust={zeroTrust}).");
                Assert.DoesNotContain("Cannot reach the Controller", fromHttpClient,
                    $"HTTP {(int)status} must never be masked as an unreachable Controller.");

                if (status == HttpStatusCode.Unauthorized)
                {
                    if (zeroTrust)
                        StringAssert.Contains(fromHttpClient, "SSH session authentication failed. Run 'dms login --zero-trust' again.");
                    else
                        StringAssert.Contains(fromHttpClient, "Authentication failed. Check your personal API Key and its expiry.");
                }
                else
                {
                    Assert.AreEqual($"Controller returned HTTP {(int)status} ({status}).", fromHttpClient);
                }
            }
        }

        // Only transport failures without an HTTP status code or cancellations should report an unreachable Controller.
        foreach (var zeroTrust in new[] { false, true })
        {
            Assert.AreEqual("Cannot reach the Controller. Check the endpoint and network connection.",
                DmsCommandHandler.FormatError(new HttpRequestException("Connection refused"), zeroTrust));
            Assert.AreEqual("Cannot reach the Controller. Check the endpoint and network connection.",
                DmsCommandHandler.FormatError(new TaskCanceledException("Timed out"), zeroTrust));
        }

        Assert.AreEqual("Custom server rejection.",
            DmsCommandHandler.FormatError(
                new AiurUnexpectedServerResponseException(
                    new AiurResponse { Code = Code.Unauthorized, Message = "Custom server rejection." },
                    new InvalidOperationException()),
                zeroTrust: true));
        Assert.AreEqual("Controller rejected the request.",
            DmsCommandHandler.FormatError(
                new AiurUnexpectedServerResponseException(
                    new AiurResponse { Code = Code.UnknownError, Message = null },
                    new InvalidOperationException()),
                zeroTrust: false));
        Assert.AreEqual("Local file or artifact transfer failed. Inspect the path, available space and artifact metadata.",
            DmsCommandHandler.FormatError(new IOException("disk full"), zeroTrust: true));
        Assert.AreEqual("The input or Controller response is not valid JSON.",
            DmsCommandHandler.FormatError(new JsonException("bad json"), zeroTrust: true));

        // Credentials must be redacted if they ever appear in an exception message.
        const string secretToken = "dmss_0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var redacted = DmsCommandHandler.FormatError(
            new ArgumentException($"Rejected credential {secretToken}."), zeroTrust: true, key: secretToken);
        Assert.AreEqual("Rejected credential [redacted].", redacted);
        Assert.DoesNotContain(secretToken, redacted);
    }

    [TestMethod]
    public void EveryExecutableCliCommandExposesZeroTrustOption()
    {
        var leaves = new List<(string Path, Command Command)>();
        var app = DmsCommandApp.Create();
        var root = (RootCommand)typeof(NestedCommandApp)
            .GetField("RootCommand", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(app)!;
        CollectLeaves(root, [], leaves);

        Assert.IsTrue(leaves.Count > 20, $"Expected DMS CLI leaf commands, found {leaves.Count}.");
        foreach (var (path, command) in leaves)
        {
            Assert.IsTrue(command.Options.Any(option => option.Name == "--zero-trust"),
                $"CLI command 'dms {path}' must expose '--zero-trust'.");
        }
    }

    private static void CollectLeaves(Command command, IReadOnlyList<string> prefix, List<(string Path, Command Command)> leaves)
    {
        if (command.Subcommands.Count == 0)
        {
            leaves.Add((string.Join(' ', prefix), command));
            return;
        }

        foreach (var child in command.Subcommands)
            CollectLeaves(child, [.. prefix, child.Name], leaves);
    }
}
