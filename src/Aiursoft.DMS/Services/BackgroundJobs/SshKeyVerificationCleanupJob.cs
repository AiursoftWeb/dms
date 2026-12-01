using Aiursoft.Canon.BackgroundJobs;
using Aiursoft.DMS.Services.Dms;

namespace Aiursoft.DMS.Services.BackgroundJobs;

public class SshKeyVerificationCleanupJob(PersonalSshKeys keys, Authentication.SshAuthenticationService authentication) : IBackgroundJob
{
    public string Name => "Expired SSH Registration and Authentication Cleanup";
    public string Description => "Removes expired pending SSH key registrations and authentication challenges and sessions retained for one day after expiry.";

    public async Task ExecuteAsync()
    {
        await keys.RemoveExpiredVerificationsAsync();
        await authentication.CleanupAsync();
    }
}
