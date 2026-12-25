using System.Collections.Concurrent;
using System.Text.Json;
using Aiursoft.DMS.Client;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Workflows;
using Aiursoft.DMS.Workflows.Operations;

namespace Aiursoft.DMS.Tests;

[TestClass]
public class StatHubWorkflowTests
{
    private static StatHubPaths CreateTempPaths(out string root)
    {
        root = Directory.CreateTempSubdirectory("dms-stathub-test-").FullName;
        return new StatHubPaths(
            ToolPath: Path.Combine(root, "opt-stathub"),
            SystemdDirectory: Path.Combine(root, "systemd"),
            ConfigDirectory: Path.Combine(root, "config"),
            MotdPath: Path.Combine(root, "etc", "motd"));
    }

    private static MachineWorkflowContext CreateContext(AgentEnvironment agent, ConcurrentQueue<WorkflowEvent> events)
    {
        var registry = new MachineWorkflowRegistry();
        return new MachineWorkflowContext(Guid.NewGuid(), null, e =>
        {
            events.Enqueue(e);
            return Task.CompletedTask;
        }, agent, registry);
    }

    [TestMethod]
    [DataRow("https://stathub.aiursoft.com")]
    [DataRow("https://stathub.aiursoft.com/")]
    [DataRow("https://stathub.internal.example.com:8443")]
    public void StatHubInstallAcceptsValidHttpsUrls(string url)
    {
        var json = OperationsWorkflows.StatHubInstall.Serialize(new StatHubInstallInput(url, ResetClientId: true));
        var parsed = OperationsWorkflows.StatHubInstall.ReadInput(json);
        Assert.AreEqual(url, parsed.Server);
        Assert.IsTrue(parsed.ResetClientId);
        Assert.IsFalse(parsed.NormalizedServer().EndsWith('/'));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("http://stathub.aiursoft.com")]
    [DataRow("https://user:pass@stathub.aiursoft.com")]
    [DataRow("https://stathub.aiursoft.com?foo=bar")]
    [DataRow("https://stathub.aiursoft.com#frag")]
    [DataRow("https://stathub.aiursoft.com\" && rm -rf /")]
    [DataRow("https://stathub.aiursoft.com\nExecStart=/bin/sh")]
    public void StatHubInstallRejectsUnsafeOrNonHttpsUrls(string badUrl)
    {
        Assert.Throws<ArgumentException>(() =>
            OperationsWorkflows.StatHubInstall.Serialize(new StatHubInstallInput(badUrl)));
    }

    [TestMethod]
    public void StatHubUninstallRequiresExactConfirmationAndRejectsUnknownFields()
    {
        Assert.Throws<ArgumentException>(() =>
            OperationsWorkflows.StatHubUninstall.Serialize(new StatHubUninstallInput("yes")));
        Assert.Throws<ArgumentException>(() =>
            OperationsWorkflows.StatHubUninstall.Serialize(new StatHubUninstallInput("")));
        Assert.Throws<JsonException>(() =>
            OperationsWorkflows.StatHubInstall.ReadInput("{\"Server\":\"https://stathub.aiursoft.com\",\"Extra\":1}"));
        Assert.IsTrue(OperationsWorkflows.StatHubUninstall.SingleMachineOnly);
    }

