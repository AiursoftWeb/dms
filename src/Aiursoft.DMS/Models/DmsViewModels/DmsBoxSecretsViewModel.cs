using Aiursoft.DMS.Services.Dms;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.DMS.Models.DmsViewModels;

public sealed class DmsBoxSecretsViewModel : UiStackLayoutViewModel
{
    public required BoxSecretAuditSnapshot Snapshot { get; init; }
    public required IReadOnlyList<BoxSecretOverviewItem> Items { get; init; }
    public required BoxSecretAlertOptions Policy { get; init; }
    public Guid? MachineId { get; init; }
    public required string Filter { get; init; }
    public required string Search { get; init; }
}
