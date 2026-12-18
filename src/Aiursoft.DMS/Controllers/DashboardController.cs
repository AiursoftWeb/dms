using System.Security.Claims;
using Aiursoft.DMS.Configuration;
using Aiursoft.DMS.Models.DashboardViewModels;
using Aiursoft.DMS.Services;
using Aiursoft.DMS.Services.Dms;
using Aiursoft.UiStack.Navigation;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Aiursoft.DMS.Controllers;

[Authorize]
[LimitPerMin]
public class DashboardController(
    AccessService access,
    IOptionsMonitor<SshAuthenticationOptions> sshOptions,
    IOptionsMonitor<PersonalApiKeyOptions> personalKeyOptions) : Controller
{
    [RenderInNavBar(
        NavGroupName = "Features",
        NavGroupOrder = 2,
        CascadedLinksGroupName = "Home",
        CascadedLinksIcon = "home",
        CascadedLinksOrder = 1,
        LinkText = "Index",
        LinkOrder = 1)]
    public IActionResult Index()
    {
        return this.StackView(new IndexViewModel());
    }

    [HttpGet]
    public async Task<IActionResult> CliSetup()
    {
        var ssh = sshOptions.CurrentValue;
        var personalKeysDisabled = await ArePersonalKeysDisabledAsync();
        return this.StackView(new CliSetupViewModel
        {
            SshAuthenticationEnabled = ssh.Enabled && ssh.IsValid(),
            PersonalKeysDisabled = personalKeysDisabled
        });
    }

    private async Task<bool> ArePersonalKeysDisabledAsync()
    {
        var policy = personalKeyOptions.CurrentValue;
        if (policy.Disabled) return true;
        if (policy.DisabledRoles is not { Length: > 0 }) return false;
        var actor = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(actor)) return true;
        try
        {
            return policy.IsDisabledForPrincipal(await access.PrincipalAsync(actor));
        }
        catch (DmsException)
        {
            return true;
        }
    }
}
