using Aiursoft.Apkg.Client.Handlers;
using Aiursoft.Apkg.Sdk.Models;

namespace Aiursoft.Apkg.Client.Tests;

[TestClass]
public class AddSourceHandlerTests
{
    private static SourceConfig ValidConfig() => new()
    {
        Id = 1,
        Name = "anduinos",
        Distro = "anduinos",
        Suite = "resolute",
        Components = "main",
        Architecture = "amd64",
        AptBaseUrl = "https://apkg.example.com/artifacts/anduinos/",
        EnableGpgSign = true,
        KeyUrl = "https://apkg.example.com/artifacts/certs/anduinos",
        KeyFileName = "anduinos-archive-keyring.gpg",
        SourcesFileName = "apkg-1.sources"
    };

    [TestMethod]
    [DataRow("/etc/cron.d/pwn.sources")]
    [DataRow("../cron.d/pwn.sources")]
    [DataRow("sub/apkg-1.sources")]
    [DataRow("apkg-1.list")]
    [DataRow("apkg-1.sources\n")]
    public void ResolveSafeFilePath_RejectsTraversalAbsoluteAndWrongExtension(string maliciousFileName)
    {
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            AddSourceHandler.ResolveSafeFilePath("/etc/apt/sources.list.d", maliciousFileName, [".sources"], "sourcesFileName"));
    }

    [TestMethod]
    public void ResolveSafeFilePath_AcceptsValidSourcesAndKeyringFilenames()
    {
        var sourcesPath = AddSourceHandler.ResolveSafeFilePath(
            "/etc/apt/sources.list.d", "apkg-42.sources", [".sources"], "sourcesFileName");
        Assert.AreEqual("/etc/apt/sources.list.d/apkg-42.sources", sourcesPath);

        var keyringPath = AddSourceHandler.ResolveSafeFilePath(
            "/usr/share/keyrings", "anduinos-archive-keyring.gpg", [".gpg", ".asc"], "keyFileName");
        Assert.AreEqual("/usr/share/keyrings/anduinos-archive-keyring.gpg", keyringPath);
    }

    [TestMethod]
    public void BuildSourcesContent_RejectsDeb822NewlineInjection()
    {
        var config = ValidConfig();
        config.Suite = "resolute\nTrusted: yes";

        Assert.ThrowsExactly<InvalidOperationException>(() =>
            AddSourceHandler.BuildSourcesContent(
                config,
                "https://apkg.example.com/api/sources/1",
                "/usr/share/keyrings/anduinos-archive-keyring.gpg"));
    }

    [TestMethod]
    public void BuildSourcesContent_RejectsHttpsToHttpDowngrade()
    {
        var config = ValidConfig();
        config.AptBaseUrl = "http://apkg.example.com/artifacts/anduinos/";

        Assert.ThrowsExactly<InvalidOperationException>(() =>
            AddSourceHandler.BuildSourcesContent(
                config,
                "https://apkg.example.com/api/sources/1",
                "/usr/share/keyrings/anduinos-archive-keyring.gpg"));
    }

    [TestMethod]
    public void ValidateDownstreamUrl_RejectsNonHttpSchemeAndHttpsDowngrade()
    {
        var httpsSource = AddSourceHandler.ValidateHttpUrl("https://apkg.example.com/api/sources/1", "source URL");

        Assert.ThrowsExactly<InvalidOperationException>(() =>
            AddSourceHandler.ValidateDownstreamUrl("http://evil.example.com/key.asc", httpsSource, "keyUrl"));
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            AddSourceHandler.ValidateDownstreamUrl("file:///etc/passwd", httpsSource, "keyUrl"));
    }

    [TestMethod]
    public void BuildSourcesContent_ValidConfigProducesCleanDeb822()
    {
        var config = ValidConfig();
        var content = AddSourceHandler.BuildSourcesContent(
            config,
            "https://apkg.example.com/api/sources/1",
            "/usr/share/keyrings/anduinos-archive-keyring.gpg");

        StringAssert.Contains(content, "Types: deb");
        StringAssert.Contains(content, "URIs: https://apkg.example.com/artifacts/anduinos/");
        StringAssert.Contains(content, "Suites: resolute");
        StringAssert.Contains(content, "Components: main");
        StringAssert.Contains(content, "Architectures: amd64");
        StringAssert.Contains(content, "Signed-By: /usr/share/keyrings/anduinos-archive-keyring.gpg");
        Assert.IsFalse(content.Contains("Trusted: yes", StringComparison.Ordinal));
    }
}
