using System.Security.Cryptography;
using Aiursoft.Apkg.Entities;
using Aiursoft.Apkg.Models.UserApiKeysViewModels;
using Aiursoft.Apkg.Services;
using Aiursoft.Apkg.Services.Authentication;
using Aiursoft.UiStack.Navigation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace Aiursoft.Apkg.Controllers;

[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class UserApiKeysController(
    ApkgDbContext db,
    UserManager<User> userManager,
    IStringLocalizer<UserApiKeysController> localizer) : Controller
{
    [RenderInNavBar(
        NavGroupName = "Settings",
        NavGroupOrder = 9998,
        CascadedLinksGroupName = "Personal",
        CascadedLinksIcon = "user-circle",
        CascadedLinksOrder = 10,
        LinkText = "API Keys",
        LinkOrder = 10)]
    public async Task<IActionResult> Index()
    {
        var userId = userManager.GetUserId(User)!;
        var keys = await db.UserApiKeys
            .AsNoTracking()
            .Where(k => k.UserId == userId)
            .OrderByDescending(k => k.CreatedAt)
            .ToListAsync();

        var model = new UserApiKeysIndexViewModel
        {
            Keys = keys,
            PageTitle = "API Keys"
        };
        return this.StackView(model);
    }

    [HttpGet]
    public async Task<IActionResult> Usage(int id)
    {
        var key = await FindKeyAsync(id);
        if (key == null) return NotFound();

        var model = new UsageViewModel
        {
            PageTitle = "API Key Usage",
            Key = key,
            KeyDisplay = key.KeyPrefix + "...",
            KeyName = key.Name,
            RawKey = TempData[$"NewApiKey:{id}"] as string,
            BaseUrl = GlobalSettingsService.GetApiBaseUrl(HttpContext)
        };
        return this.StackView(model);
    }

    [HttpGet]
    public IActionResult Create()
    {
        return this.StackView(new UserApiKeysCreateViewModel { PageTitle = "Create API Key" });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(UserApiKeysCreateViewModel model)
    {
        if (!ModelState.IsValid)
        {
            model.PageTitle = "Create API Key";
            return this.StackView(model);
        }

        var userId = userManager.GetUserId(User)!;

        // Generate a cryptographically random 32-byte key and encode as URL-safe base64.
        var rawKeyBytes = RandomNumberGenerator.GetBytes(32);
        var rawKey = Convert.ToBase64String(rawKeyBytes)
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');

        var keyHash = ApiKeyAuthenticationHandler.ComputeSha256Hex(rawKey);
        var keyPrefix = rawKey[..8];

        var apiKey = new UserApiKey
        {
            UserId = userId,
            Name = model.Name.Trim(),
            KeyHash = keyHash,
            KeyPrefix = keyPrefix,
            ExpiresAt = DateTime.UtcNow.AddDays(model.ExpirationDays)
        };
        db.UserApiKeys.Add(apiKey);
        await db.SaveChangesAsync();

        // Pass the raw key to the Usage page through per-key TempData (survives one redirect).
        TempData[$"NewApiKey:{apiKey.Id}"] = rawKey;
        return RedirectToAction(nameof(Usage), new { id = apiKey.Id });
    }

    [HttpGet]
    public async Task<IActionResult> Edit(int id)
    {
        var key = await FindKeyAsync(id);
        if (key == null) return NotFound();

        return this.StackView(new UserApiKeysEditViewModel
        {
            PageTitle = "Edit API Key",
            Id = key.Id,
            KeyPrefix = key.KeyPrefix,
            CreatedAt = key.CreatedAt,
            LastUsedAt = key.LastUsedAt,
            TotalUses = key.TotalUses,
            Name = key.Name,
            ExpiresAt = key.ExpiresAt ?? DateTime.UtcNow.AddDays(UserApiKeysCreateViewModel.MaxExpirationDays)
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(int id, UserApiKeysEditViewModel model)
    {
        var key = await FindKeyAsync(id);
        if (key == null) return NotFound();

        DateTime? utcExpiresAt = null;
        if (model.ExpiresAt.HasValue)
        {
            utcExpiresAt = model.ExpiresAt.Value.Kind switch
            {
                DateTimeKind.Utc => model.ExpiresAt.Value,
                DateTimeKind.Local => model.ExpiresAt.Value.ToUniversalTime(),
                _ => DateTime.SpecifyKind(model.ExpiresAt.Value, DateTimeKind.Utc)
            };

            if (utcExpiresAt.Value > DateTime.UtcNow.AddDays(UserApiKeysCreateViewModel.MaxExpirationDays).AddMinutes(5))
            {
                ModelState.AddModelError(nameof(model.ExpiresAt),
                    localizer["Expiration cannot be more than 100 years from now."]);
            }
        }

        if (!ModelState.IsValid)
        {
            model.PageTitle = "Edit API Key";
            model.Id = key.Id;
            model.KeyPrefix = key.KeyPrefix;
            model.CreatedAt = key.CreatedAt;
            model.LastUsedAt = key.LastUsedAt;
            model.TotalUses = key.TotalUses;
            return this.StackView(model);
        }

        key.Name = model.Name.Trim();
        key.ExpiresAt = utcExpiresAt;
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            return NotFound();
        }

        TempData["SuccessMessage"] = "API key updated.";
        return RedirectToAction(nameof(Index));
    }

    [HttpGet]
    public async Task<IActionResult> Delete(int id)
    {
        var key = await FindKeyAsync(id);
        if (key == null) return NotFound();

        return this.StackView(new UserApiKeysDeleteViewModel
        {
            PageTitle = "Revoke API Key",
            Key = key
        });
    }

    [HttpPost, ActionName(nameof(Delete))]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteConfirmed(int id)
    {
        var key = await FindKeyAsync(id);
        if (key == null) return NotFound();

        db.UserApiKeys.Remove(key);
        await db.SaveChangesAsync();
        TempData["SuccessMessage"] = "API key revoked.";
        return RedirectToAction(nameof(Index));
    }

    private Task<UserApiKey?> FindKeyAsync(int id) =>
        db.UserApiKeys.SingleOrDefaultAsync(k => k.Id == id && k.UserId == userManager.GetUserId(User));
}
