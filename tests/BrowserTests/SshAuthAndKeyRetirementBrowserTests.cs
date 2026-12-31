using System.Diagnostics;
using System.Text.RegularExpressions;
using Aiursoft.DMS.Configuration;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Entities;
using Aiursoft.DMS.Services.Authentication;
using Aiursoft.DMS.Services.Dms;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using static Microsoft.Playwright.Assertions;

namespace Aiursoft.DMS.Tests.BrowserTests;

public abstract class SshCliBrowserTestBase : BrowserTestBase
{
    private readonly List<string> _pageErrors = [];
    private readonly List<string> _consoleErrors = [];
    private bool _suppressHttp403ConsoleError;

    [TestInitialize]
    public override async Task CreateServer()
    {
        await base.CreateServer();

        var audience = new UriBuilder(Http.BaseAddress!) { Scheme = "https", Port = Http.BaseAddress!.Port }.Uri.AbsoluteUri;
        using (var scope = Server!.Services.CreateScope())
        {
            var monitor = scope.ServiceProvider.GetRequiredService<IOptionsMonitor<SshAuthenticationOptions>>();
            monitor.CurrentValue.Audience = audience;
        }

        Page.PageError += (_, message) => _pageErrors.Add(message);
        Page.Response += (_, response) =>
        {
            if (response.Status < 400) return;
            if (_suppressHttp403ConsoleError && response.Status == 403) return;
            var path = new Uri(response.Url).AbsolutePath;
            // TestBase shares one process-wide InMemory database across tests while giving each test
            // an isolated Storage:Path, so previously updated branding/avatar paths under /download/
            // (or uncopied layout icons) can 404 in browser chrome without indicating a page defect.
            if (response.Status == 404 &&
                (path is "/logo.svg" or "/favicon.svg" || path.StartsWith("/download/", StringComparison.Ordinal)))
            {
                return;
            }
            _consoleErrors.Add($"HTTP {response.Status} {response.Request.Method} {response.Url}");
        };
        Page.Console += (_, message) =>
        {
            if (message.Type != "error") return;
            if (message.Text.Contains("Failed to load resource", StringComparison.Ordinal)) return;
            _consoleErrors.Add(message.Text);
        };
    }

    protected void AssertNoBrowserErrors()
    {
        Assert.IsEmpty(_pageErrors, $"Uncaught JS page errors: {string.Join("; ", _pageErrors)}");
        Assert.IsEmpty(_consoleErrors, $"Browser console errors: {string.Join("; ", _consoleErrors)}");
    }

    protected async Task<(string UserName, string Email, string Password)> CreateBrowserTestUserAsync(bool grantAdminRole)
    {
        var userName = "browser-" + Guid.NewGuid().ToString("N")[..10];
        var email = $"{userName}@example.test";
        const string password = "Browser-Password-123!";
        using var scope = Server!.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
        var user = new User
        {
            UserName = userName,
            Email = email,
            DisplayName = $"Browser {userName}"
        };
        var created = await users.CreateAsync(user, password);
        Assert.IsTrue(created.Succeeded, string.Join("; ", created.Errors.Select(e => e.Description)));
        if (grantAdminRole)
        {
            var added = await users.AddToRoleAsync(user, "Administrators");
            Assert.IsTrue(added.Succeeded, string.Join("; ", added.Errors.Select(e => e.Description)));
        }
        return (userName, email, password);
    }