    [TestMethod]
    public async Task StatHubInstallStatusAndUninstallFullLifecycleWorksIdempotently()
    {
        Assert.AreEqual(RiskLevel.Low, OperationsWorkflows.StatHubStatus.Risk);
        Assert.AreEqual(RiskLevel.High, OperationsWorkflows.StatHubInstall.Risk);
        Assert.AreEqual(RiskLevel.High, OperationsWorkflows.StatHubUninstall.Risk);

        var paths = CreateTempPaths(out var root);
        try
        {
            Directory.CreateDirectory(paths.ConfigDirectory);
            await File.WriteAllTextAsync(paths.ConfigFilePath, "ClientId=436c3fce3ba344cf897e9b23e9b023b6\n");

            List<NativeCommand> commands = [];
            var serviceActive = false;
            var timerActive = false;
            var host = new OperationHost(native: (cmd, _) =>
            {
                commands.Add(cmd);
                if (cmd.Executable == "/usr/bin/dotnet" && cmd.Arguments.Contains("install"))
                {
                    Directory.CreateDirectory(paths.ToolPath);
                    File.WriteAllText(paths.BinaryPath, "binary");
                    return Task.FromResult(new NativeResult(0, "Tool 'aiursoft.stathub.client' (version '10.1.3') was successfully installed.\n", ""));
                }

                if (cmd.Executable == "/usr/bin/dotnet" && cmd.Arguments.Contains("list"))
                {
                    return Task.FromResult(new NativeResult(0,
                        "Package Id               Version      Commands\n" +
                        "----------------------------------------------------\n" +
                        "aiursoft.stathub.client  10.1.3       stathub-client\n",
                        ""));
                }

                if (cmd.Executable == "systemctl" && cmd.Arguments.Contains("restart") && cmd.Arguments.Contains("stathub.service"))
                {
                    serviceActive = true;
                    return Task.FromResult(new NativeResult(0, "", ""));
                }

                if (cmd.Executable == "systemctl" && cmd.Arguments.Contains("enable") && cmd.Arguments.Contains("stathub-update.timer"))
                {
                    timerActive = true;
                    return Task.FromResult(new NativeResult(0, "", ""));
                }

                if (cmd.Executable == "systemctl" && cmd.Arguments.Contains("stop"))
                {
                    if (cmd.Arguments.Contains("stathub.service")) serviceActive = false;
                    if (cmd.Arguments.Contains("stathub-update.timer")) timerActive = false;
                    return Task.FromResult(new NativeResult(0, "", ""));
                }

                if (cmd.Executable == "systemctl" && cmd.Arguments.Contains("show"))
                {
                    var isService = cmd.Arguments.Contains("stathub.service");
                    var active = isService ? serviceActive : timerActive;
                    return Task.FromResult(new NativeResult(0,
                        $"LoadState={(active ? "loaded" : "not-found")}\n" +
                        $"ActiveState={(active ? "active" : "inactive")}\n" +
                        $"SubState={(active ? "running" : "dead")}\n" +
                        $"UnitFileState={(active ? "enabled" : "")}\n",
                        ""));
                }

                return Task.FromResult(new NativeResult(0, "", ""));
            });

            var agent = new AgentEnvironment(Guid.NewGuid(), "1.0.0", 0, 0, Operations: host);
            var events = new ConcurrentQueue<WorkflowEvent>();

            // 1. Install (preserves existing ClientId by default)
            var installResult = await StatHubOperations.InstallCoreAsync(
                CreateContext(agent, events),
                new StatHubInstallInput("https://stathub.aiursoft.com/"),
                agent,
                paths,
                CancellationToken.None);

            Assert.IsTrue(installResult.Complete);
            Assert.IsTrue(commands.Any(c => c.Arguments.Contains("pcp") && c.Arguments.Contains("dotnet10")));
            Assert.IsTrue(commands.Any(c => c.Executable == "systemctl" && c.Arguments.Contains("daemon-reload")));
            Assert.IsTrue(File.Exists(paths.ServiceUnitPath));
            Assert.IsTrue(File.Exists(paths.UpdateServiceUnitPath));
            Assert.IsTrue(File.Exists(paths.UpdateTimerUnitPath));
            Assert.IsTrue(File.Exists(paths.ConfigFilePath), "Existing config.conf should be preserved when ResetClientId is false.");

            // 2. Status readback
            var statusResult = await StatHubOperations.StatusCoreAsync(
                CreateContext(agent, events),
                agent,
                paths,
                CancellationToken.None);

            Assert.IsTrue(statusResult.Complete);
            var facts = statusResult.Facts!.Value;
            Assert.IsTrue(facts.GetProperty("Installed").GetBoolean());
            Assert.AreEqual("10.1.3", facts.GetProperty("ClientVersion").GetString());
            Assert.AreEqual("https://stathub.aiursoft.com", facts.GetProperty("ServerUrl").GetString());
            Assert.AreEqual("436c3fce3ba344cf897e9b23e9b023b6", facts.GetProperty("ClientId").GetString());
            Assert.AreEqual("active", facts.GetProperty("ServiceActiveState").GetString());
            Assert.AreEqual("active", facts.GetProperty("UpdateTimerActiveState").GetString());

            // 3. Uninstall removes units, binary, and config
            var uninstallResult = await StatHubOperations.UninstallCoreAsync(
                CreateContext(agent, events),
                new StatHubUninstallInput(StatHubUninstallInput.RequiredConfirmation),
                agent,
                paths,
                CancellationToken.None);

            Assert.IsTrue(uninstallResult.Complete);
            Assert.IsFalse(File.Exists(paths.ServiceUnitPath));
            Assert.IsFalse(Directory.Exists(paths.ToolPath));
            Assert.IsFalse(Directory.Exists(paths.ConfigDirectory));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task CliHelpExposesStatHubCommands()
    {
        var cli = DmsCommandApp.Create();

        var statusHelp = await cli.TestRunAsync(["machine", "stathub", "status", "--help"]);
        Assert.AreEqual(0, statusHelp.ProgramReturn, statusHelp.StdErr);

        var installHelp = await cli.TestRunAsync(["machine", "stathub", "install", "--help"]);
        Assert.AreEqual(0, installHelp.ProgramReturn, installHelp.StdErr);
        StringAssert.Contains(installHelp.StdOut, "--server");
        StringAssert.Contains(installHelp.StdOut, "--reset-client-id");

        var uninstallHelp = await cli.TestRunAsync(["machine", "stathub", "uninstall", "--help"]);
        Assert.AreEqual(0, uninstallHelp.ProgramReturn, uninstallHelp.StdErr);
        StringAssert.Contains(uninstallHelp.StdOut, "--confirm");
    }
}
