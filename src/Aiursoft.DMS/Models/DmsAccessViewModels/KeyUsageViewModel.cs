using System.Diagnostics.CodeAnalysis;
using Aiursoft.DMS.Entities;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.DMS.Models.DmsAccessViewModels;

[ExcludeFromCodeCoverage]
public class KeyUsageViewModel : UiStackLayoutViewModel
{
    public KeyUsageViewModel()
    {
        PageTitle = "API Key Usage";
    }

    public required PersonalApiKey Key { get; init; }
    public string? RawKey { get; init; }
    public required string BaseUrl { get; init; }
    public bool PersonalKeysDisabled { get; init; }
}