    protected async Task SignInThroughBrowserAsync(string emailOrUserName, string password, string targetPath)
    {
        var response = await Page.GotoAsync(targetPath);
        Assert.IsNotNull(response);
        Assert.IsTrue(response.Ok, $"{targetPath}: HTTP {response.Status}");
        await Expect(Page).ToHaveURLAsync(new Regex("/Account/Login\\?", RegexOptions.IgnoreCase));

        var form = Page.Locator("form").Filter(new() { Has = Page.Locator("#EmailOrUserName") });
        await form.Locator("#EmailOrUserName").FillAsync(emailOrUserName);
        await form.Locator("#Password").FillAsync(password);
        await form.Locator("button[type=submit]").ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex(Regex.Escape(targetPath) + "(?:\\?.*)?$", RegexOptions.IgnoreCase));
    }

    protected async Task NavigateOkAsync(string path)
    {
        var response = await Page.GotoAsync(path);
        Assert.IsNotNull(response);
        Assert.IsTrue(response.Ok, $"{path}: HTTP {response.Status}");
    }

    protected async Task AssertForbiddenNavigationAsync(string path)
    {
        _suppressHttp403ConsoleError = true;
        try
        {
            var response = await Page.GotoAsync(path);
            Assert.IsNotNull(response);
            Assert.AreEqual(403, response.Status, $"Expected HTTP 403 for {path}, got {response.Status}.");
        }
        finally
        {
            _suppressHttp403ConsoleError = false;
        }
    }

    protected static async Task<(string PrivateKeyPath, string PublicKey)> GenerateEd25519KeyPairAsync(string directory, string name = "identity")
    {
        var privateKeyPath = Path.Combine(directory, name);
        await RunSshKeygenAsync("-q", "-t", "ed25519", "-N", "", "-f", privateKeyPath);
        var publicKey = (await File.ReadAllTextAsync(privateKeyPath + ".pub")).Trim();
        return (privateKeyPath, publicKey);
    }

    protected static async Task<string> SignRegistrationChallengeAsync(string privateKeyPath, Guid pendingKeyId, string directory)
    {
        var messagePath = Path.Combine(directory, $"reg-{pendingKeyId:N}.msg");
        await File.WriteAllTextAsync(messagePath, PersonalSshKeys.Challenge(pendingKeyId));
        await RunSshKeygenAsync("-Y", "sign", "-n", PersonalSshKeys.SignatureNamespace, "-f", privateKeyPath, messagePath);
        return await File.ReadAllTextAsync(messagePath + ".sig");
    }

    protected static async Task RunSshKeygenAsync(params string[] args)
    {
        var start = new ProcessStartInfo("/usr/bin/ssh-keygen")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.AreEqual(0, process.ExitCode, await error);
    }

    protected static async Task<(int Code, string Output, string Error)> RunCliAsync(
        string homeDirectory,
        string[] arguments,
        string input = "",
        Dictionary<string, string>? environment = null)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "Aiursoft.DMS.sln"))) root = root.Parent;
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        start.ArgumentList.Add(Path.Combine(root!.FullName, "src", "Aiursoft.DMS.Client", "bin", configuration, "net10.0", "dms.dll"));
        foreach (var argument in arguments) start.ArgumentList.Add(argument);

        start.Environment["HOME"] = homeDirectory;
        start.Environment["USERPROFILE"] = homeDirectory;
        start.Environment["DOTNET_CLI_HOME"] = homeDirectory;
        start.Environment.Remove("DMS_SERVER");
        start.Environment.Remove("DMS_API_KEY");
        start.Environment.Remove("DMS_SSH_IDENTITY");
        if (environment != null)
        {
            foreach (var entry in environment) start.Environment[entry.Key] = entry.Value;
        }

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(input);
        process.StandardInput.Close();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        return (process.ExitCode, await output, await error);
    }
}

[TestClass]
public sealed class SshKeyLifecycleAndCliBrowserTests : SshCliBrowserTestBase
{
    protected override string[] ServerArguments =>
    [
        "--environment=Development",
        "AppSettings:AuthProvider=Local",
        "Dms:SshAuthentication:Enabled=true",
        "Dms:SshAuthentication:Audience=https://localhost/",
        "Dms:PersonalApiKeys:Disabled=false"
    ];

