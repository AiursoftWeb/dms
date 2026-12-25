namespace Aiursoft.DMS.Contracts;

public sealed record StatHubInstallInput(
    string Server = "https://stathub.aiursoft.com",
    bool ResetClientId = false) : IOperationInput
{
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Server) || Server.Length > 256)
            throw new ArgumentException("Server must be a valid https:// StatHub base URL (maximum 256 characters).");

        if (Server.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '"' or '\'' or '\\'))
            throw new ArgumentException("Server URL must not contain whitespace, quotes, backslashes, or control characters.");

        if (!Uri.TryCreate(Server, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(uri.Host) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new ArgumentException("Server must be a clean https:// base URL without credentials, query string, or fragment.");
        }
    }

    public string NormalizedServer() => Server.TrimEnd('/');
}

public sealed record StatHubUninstallInput(string Confirm) : IOperationInput
{
    public const string RequiredConfirmation = "uninstall-stathub";

    public void Validate()
    {
        if (!string.Equals(Confirm, RequiredConfirmation, StringComparison.Ordinal))
            throw new ArgumentException($"Confirmation must be '{RequiredConfirmation}'.");
    }
}
