namespace Aiursoft.DMS.Services.Dms;

public sealed class BoxSecretAlertOptions
{
    public bool Enabled { get; set; }
    public string Endpoint { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public string PublicOrigin { get; set; } = "";
    public int WarningDays { get; set; } = 30;
    public int UrgentDays { get; set; } = 7;
    public int CriticalDays { get; set; } = 3;
    public int ExpiredSev1Days { get; set; } = 7;
    public bool AlertOnUnannotated { get; set; }

    internal bool IsValid()
    {
        if (WarningDays <= UrgentDays || UrgentDays <= CriticalDays || CriticalDays < 0 || ExpiredSev1Days < 0)
            return false;
        if (!Enabled)
            return true;
        if (!Uri.TryCreate(Endpoint, UriKind.Absolute, out var endpoint) ||
            (endpoint.Scheme != Uri.UriSchemeHttps && endpoint.Scheme != Uri.UriSchemeHttp) ||
            endpoint.Host.Length == 0 || endpoint.UserInfo.Length != 0)
            return false;
        if (string.IsNullOrWhiteSpace(ApiKey))
            return false;
        if (!string.IsNullOrWhiteSpace(PublicOrigin) &&
            (!Uri.TryCreate(PublicOrigin, UriKind.Absolute, out var origin) ||
             (origin.Scheme != Uri.UriSchemeHttps && origin.Scheme != Uri.UriSchemeHttp) ||
             origin.Host.Length == 0 || origin.UserInfo.Length != 0))
            return false;
        return true;
    }
}