    [TestMethod]
    public async Task BrowserRegistersVerifiesSshKeyCliAuthenticatesAndBrowserRevocationBlocksCli()
    {
        var workdir = Directory.CreateTempSubdirectory("dms-browser-ssh-");
        var cliHome = Directory.CreateDirectory(Path.Combine(workdir.FullName, "cli-home")).FullName;
        try
        {
            var (privateKeyPath, publicKey) = await GenerateEd25519KeyPairAsync(workdir.FullName);
            var (userName, userEmail, userPassword) = await CreateBrowserTestUserAsync(grantAdminRole: true);

            // 1. Browser login -> /SshKeys -> /SshKeys/Add
            await SignInThroughBrowserAsync(userEmail, userPassword, "/SshKeys");
            await Expect(Page.Locator("a[href='/SshKeys/Add']")).ToBeVisibleAsync();
            await Page.Locator("a[href='/SshKeys/Add']").ClickAsync();
            await Expect(Page).ToHaveURLAsync(new Regex("/SshKeys/Add$", RegexOptions.IgnoreCase));

            await Page.Locator("#name").FillAsync("Browser E2E Laptop");
            await Page.Locator("#publicKey").FillAsync(publicKey);
            await Page.Locator("main form button[type=submit]").ClickAsync();
            await Expect(Page).ToHaveURLAsync(new Regex("/SshKeys/Verify/[0-9a-f-]+$", RegexOptions.IgnoreCase));

            var verifyMatch = Regex.Match(Page.Url, @"/SshKeys/Verify/([0-9a-f-]+)$", RegexOptions.IgnoreCase);
            Assert.IsTrue(verifyMatch.Success, $"Unexpected verify URL: {Page.Url}");
            var pendingKeyId = Guid.Parse(verifyMatch.Groups[1].Value);

            // 2. Verify countdown JS and Bootstrap tab switching work in browser
            var countdown = Page.Locator("[data-countdown]");
            await Expect(countdown).ToBeVisibleAsync();
            await Expect(countdown).ToHaveTextAsync(new Regex(@"^\d{2}:\d{2}$"));
            await Expect(Page.Locator("#file-pane")).ToBeVisibleAsync();
            await Page.Locator("#yubikey-tab").ClickAsync();
            await Expect(Page.Locator("#yubikey-pane")).ToBeVisibleAsync();
            await Page.Locator("#file-tab").ClickAsync();
            await Expect(Page.Locator("#file-pane")).ToBeVisibleAsync();

            // 3. Invalid signature shows warning alert without losing pending verification
            await Page.Locator("#signature").FillAsync("not-a-valid-signature");
            await Page.Locator("form button.btn-primary[type=submit]").ClickAsync();
            await Expect(Page.Locator(".alert-warning")).ToBeVisibleAsync();

            // 4. Real ssh-keygen signature completes verification and lists key on /SshKeys
            var signature = await SignRegistrationChallengeAsync(privateKeyPath, pendingKeyId, workdir.FullName);
            await Page.Locator("#signature").FillAsync(signature);
            await Page.Locator("form button.btn-primary[type=submit]").ClickAsync();
            await Expect(Page).ToHaveURLAsync(new Regex($"/SshKeys/Success/{pendingKeyId:D}$", RegexOptions.IgnoreCase));
            await Expect(Page.Locator("main h1")).ToContainTextAsync("SSH public key added");
            await Page.Locator("main a[href='/SshKeys']").ClickAsync();
            await Expect(Page).ToHaveURLAsync(new Regex("/SshKeys$", RegexOptions.IgnoreCase));
            await Expect(Page.Locator("main")).ToContainTextAsync("Browser E2E Laptop");
            await Expect(Page.Locator("main")).ToContainTextAsync("1 / 3");

            // 5. /Dashboard/CliSetup reflects SSH-first onboarding and links to both SSH keys and legacy API keys
            await NavigateOkAsync("/Dashboard/CliSetup");
            await Expect(Page.Locator("main a[href='/SshKeys']")).ToBeVisibleAsync();
            await Expect(Page.Locator("main a[href='/DmsAccess/Keys']")).ToBeVisibleAsync();
            await Expect(Page.Locator("main")).ToContainTextAsync("dms login --dms-server-endpoint");

            // 6. Real `dms` CLI logs in with the browser-registered SSH key and runs commands
            var endpoint = Http.BaseAddress!.ToString();
            var login = await RunCliAsync(cliHome, ["login", "--dms-server-endpoint", endpoint, "--identity", privateKeyPath]);
            Assert.AreEqual(0, login.Code, login.Error);

            var whoami = await RunCliAsync(cliHome, ["access", "whoami"]);
            Assert.AreEqual(0, whoami.Code, whoami.Error);
            StringAssert.Contains(whoami.Output, userName);

            var machines = await RunCliAsync(cliHome, ["machine", "list"]);
            Assert.AreEqual(0, machines.Code, machines.Error);

            // 7. Browser revokes the SSH key -> CLI immediately loses access
            await NavigateOkAsync("/SshKeys");
            await Page.Locator("form[action='/SshKeys/Revoke'] button[type=submit]").ClickAsync();
            await Expect(Page).ToHaveURLAsync(new Regex("/SshKeys$", RegexOptions.IgnoreCase));
            await Expect(Page.Locator("body")).ToContainTextAsync("0 / 3");

            var afterRevoke = await RunCliAsync(cliHome, ["access", "whoami"]);
            Assert.AreEqual(1, afterRevoke.Code);
            StringAssert.Contains(afterRevoke.Error, "SSH session authentication failed");

            AssertNoBrowserErrors();
        }
        finally
        {
            workdir.Delete(recursive: true);
        }
    }
}

