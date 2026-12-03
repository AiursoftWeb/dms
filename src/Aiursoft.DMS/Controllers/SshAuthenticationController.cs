using System.ComponentModel.DataAnnotations;
using Aiursoft.AiurProtocol.Models;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Services.Authentication;
using Aiursoft.DMS.Services.Dms;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Aiursoft.DMS.Controllers;

public sealed record SshChallengeInput(Guid? KeyId = null, [MaxLength(8192)] string? PublicKey = null);
public sealed record SshSessionInput([Required] Guid ChallengeId,
    [Required, MaxLength(16384)] string Signature);

[AllowAnonymous]
[Route("api/v1/dms/auth/ssh")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[EnableRateLimiting("ssh-auth")]
[RequestSizeLimit(20000)]
public sealed class SshAuthenticationController(SshAuthenticationService authentication, IWebHostEnvironment environment) : ControllerBase
{
    [HttpPost("challenge")]
    public Task<IActionResult> Challenge([FromBody] SshChallengeInput? input, CancellationToken token) => Handle(async () =>
    {
        if (input == null || !ModelState.IsValid || input.KeyId == Guid.Empty ||
            (input.KeyId == null && string.IsNullOrWhiteSpace(input.PublicKey)))
            throw new DmsException(400, "Invalid SSH challenge request.");
        return await authentication.ChallengeAsync(input.KeyId, input.PublicKey, token);
    });

    [HttpPost("session")]
    public Task<IActionResult> Session([FromBody] SshSessionInput? input, CancellationToken token) => Handle(async () =>
    {
        if (input == null || input.ChallengeId == Guid.Empty || !ModelState.IsValid || string.IsNullOrWhiteSpace(input.Signature))
            throw new DmsException(400, "Invalid SSH session request.");
        return await authentication.ExchangeAsync(input.ChallengeId, input.Signature, token);
    });

    private async Task<IActionResult> Handle(Func<Task<object>> action)
    {
        try
        {
            if (!Request.IsHttps && !environment.IsDevelopment())
                throw new DmsException(403, "HTTPS is required for SSH authentication.");
            return Ok(new DmsResponse
            {
                Code = Code.ResultShown, Message = "Request completed.", Data = await action()
            });
        }
        catch (DmsException error)
        {
            return StatusCode(error.StatusCode, new DmsResponse
            {
                Code = error.StatusCode switch
                {
                    400 => Code.InvalidInput,
                    401 or 403 => Code.Unauthorized,
                    404 => Code.NotFound,
                    409 => Code.Conflict,
                    503 => Code.RemoteNotAccessible,
                    _ => Code.UnknownError
                },
                Message = error.Message
            });
        }
    }
}
