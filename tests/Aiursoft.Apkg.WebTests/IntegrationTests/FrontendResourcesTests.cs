using System.Text.RegularExpressions;

namespace Aiursoft.Apkg.WebTests.IntegrationTests;

[TestClass]
public partial class FrontendResourcesTests : TestBase
{
    [GeneratedRegex(@"\bon(?:click|submit|change)\s*=\s*(?:""[^""]*confirm\(|'[^']*confirm\()", RegexOptions.IgnoreCase)]
    private static partial Regex InlineConfirmHandlerRegex();

    [GeneratedRegex(@"\bon(?:click|submit|change|input|focus|blur|keyup|keydown)\s*=\s*(?:""[^""]*@Localizer|'[^']*@Localizer)", RegexOptions.IgnoreCase)]
    private static partial Regex LocalizedInlineHandlerRegex();

    [TestMethod]
    [DataRow("css/app.css", "text/css")]
    [DataRow("js/app.js", "text/javascript")]
    [DataRow("fonts/poppins-latin-400-normal.woff2", "font/woff2")]
    [DataRow("img/flags/cn.png", "image/png")]
    public async Task ServesApplicationUiStackAssets(string path, string contentType)
    {
        var response = await Http.GetAsync($"/node_modules/@aiursoft/uistack/dist/{path}");
        response.EnsureSuccessStatusCode();
        Assert.AreEqual(contentType, response.Content.Headers.ContentType?.MediaType);
        Assert.IsGreaterThan(0, (await response.Content.ReadAsByteArrayAsync()).Length);
    }

    [TestMethod]
    [DataRow("uploader.js")]
    [DataRow("clickable-row.js")]
    [DataRow("auto-submit.js")]
    [DataRow("confirm.js")]
    [DataRow("file-upload.js")]
    [DataRow("jobs.js")]
    [DataRow("delete-account.js")]
    [DataRow("system.js")]
    public async Task ServesExternalizedApplicationScripts(string scriptName)
    {
        var response = await Http.GetAsync($"/scripts/{scriptName}");
        response.EnsureSuccessStatusCode();
        Assert.AreEqual("text/javascript", response.Content.Headers.ContentType?.MediaType);
        Assert.IsGreaterThan(0, (await response.Content.ReadAsByteArrayAsync()).Length);
    }

    [TestMethod]
    public void RazorViewsContainNoInlineConfirmOrLocalizedEventHandlers()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Aiursoft.Apkg.sln")))
        {
            dir = dir.Parent;
        }
        Assert.IsNotNull(dir, "Could not locate repository root containing Aiursoft.Apkg.sln.");

        var viewsRoot = Path.Combine(dir.FullName, "src", "Aiursoft.Apkg", "Views");
        var viewFiles = Directory.GetFiles(viewsRoot, "*.cshtml", SearchOption.AllDirectories);
        Assert.IsGreaterThan(0, viewFiles.Length);

        var violations = new List<string>();
        foreach (var viewFile in viewFiles)
        {
            var content = File.ReadAllText(viewFile);
            var relativePath = Path.GetRelativePath(dir.FullName, viewFile);
            if (InlineConfirmHandlerRegex().IsMatch(content))
            {
                violations.Add($"{relativePath}: contains inline confirm() DOM event handler");
            }
            if (LocalizedInlineHandlerRegex().IsMatch(content))
            {
                violations.Add($"{relativePath}: interpolates @Localizer inside inline DOM event handler");
            }
        }

        Assert.AreEqual(0, violations.Count,
            "Found forbidden inline confirm() or localized inline event handlers:\n" + string.Join("\n", violations));
    }
}