[TestClass]
public sealed class PersonalApiKeyGlobalDisableBrowserTests : SshCliBrowserTestBase
{
    protected override string[] ServerArguments =>
    [
        "--environment=Development",
        "AppSettings:AuthProvider=Local",
        "Dms:SshAuthentication:Enabled=true",
        "Dms:SshAuthentication:Audience=https://localhost/",
        "Dms:PersonalApiKeys:Disabled=true"
    ];

    [TestMethod]
    public async Task BrowserAndCliEnforceGlobalRetirementWhilePreservingSshAuthAndLegacyRevocation()
    {
        var workdir = Directory.CreateTempSubdirectory("dms-browser-retire-global-");
        var cliHome = Directory.CreateDirectory(Path.Combine(workdir.FullName, "cli-home")).FullName;
        try
        {
            var (privateKeyPath, publicKey) = await GenerateEd25519KeyPairAsync(workdir.FullName);
            var parsed = SshPublicKey.Parse(publicKey);
            var (userName, userEmail, userPassword) = await CreateBrowserTestUserAsync(grantAdminRole: true);

            Guid legacyKeyId;
            string legacyRawKey;
            using (var scope = Server!.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
                var actor = await db.Users.SingleAsync(u => u.Email == userEmail);

                legacyRawKey = DmsKeyAuthenticationHandler.CreateKey(machine: false);
                var legacyKey = new PersonalApiKey
                {
                    UserId = actor.Id,
                    Name = "Legacy Workstation Key",
                    KeyHash = DmsKeyAuthenticationHandler.Hash(legacyRawKey),
                    Prefix = legacyRawKey[..15],
                    CreatedAt = DateTime.UtcNow,
                    ExpiresAt = DateTime.UtcNow.AddDays(30)
                };
                db.PersonalApiKeys.Add(legacyKey);
                db.PersonalSshKeys.Add(new PersonalSshKey
                {
                    UserId = actor.Id,
                    Name = "Admin SSH Key",
                    PublicKey = parsed.Key,
                    Fingerprint = parsed.Fingerprint,
                    Slot = 1,
                    VerifiedAt = DateTime.UtcNow
                });
                await db.SaveChangesAsync();
                legacyKeyId = legacyKey.Id;
            }

            // 1. Browser /DmsAccess/Keys shows retirement notice, hides Create/Edit/Use, search JS works, links to /SshKeys
            await SignInThroughBrowserAsync(userEmail, userPassword, "/DmsAccess/Keys");
            await Expect(Page.Locator(".alert-warning")).ToBeVisibleAsync();
            await Expect(Page.Locator("a[href='/DmsAccess/CreateKey']")).ToHaveCountAsync(0);
            await Expect(Page.Locator($"a[href='/DmsAccess/EditKey/{legacyKeyId:D}']")).ToHaveCountAsync(0);
            await Expect(Page.Locator($"a[href='/DmsAccess/KeyUsage/{legacyKeyId:D}']")).ToHaveCountAsync(0);
            await Expect(Page.Locator("tr[data-key-row]")).ToHaveCountAsync(1);

            await Page.Locator("#api-keys-search").FillAsync("no-such-key");
            await Expect(Page.Locator("#api-keys-empty-filter")).ToBeVisibleAsync();
            await Page.Locator("#api-keys-clear-filters").ClickAsync();
            await Expect(Page.Locator("tr[data-key-row]")).ToBeVisibleAsync();

            await Page.Locator(".alert-warning a[href='/SshKeys']").ClickAsync();
            await Expect(Page).ToHaveURLAsync(new Regex("/SshKeys$", RegexOptions.IgnoreCase));

            // 2. Direct visit to /DmsAccess/KeyUsage/{id} hides Edit & legacy commands, offers Revoke and /SshKeys link
            await NavigateOkAsync($"/DmsAccess/KeyUsage/{legacyKeyId:D}");
            await Expect(Page.Locator(".alert-warning")).ToBeVisibleAsync();
            await Expect(Page.Locator($"a[href='/DmsAccess/EditKey/{legacyKeyId:D}']")).ToHaveCountAsync(0);
            await Expect(Page.Locator($"a[href='/DmsAccess/DeleteKey/{legacyKeyId:D}']")).ToBeVisibleAsync();
            await Expect(Page.Locator("code", new() { HasText = "YOUR_API_KEY" })).ToHaveCountAsync(0);

            // 3. /Dashboard/CliSetup shows SSH setup and hides API keys onboarding button
            await NavigateOkAsync("/Dashboard/CliSetup");
            await Expect(Page.Locator("main a[href='/SshKeys']")).ToBeVisibleAsync();
            await Expect(Page.Locator("main a[href='/DmsAccess/Keys']")).ToHaveCountAsync(0);

            // 4. Direct navigation to CreateKey and EditKey returns HTTP 403
            await AssertForbiddenNavigationAsync("/DmsAccess/CreateKey");
            await AssertForbiddenNavigationAsync($"/DmsAccess/EditKey/{legacyKeyId:D}");

            // 5. Real CLI: legacy API key login & DMS_API_KEY are rejected, while default SSH login works
            var endpoint = Http.BaseAddress!.ToString();
            var legacyLogin = await RunCliAsync(cliHome, ["login", "--legacy-api-key", "--dms-server-endpoint", endpoint], $"{legacyRawKey}\n");
            Assert.AreEqual(1, legacyLogin.Code);
            Assert.IsFalse(File.Exists(Path.Combine(cliHome, ".DMS", "auth.json")));

            var envApiKey = await RunCliAsync(cliHome, ["access", "whoami"], environment: new Dictionary<string, string>
            {
                ["DMS_SERVER"] = endpoint,
                ["DMS_API_KEY"] = legacyRawKey
            });
            Assert.AreEqual(1, envApiKey.Code);

            var sshLogin = await RunCliAsync(cliHome, ["login", "--dms-server-endpoint", endpoint, "--identity", privateKeyPath]);
            Assert.AreEqual(0, sshLogin.Code, sshLogin.Error);

            var sshWhoami = await RunCliAsync(cliHome, ["access", "whoami"]);
            Assert.AreEqual(0, sshWhoami.Code, sshWhoami.Error);
            StringAssert.Contains(sshWhoami.Output, userName);

            // Failed legacy login attempt does not disturb the saved SSH session
            var failedLegacyAgain = await RunCliAsync(cliHome, ["login", "--legacy-api-key", "--dms-server-endpoint", endpoint], $"{legacyRawKey}\n");
            Assert.AreEqual(1, failedLegacyAgain.Code);
            var sshStillWorks = await RunCliAsync(cliHome, ["access", "whoami"]);
            Assert.AreEqual(0, sshStillWorks.Code, sshStillWorks.Error);

            // 6. Browser revokes the legacy key through the confirmation page
            await NavigateOkAsync("/DmsAccess/Keys");
            await Page.Locator($"a[href='/DmsAccess/DeleteKey/{legacyKeyId:D}']").ClickAsync();
            await Expect(Page).ToHaveURLAsync(new Regex($"/DmsAccess/DeleteKey/{legacyKeyId:D}$", RegexOptions.IgnoreCase));
            await Page.Locator("main form button[type=submit]").ClickAsync();
            await Expect(Page).ToHaveURLAsync(new Regex("/DmsAccess/Keys$", RegexOptions.IgnoreCase));
            await Expect(Page.Locator(".alert-success")).ToBeVisibleAsync();
            await Expect(Page.Locator("a[href='/DmsAccess/CreateKey']")).ToHaveCountAsync(0);
            await Expect(Page.Locator(".card-body a[href='/SshKeys']")).ToBeVisibleAsync();

            using (var scope = Server.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
                Assert.IsFalse(await db.PersonalApiKeys.AnyAsync(k => k.Id == legacyKeyId));
            }

            AssertNoBrowserErrors();
        }
        finally
        {
            workdir.Delete(recursive: true);
        }
    }
}

