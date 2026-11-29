using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.DMS.Models.DmsAccessViewModels;

[ExcludeFromCodeCoverage]
public class EditKeyViewModel : UiStackLayoutViewModel
{
    public EditKeyViewModel()
    {
        PageTitle = "Edit API Key";
    }

    public Guid Id { get; set; }
    public string Prefix { get; set; } = string.Empty;
    public DateTime? CreatedAt { get; set; }
    public DateTime? LastUsedAt { get; set; }
    public long TotalUses { get; set; }

    [Required(ErrorMessage = "The {0} field is required.")]
    [MaxLength(100, ErrorMessage = "The {0} cannot exceed {1} characters.")]
    [Display(Name = "Friendly Name")]
    public string Name { get; set; } = string.Empty;

    [Required(ErrorMessage = "The {0} field is required.")]
    [Display(Name = "Expiration Time")]
    public DateTime? ExpirationTime { get; set; }
}
