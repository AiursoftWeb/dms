using Aiursoft.Canon.BackgroundJobs;
using Aiursoft.DMS.Services.Dms;

namespace Aiursoft.DMS.Services.BackgroundJobs;

public class SshKeyVerificationCleanupJob(
    PersonalSshKeys keys,
    Authentication.SshAuthenticationService authentication,
    Authentication.StepUpService stepUp) : IBackgroundJob
{
    public string Name => "Expired SSH Registration and Authentication Cleanup";
    public string Description => "Removes expired pending SSH key registrations, authentication challenges and sessions, and step-up challenges retained for one day after expiry.";

    public async Task ExecuteAsync()
    {
        await keys.RemoveExpiredVerificationsAsync();
        await authentication.CleanupAsync();
        await stepUp.CleanupAsync();
    }
}
