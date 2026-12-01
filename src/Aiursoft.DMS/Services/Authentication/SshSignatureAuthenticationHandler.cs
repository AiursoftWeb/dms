using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Aiursoft.DMS.Entities;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace Aiursoft.DMS.Services.Authentication;

public sealed class SshSignatureAuthenticationHandler(IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger, UrlEncoder encoder, SshAuthenticationService sessions, UserManager<User> users,
    IUserClaimsPrincipalFactory<User> principals) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return AuthenticateResult.NoResult();
        var raw = header[7..].Trim();
        if (!raw.StartsWith(SshAuthenticationService.TokenPrefix, StringComparison.Ordinal)) return AuthenticateResult.NoResult();
        var session = await sessions.ReadSessionAsync(raw, Context.RequestAborted);
        if (session == null) return AuthenticateResult.Fail("The SSH session is unavailable.");
        var user = await users.FindByIdAsync(session.UserId);
        if (user == null || await users.IsLockedOutAsync(user)) return AuthenticateResult.Fail("The SSH user is unavailable.");
        var principal = await principals.CreateAsync(user);
        // 使用独立身份，避免把请求认证证据与用户持久化 claims 混淆。
        principal.AddIdentity(new ClaimsIdentity([
            new Claim(SshAuthenticationService.SessionClaim, session.Id.ToString("D")),
            new Claim("DmsSshKey", session.KeyId.ToString("D")),
            new Claim("DmsSshAuthenticationEvent", session.AuthenticationEventId.ToString("D"))], Scheme.Name));
        var properties = new AuthenticationProperties();
        properties.Items[SshAuthenticationService.SessionIdProperty] = session.Id.ToString("D");
        properties.Items[LocalApiAuthenticationDefaults.TokenExpiresAtProperty] = DateTime.SpecifyKind(session.ExpiresAt, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture);
        return AuthenticateResult.Success(new AuthenticationTicket(principal, properties, Scheme.Name));
    }
}
