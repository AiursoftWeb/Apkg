using System.Text.RegularExpressions;
using Aiursoft.Apkg.Entities;
using Microsoft.AspNetCore.Identity;
using Microsoft.Playwright;
using SkiaSharp;
using static Microsoft.Playwright.Assertions;

namespace Aiursoft.Apkg.WebTests.BrowserTests;

[TestClass]
public class SmokeTests : BrowserTestBase
{
    [TestMethod]
    public async Task LoginPageRendersWithLocalAssets()
    {
        const string assetRoot = "/node_modules/@aiursoft/uistack/dist/";
        var css = Page.WaitForResponseAsync(response => new Uri(response.Url).AbsolutePath == assetRoot + "css/app.css");
        var js = Page.WaitForResponseAsync(response => new Uri(response.Url).AbsolutePath == assetRoot + "js/app.js");
        await NavigateAsync("/Account/Login");
        await Expect(Page.Locator("#EmailOrUserName")).ToBeVisibleAsync();
        await Expect(Page.Locator("#Password")).ToBeVisibleAsync();
        foreach (var response in await Task.WhenAll(css, js))
        {
            Assert.IsTrue(response.Ok, $"{response.Url}: HTTP {response.Status}");
        }
    }

    [TestMethod]
    public async Task LocalLoginGrantsAccessToProtectedPage()
    {
        await SignInThroughBrowserAsync();
        await NavigateAsync("/Manage/Index");
        await Expect(Page).ToHaveURLAsync(new Regex("/Manage/Index$", RegexOptions.IgnoreCase));
        await Expect(Page.Locator("h1.h3")).ToBeVisibleAsync();
    }

    [TestMethod]
    public async Task AvatarCanBeUploadedAndReplacedThroughTheBrowser()
    {
        await SignInThroughBrowserAsync();
        var changeAvatar = Page.Locator("a[href='/Manage/ChangeAvatar']");
        await changeAvatar.ClickAsync();
        await UploadAndSaveAvatarAsync("first-avatar.png", SKColors.Blue);
        await changeAvatar.ClickAsync();
        await ExpectCurrentAvatarAsync("first-avatar.png");

        await UploadAndSaveAvatarAsync("replacement-avatar.png", SKColors.Red);
        await changeAvatar.ClickAsync();
        await ExpectCurrentAvatarAsync("replacement-avatar.png");
    }

    [TestMethod]
    public async Task ApkgPackageDetailsDeleteConfirmPreventsXssAndSupportsApostrophes()
    {
        var maliciousName = $"p071-l'ensemble-{Guid.NewGuid():N}');window.__p071Xss=true;//";
        int packageId;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApkgDbContext>();
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
            var admin = await userManager.FindByEmailAsync("admin@default.com");
            Assert.IsNotNull(admin);

            var package = new ApkgPackage
            {
                Name = maliciousName,
                Distro = "anduinos",
                Component = "main",
                OwnerUserId = admin.Id
            };
            db.ApkgPackages.Add(package);
            await db.SaveChangesAsync();
            packageId = package.Id;
        }

        await SignInThroughBrowserAsync();

        var confirmScript = Page.WaitForResponseAsync(r => new Uri(r.Url).AbsolutePath == "/scripts/confirm.js");
        await NavigateAsync($"/ApkgPackages/Details/{packageId}");
        var scriptResp = await confirmScript;
        Assert.IsTrue(scriptResp.Ok || scriptResp.Status == 304, $"{scriptResp.Url}: HTTP {scriptResp.Status}");

        var deleteButton = Page.Locator($"form[action='/ApkgPackages/DeletePackage/{packageId}'] button[type='submit'][data-confirm]");
        await Expect(deleteButton).ToBeVisibleAsync();

        var seenMessages = new List<string>();
        var acceptQueue = new Queue<bool>();
        Page.Dialog += async (_, dialog) =>
        {
            seenMessages.Add(dialog.Message);
            if (acceptQueue.Dequeue())
            {
                await dialog.AcceptAsync();
            }
            else
            {
                await dialog.DismissAsync();
            }
        };

