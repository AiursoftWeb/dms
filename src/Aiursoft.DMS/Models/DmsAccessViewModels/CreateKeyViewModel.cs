using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.DMS.Models.DmsAccessViewModels;

[ExcludeFromCodeCoverage]
public class CreateKeyViewModel : UiStackLayoutViewModel
{
    public const int MaxExpirationDays = 36500;

    public CreateKeyViewModel()
    {
        PageTitle = "Create API Key";
    }

    [Required(ErrorMessage = "The {0} field is required.")]
    [MaxLength(100, ErrorMessage = "The {0} cannot exceed {1} characters.")]
    [Display(Name = "Friendly Name")]
    public string Name { get; set; } = string.Empty;

    [Range(1, MaxExpirationDays, ErrorMessage = "Expiration must be between 1 day and 100 years.")]
    [Display(Name = "Expiration")]
    public int ExpirationDays { get; set; } = 365;
}
