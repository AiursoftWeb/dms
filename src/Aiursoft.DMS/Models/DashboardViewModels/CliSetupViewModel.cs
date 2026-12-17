using System.Diagnostics.CodeAnalysis;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.DMS.Models.DashboardViewModels;

[ExcludeFromCodeCoverage]
public class CliSetupViewModel : UiStackLayoutViewModel
{
    public CliSetupViewModel()
    {
        PageTitle = "Set up DMS CLI";
    }

    public bool SshAuthenticationEnabled { get; init; }
    public bool PersonalKeysDisabled { get; init; }
}