[TestClass]
public sealed class PersonalApiKeyRoleDisableBrowserTests : SshCliBrowserTestBase
{
    protected override string[] ServerArguments =>
    [
        "--environment=Development",
        "AppSettings:AuthProvider=Local",
        "Dms:SshAuthentication:Enabled=true",
        "Dms:SshAuthentication:Audience=https://localhost/",
        "Dms:PersonalApiKeys:Disabled=false",
        "Dms:PersonalApiKeys:DisabledRoles:0=administrators"
    ];

    [TestMethod]
    public async Task BrowserAndCliEnforceRoleRetirementWhileNonTargetedUsersCreateAndUsePersonalKeys()
    {
        var workdir = Directory.CreateTempSubdirectory("dms-browser-retire-role-");
        var adminCliHome = Directory.CreateDirectory(Path.Combine(workdir.FullName, "admin-cli")).FullName;
        var memberCliHome = Directory.CreateDirectory(Path.Combine(workdir.FullName, "member-cli")).FullName;
        try
        {
            var (privateKeyPath, publicKey) = await GenerateEd25519KeyPairAsync(workdir.FullName);
            var parsed = SshPublicKey.Parse(publicKey);

            var (_, retiredEmail, retiredPassword) = await CreateBrowserTestUserAsync(grantAdminRole: true);
            var (memberUserName, memberEmail, memberPassword) = await CreateBrowserTestUserAsync(grantAdminRole: false);
            string retiredLegacyKey;

            using (var scope = Server!.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
                var retiredUser = await db.Users.SingleAsync(u => u.Email == retiredEmail);
                retiredLegacyKey = DmsKeyAuthenticationHandler.CreateKey(machine: false);
                db.PersonalApiKeys.Add(new PersonalApiKey
                {
                    UserId = retiredUser.Id,
                    Name = "Admin Retired Key",
                    KeyHash = DmsKeyAuthenticationHandler.Hash(retiredLegacyKey),
                    Prefix = retiredLegacyKey[..15],
                    CreatedAt = DateTime.UtcNow,
                    ExpiresAt = DateTime.UtcNow.AddDays(30)
                });
                db.PersonalSshKeys.Add(new PersonalSshKey
                {
                    UserId = retiredUser.Id,
                    Name = "Admin SSH",
                    PublicKey = parsed.Key,
                    Fingerprint = parsed.Fingerprint,
                    Slot = 1,
                    VerifiedAt = DateTime.UtcNow
                });
                await db.SaveChangesAsync();
            }

            var endpoint = Http.BaseAddress!.ToString();

            // 1. Targeted role (Administrators, case-insensitive) sees retirement UI and cannot use dmsu_, but SSH works
            await SignInThroughBrowserAsync(retiredEmail, retiredPassword, "/DmsAccess/Keys");
            await Expect(Page.Locator(".alert-warning")).ToBeVisibleAsync();
            await Expect(Page.Locator("a[href='/DmsAccess/CreateKey']")).ToHaveCountAsync(0);

            await NavigateOkAsync("/Dashboard/CliSetup");
            await Expect(Page.Locator("main a[href='/SshKeys']")).ToBeVisibleAsync();
            await Expect(Page.Locator("main a[href='/DmsAccess/Keys']")).ToHaveCountAsync(0);

            var adminLegacyAttempt = await RunCliAsync(adminCliHome, ["login", "--legacy-api-key", "--dms-server-endpoint", endpoint], $"{retiredLegacyKey}\n");
            Assert.AreEqual(1, adminLegacyAttempt.Code);

            var adminSshLogin = await RunCliAsync(adminCliHome, ["login", "--dms-server-endpoint", endpoint, "--identity", privateKeyPath]);
            Assert.AreEqual(0, adminSshLogin.Code, adminSshLogin.Error);
            var adminSshWhoami = await RunCliAsync(adminCliHome, ["access", "whoami"]);
            Assert.AreEqual(0, adminSshWhoami.Code, adminSshWhoami.Error);

            // 2. Non-targeted user can still create a personal API key in the browser and log in with --legacy-api-key
            await Page.Context.ClearCookiesAsync();
            await SignInThroughBrowserAsync(memberEmail, memberPassword, "/DmsAccess/Keys");
            await Expect(Page.Locator(".alert-warning")).ToHaveCountAsync(0);
            await Page.Locator("a[href='/DmsAccess/CreateKey']").First.ClickAsync();
            await Expect(Page).ToHaveURLAsync(new Regex("/DmsAccess/CreateKey$", RegexOptions.IgnoreCase));

            await Page.Locator("#Name").FillAsync("Member Legacy Key");
            await Page.Locator("#ExpirationDays").SelectOptionAsync("7");
            await Page.Locator("main form button[type=submit]").ClickAsync();
            await Expect(Page).ToHaveURLAsync(new Regex("/DmsAccess/KeyUsage/[0-9a-f-]+$", RegexOptions.IgnoreCase));

            var rawMemberKey = (await Page.Locator("#new-api-key").TextContentAsync())?.Trim() ?? string.Empty;
            Assert.StartsWith("dmsu_", rawMemberKey);

            var memberLogin = await RunCliAsync(memberCliHome, ["login", "--legacy-api-key", "--dms-server-endpoint", endpoint], $"{rawMemberKey}\n");
            Assert.AreEqual(0, memberLogin.Code, memberLogin.Error);
            var memberWhoami = await RunCliAsync(memberCliHome, ["access", "whoami"]);
            Assert.AreEqual(0, memberWhoami.Code, memberWhoami.Error);
            StringAssert.Contains(memberWhoami.Output, memberUserName);

            AssertNoBrowserErrors();
        }
        finally
        {
            workdir.Delete(recursive: true);
        }
    }
}
