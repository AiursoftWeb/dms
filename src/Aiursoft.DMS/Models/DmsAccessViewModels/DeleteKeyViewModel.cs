using System.Diagnostics.CodeAnalysis;
using Aiursoft.DMS.Entities;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.DMS.Models.DmsAccessViewModels;

[ExcludeFromCodeCoverage]
public class DeleteKeyViewModel : UiStackLayoutViewModel
{
    public DeleteKeyViewModel()
    {
        PageTitle = "Revoke API Key";
    }

    public required PersonalApiKey Key { get; init; }
}
