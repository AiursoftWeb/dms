using System.Diagnostics.CodeAnalysis;
using Aiursoft.DMS.Entities;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.DMS.Models.DmsAccessViewModels;

[ExcludeFromCodeCoverage]
public class KeysViewModel : UiStackLayoutViewModel
{
    public KeysViewModel()
    {
        PageTitle = "API Keys";
    }

    public IReadOnlyList<PersonalApiKey> ApiKeys { get; init; } = [];
    public bool PersonalKeysDisabled { get; init; }
}
