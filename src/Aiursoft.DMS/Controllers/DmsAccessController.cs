using System.Security.Claims;
using Aiursoft.DMS.Configuration;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Entities;
using Aiursoft.DMS.Models.DmsAccessViewModels;
using Aiursoft.DMS.Services;
using Aiursoft.DMS.Services.Authentication;
using Aiursoft.DMS.Services.Dms;
using Aiursoft.UiStack.Navigation;
using EFCoreSecondLevelCacheInterceptor;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;

namespace Aiursoft.DMS.Controllers;

[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class DmsAccessController(
    TemplateDbContext db,
    AccessService access,
    LockboxPages lockboxPages,
    IStringLocalizer<DmsAccessController> localizer,
    IOptionsMonitor<PersonalApiKeyOptions> personalKeyOptions) : Controller
{
    private string Actor => User.FindFirstValue(ClaimTypes.NameIdentifier)!;

    private async Task<bool> ArePersonalKeysDisabledAsync()
    {
        var policy = personalKeyOptions.CurrentValue;
        if (policy.Disabled) return true;
        if (policy.DisabledRoles is not { Length: > 0 }) return false;
        try
        {
            return policy.IsDisabledForPrincipal(await access.PrincipalAsync(Actor));
        }
        catch (DmsException)
        {
            return true;
        }
    }

    [RenderInNavBar(NavGroupName = "Settings", NavGroupOrder = 9998, CascadedLinksGroupName = "Personal", CascadedLinksIcon = "user", LinkText = "API Keys", LinkOrder = 2)]
    [HttpGet]
    public async Task<IActionResult> Keys()
    {
        var keys = await db.PersonalApiKeys
            .AsNoTracking()
            .NotCacheable()
            .Where(k => k.UserId == Actor)
            .OrderByDescending(k => k.CreatedAt ?? k.ExpiresAt)
            .ToListAsync();

        return this.StackView(new KeysViewModel
        {
            ApiKeys = keys,
            PersonalKeysDisabled = await ArePersonalKeysDisabledAsync()
        });
    }

    [HttpGet]
    public async Task<IActionResult> KeyUsage(Guid id)
    {
        var key = await FindKeyAsync(id);
        if (key == null)
        {
            return NotFound();
        }

        return this.StackView(new KeyUsageViewModel
        {
            Key = key,
            RawKey = TempData[$"DmsNewApiKey:{id:D}"] as string,
            BaseUrl = $"{Request.Scheme}://{Request.Host}",
            PersonalKeysDisabled = await ArePersonalKeysDisabledAsync()
        });
    }

    [HttpGet]
    public async Task<IActionResult> CreateKey()
    {
        if (await ArePersonalKeysDisabledAsync())
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        return this.StackView(new CreateKeyViewModel());
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CreateKey(CreateKeyViewModel model)
    {
        if (await ArePersonalKeysDisabledAsync())
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        if (!ModelState.IsValid)
        {
            return this.StackView(model);
        }

        var now = DateTime.UtcNow;
        var rawKey = DmsKeyAuthenticationHandler.CreateKey(false);
        var apiKey = new PersonalApiKey
        {
            UserId = Actor,
            Name = model.Name.Trim(),
            KeyHash = DmsKeyAuthenticationHandler.Hash(rawKey),
            Prefix = rawKey[..15],
            CreatedAt = now,
            ExpiresAt = now.AddDays(model.ExpirationDays)
        };
        db.PersonalApiKeys.Add(apiKey);
        access.Audit(Actor, "key.personal.create", apiKey.Id);
        await db.SaveChangesAsync();

        TempData[$"DmsNewApiKey:{apiKey.Id:D}"] = rawKey;
        return RedirectToAction(nameof(KeyUsage), new { id = apiKey.Id });
    }

    [HttpGet]
    public async Task<IActionResult> EditKey(Guid id)
    {
        if (await ArePersonalKeysDisabledAsync())
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        var key = await FindKeyAsync(id);
        if (key == null)
        {
            return NotFound();
        }

        return this.StackView(new EditKeyViewModel
        {
            Id = key.Id,
            Prefix = key.Prefix,
            CreatedAt = key.CreatedAt,
            LastUsedAt = key.LastUsedAt,
            TotalUses = key.TotalUses,
            Name = key.Name,
            ExpirationTime = key.ExpiresAt
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> EditKey(Guid id, EditKeyViewModel model)
    {
        if (await ArePersonalKeysDisabledAsync())
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        var key = await FindKeyAsync(id);
        if (key == null)
        {
            return NotFound();
        }

        DateTime utcExpiration = default;
        if (model.ExpirationTime.HasValue)
        {
            utcExpiration = model.ExpirationTime.Value.Kind switch
            {
                DateTimeKind.Utc => model.ExpirationTime.Value,
                DateTimeKind.Local => model.ExpirationTime.Value.ToUniversalTime(),
                _ => DateTime.SpecifyKind(model.ExpirationTime.Value, DateTimeKind.Utc)
            };

            if (utcExpiration > DateTime.UtcNow.AddDays(CreateKeyViewModel.MaxExpirationDays).AddMinutes(5))
            {
                ModelState.AddModelError(nameof(model.ExpirationTime),
                    localizer["Expiration cannot be more than 100 years from now."]);
            }
        }

        if (!ModelState.IsValid)
        {
            model.Id = key.Id;
            model.Prefix = key.Prefix;
            model.CreatedAt = key.CreatedAt;
            model.LastUsedAt = key.LastUsedAt;
            model.TotalUses = key.TotalUses;
            return this.StackView(model);
        }

        key.Name = model.Name.Trim();
        key.ExpiresAt = utcExpiration;
        access.Audit(Actor, "key.personal.update", key.Id);
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            return NotFound();
        }

        TempData["SuccessMessage"] = "API key updated.";
        return RedirectToAction(nameof(Keys));
    }

    [HttpGet]
    public async Task<IActionResult> DeleteKey(Guid id)
    {
        var key = await FindKeyAsync(id);
        if (key == null)
        {
            return NotFound();
        }

        return this.StackView(new DeleteKeyViewModel
        {
            Key = key
        });
    }

    [HttpPost, ActionName(nameof(DeleteKey))]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteKeyConfirmed(Guid id)
    {
        var key = await FindKeyAsync(id);
        if (key == null)
        {
            return NotFound();
        }

        db.PersonalApiKeys.Remove(key);
        access.Audit(Actor, "key.personal.revoke", key.Id);
        await db.SaveChangesAsync();
        TempData["SuccessMessage"] = "API key revoked.";
        return RedirectToAction(nameof(Keys));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> RevokeKey(Guid id) => DeleteKeyConfirmed(id);

    [RenderInNavBar(NavGroupName = LockboxText.Name, NavGroupOrder = 1, CascadedLinksGroupName = LockboxText.Name, CascadedLinksIcon = "lock", LinkText = "My requests", LinkOrder = 1)]
    public async Task<IActionResult> MyLockboxes(int page = 0, string? scope = null, string? q = null, bool todayOnly = false)
    {
        try
        {
            if (!ModelState.IsValid) return BadRequest();
            return this.StackView(await lockboxPages.ListAsync(Actor, ownRequests: true, scope, q, page, TempData["DmsNotice"] as string, todayOnly: todayOnly));
        }
        catch (DmsException exception) { return StatusCode(exception.StatusCode); }
    }

    [HttpGet("/DmsAccess/MyLockbox", Order = 0)]
    [HttpGet("/DmsAccess/MyLockbox/{id:guid}", Order = 1)]
    public async Task<IActionResult> MyLockbox(LockboxId id)
    {
        try
        {
            if (!ModelState.IsValid) return BadRequest();
            var model = await lockboxPages.DetailAsync(Actor, id, ownRequestView: true,
                TempData["DmsNotice"] as string, HttpContext.RequestAborted);
            return this.StackView(model, "~/Views/Dms/Lockbox.cshtml");
        }
        catch (DmsException exception) { return StatusCode(exception.StatusCode); }
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ResubmitAgentUpgrade(LockboxId id, Guid requestId, string releaseIdentity,
        [FromServices] WorkflowService workflows)
    {
        if (!ModelState.IsValid || requestId == Guid.Empty || releaseIdentity is not { Length: 64 }) return BadRequest();
        try
        {
            var replacement = await workflows.ResubmitAgentUpgradeAsync(Actor, id.Value, requestId, releaseIdentity);
            return RedirectToAction(nameof(MyLockbox), new { id = new LockboxId(replacement.Id) });
        }
        catch (DmsException exception)
        {
            if (exception.StatusCode is not (409 or 503)) return StatusCode(exception.StatusCode);
            TempData["DmsNotice"] = exception.Message;
            return RedirectToAction(nameof(MyLockbox), new { id });
        }
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Withdraw(LockboxId id, [FromServices] WorkflowService workflows, bool fromDetail = false)
    {
        if (!ModelState.IsValid) return BadRequest();
        try { await workflows.WithdrawAsync(Actor, id.Value); }
        catch (DmsException exception)
        {
            if (exception.StatusCode != 409) return StatusCode(exception.StatusCode);
            TempData["DmsNotice"] = exception.Message;
        }
        return fromDetail ? RedirectToAction(nameof(MyLockbox), new { id }) : RedirectToAction(nameof(MyLockboxes));
    }

    private Task<PersonalApiKey?> FindKeyAsync(Guid id) =>
        db.PersonalApiKeys.NotCacheable().SingleOrDefaultAsync(k => k.Id == id && k.UserId == Actor);
}