        // Dismiss must keep the package intact and never execute the injected payload.
        acceptQueue.Enqueue(false);
        await deleteButton.ClickAsync();
        Assert.AreEqual(1, seenMessages.Count);
        StringAssert.Contains(seenMessages[0], maliciousName);
        Assert.IsTrue(await Page.EvaluateAsync<bool>("() => typeof window.__p071Xss === 'undefined'"));
        await Expect(Page).ToHaveURLAsync(new Regex($"/ApkgPackages/Details/{packageId}(?:\\?.*)?$", RegexOptions.IgnoreCase));

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApkgDbContext>();
            Assert.IsTrue(db.ApkgPackages.Any(p => p.Id == packageId),
                "Dismissing the confirmation dialog must not delete the package.");
        }

        // Accept must submit once, delete the package, and still never execute any XSS.
        acceptQueue.Enqueue(true);
        await Page.RunAndWaitForResponseAsync(
            () => deleteButton.ClickAsync(),
            response => response.Request.Method == "POST" && new Uri(response.Url).AbsolutePath == $"/ApkgPackages/DeletePackage/{packageId}");
        Assert.AreEqual(2, seenMessages.Count);
        Assert.IsTrue(await Page.EvaluateAsync<bool>("() => typeof window.__p071Xss === 'undefined'"));

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApkgDbContext>();
            Assert.IsFalse(db.ApkgPackages.Any(p => p.Id == packageId),
                "Accepting the confirmation dialog must delete the package.");
        }
    }

    private async Task SignInThroughBrowserAsync()
    {
        await NavigateAsync("/Manage/Index");
        await Expect(Page).ToHaveURLAsync(new Regex("/Account/Login\\?", RegexOptions.IgnoreCase));

        var form = Page.Locator("form").Filter(new() { Has = Page.Locator("#EmailOrUserName") });
        await form.Locator("#EmailOrUserName").FillAsync("admin@default.com");
        await form.Locator("#Password").FillAsync("Admin@123456!");
        await form.Locator("button[type=submit]").ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex("/Manage/Index(?:\\?.*)?$", RegexOptions.IgnoreCase));
    }

    private async Task UploadAndSaveAvatarAsync(string name, SKColor color)
    {
        using var bitmap = new SKBitmap(32, 32);
        bitmap.Erase(color);
        using var image = SKImage.FromBitmap(bitmap);
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        var avatarPath = $"avatar/{name}";
        var form = Page.Locator("form[action='/Manage/ChangeAvatar']");
        var uploader = form.Locator(".dropify-wrapper");
        await Expect(uploader).ToBeVisibleAsync();

        var upload = await Page.RunAndWaitForResponseAsync(
            () => uploader.Locator("input[type=file]").SetInputFilesAsync(new FilePayload
            {
                Name = name,
                MimeType = "image/png",
                Buffer = png.ToArray()
            }),
            response => response.Request.Method == "POST" && new Uri(response.Url).AbsolutePath == "/upload/avatar");
        Assert.IsTrue(upload.Ok, $"Avatar upload returned HTTP {upload.Status}.");
        await Expect(uploader.Locator(".dropify-render img[src^='data:image/png']")).ToBeVisibleAsync();
        await Expect(form.Locator("input[name=AvatarUrl]")).ToHaveValueAsync(avatarPath);

        await form.Locator("button[type=submit]").ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex("/Manage(?:/Index)?\\?Message=ChangeAvatarSuccess$", RegexOptions.IgnoreCase));
        await Expect(Page.Locator(".alert-success[role=alert]")).ToBeVisibleAsync();
    }

    private async Task ExpectCurrentAvatarAsync(string name)
    {
        var avatar = Page.Locator($"img.rounded-circle[src$='/download/avatar/{name}?w=256&square=true']");
        await Expect(avatar).ToBeVisibleAsync();
        await Expect(avatar).ToHaveJSPropertyAsync("complete", true);
        Assert.IsTrue(await avatar.EvaluateAsync<int>("img => img.naturalWidth") > 0,
            $"The saved avatar {name} did not load as an image.");
    }

    private async Task NavigateAsync(string path)
    {
        var response = await Page.GotoAsync(path);
        Assert.IsNotNull(response);
        Assert.IsTrue(response.Ok, $"{path}: HTTP {response.Status}");
    }
}
