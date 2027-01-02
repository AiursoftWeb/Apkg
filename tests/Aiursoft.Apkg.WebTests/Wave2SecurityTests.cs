using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using Aiursoft.Apkg.Entities;
using Aiursoft.Apkg.Services;
using Aiursoft.Apkg.Services.BackgroundJobs;
using Aiursoft.Apkg.Services.FileStorage;
using Aiursoft.Apkg.Sqlite;
using Aiursoft.Apkg.WebTests.IntegrationTests;
using Aiursoft.AptClient;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;

namespace Aiursoft.Apkg.WebTests;

/// <summary>
/// Regression tests for Wave 2 confirmed P0 security findings in aiursoft/apkg:
/// - APKG-03 (P0-067): Package name mismatch / upstream hijack / foreign owner checks
/// - APKG-05 (P0-069): AppStream symlink exfiltration containment & fault isolation
/// - APKG-06 (P0-070): RepositoryExportJob pool path traversal boundary containment
/// - APKG-08 (P0-072): Safe HTTP(S) URL rendering & DOM-only ReverseDepends views
/// </summary>
[TestClass]
public class Wave2SecurityTests : TestBase
{
    [TestMethod]
    [DataRow("https://example.com/pkg", "https://example.com/pkg")]
    [DataRow("http://example.com/pkg", "http://example.com/pkg")]
    [DataRow("javascript:alert(1)", null)]
    [DataRow("JAVASCRIPT:alert(1)", null)]
    [DataRow("data:text/html,<script>alert(1)</script>", null)]
    [DataRow("vbscript:msgbox(1)", null)]
    [DataRow("", null)]
    public void SafeUrlHelper_AllowsOnlyHttpAndHttps(string input, string? expected)
    {
        Assert.AreEqual(expected, SafeUrlHelper.TryGetSafeHttpUrl(input));
    }

    [TestMethod]
    [DataRow("pool/../../../etc/passwd")]
    [DataRow("pool/main/../../outside.deb")]
    [DataRow("../../../outside.deb")]
    [DataRow("pool\\main\\evil.deb")]
    [DataRow("pool/main/a/pkg\n/evil.deb")]
    public void RepositoryExportJob_TryResolveContainedPoolPath_RejectsTraversal(string maliciousFilename)
    {
        var stageDir = Path.Combine(Path.GetTempPath(), $"apkg-export-guard-{Guid.NewGuid():N}");
        var ok = RepositoryExportJob.TryResolveContainedPoolPath(stageDir, "anduinos", "resolute", maliciousFilename, out _);
        Assert.IsFalse(ok, $"Unsafe filename '{maliciousFilename}' must be rejected.");
    }

    [TestMethod]
    public void RepositoryExportJob_TryResolveContainedPoolPath_AcceptsNormalPoolPath()
    {
        var stageDir = Path.Combine(Path.GetTempPath(), $"apkg-export-guard-{Guid.NewGuid():N}");
        var ok = RepositoryExportJob.TryResolveContainedPoolPath(
            stageDir, "anduinos", "resolute", "pool/main/d/demo-app/demo-app_1.0.0_amd64.deb", out var resolved);

        Assert.IsTrue(ok);
        Assert.IsTrue(resolved.EndsWith(
            Path.Combine("artifacts", "anduinos", "pool", "resolute", "main", "d", "demo-app", "demo-app_1.0.0_amd64.deb"),
            StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task DebUploadService_BlocksManifestNameMismatchAndNonAdminUpstreamHijack()
    {
        var root = Path.Combine(Path.GetTempPath(), $"apkg-p067-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            using var scope = Server!.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApkgDbContext>();
            var service = scope.ServiceProvider.GetRequiredService<DebUploadService>();

            var attacker = new User
            {
                Id = $"attacker-{Guid.NewGuid():N}",
                UserName = $"attacker-{Guid.NewGuid():N}",
                DisplayName = "Attacker"
            };
            var mirror = new AptMirror
            {
                Distro = "ubuntu",
                BaseUrl = "https://mirror.example.com/ubuntu",
                Suite = "resolute",
                Components = "main",
                Architecture = "amd64"
            };
            var repo = new AptRepository
            {
                Name = $"anduinos-open-{Guid.NewGuid():N}",
                Distro = "anduinos",
                Suite = "resolute",
                Components = "main",
                Architecture = "amd64",
                AllowAnyoneToUpload = true,
                Mirror = mirror
            };
            db.Users.Add(attacker);
            db.AptMirrors.Add(mirror);
            db.AptRepositories.Add(repo);
            await db.SaveChangesAsync();

            var bucket = new AptBucket();
            db.AptBuckets.Add(bucket);
            await db.SaveChangesAsync();
            repo.PrimaryBucketId = bucket.Id;
            db.AptPackages.Add(CreateAptPackage(
                bucket.Id,
                "sudo",
                "1.9.15p5-3ubuntu5",
                "pool/main/s/sudo/sudo_1.9.15p5-3ubuntu5_amd64.deb",
                new string('a', 64)));
            await db.SaveChangesAsync();

            var sudoDeb = await BuildMinimalDebAsync(root, "sudo", "9.9.9-1", "javascript:alert(1)");

            // 1. Mismatch between manifest <Name> and DEBIAN/control Package must be blocked (403).
            var mismatchResult = await service.UploadDebToRepositoryAsync(
                repo, "main", sudoDeb, attacker.Id,
                expectedPackageName: "innocent-pkg",
                allowUpstreamOverride: false);
            Assert.AreEqual(StatusCodes.Status403Forbidden, mismatchResult.StatusCode);
            StringAssert.Contains(mismatchResult.Error!, "Package name mismatch");

            // 2. Non-admin attempting to override an upstream mirrored package must be blocked (403).
            var hijackResult = await service.UploadDebToRepositoryAsync(
                repo, "main", sudoDeb, attacker.Id,
                expectedPackageName: "sudo",
                allowUpstreamOverride: false);
            Assert.AreEqual(StatusCodes.Status403Forbidden, hijackResult.StatusCode);
            StringAssert.Contains(hijackResult.Error!, "upstream mirror");

            // 3. Admin with allowUpstreamOverride=true succeeds and unsafe javascript: Homepage is stripped.
            var adminResult = await service.UploadDebToRepositoryAsync(
                repo, "main", sudoDeb, attacker.Id,
                expectedPackageName: "sudo",
                allowUpstreamOverride: true);
            Assert.AreEqual(StatusCodes.Status200OK, adminResult.StatusCode);
            Assert.IsNotNull(adminResult.Package);
            Assert.IsNull(adminResult.Package.Homepage, "Non-HTTP(S) Homepage URL must not be persisted.");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task AppStreamCatalogService_RejectsSymlinkEscapeAndIsolatesMalformedPackage()
    {
        var root = Path.Combine(Path.GetTempPath(), $"apkg-p069-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var hostSecret = Path.Combine(root, "host-secret.xml");
            await File.WriteAllTextAsync(hostSecret,
                "<?xml version=\"1.0\" encoding=\"utf-8\"?><component type=\"desktop-application\"><id>com.evil.leak</id><name>SECRET_HOST_LEAK_TOKEN</name></component>");

            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Storage:Path"] = root,
                    ["GlobalSettings:PublicAptServerDomain"] = "https://packages.example.com"
                })
                .Build();
            var options = new DbContextOptionsBuilder<SqliteContext>()
                .UseSqlite($"Data Source={Path.Combine(root, "test.db")}")
                .Options;
            await using var db = new SqliteContext(options);
            await db.Database.EnsureCreatedAsync();

            var folders = new FeatureFoldersProvider(new StorageRootPathProvider(configuration));
            var evilDeb = await BuildSymlinkDebAsync(root, "evil-app", hostSecret);
            var goodDeb = await BuildValidAppStreamDebAsync(root, "good-app");

            var evilHash = await StoreDebInCasAsync(folders, evilDeb);
            var goodHash = await StoreDebInCasAsync(folders, goodDeb);

            var user = new User { Id = "u1", UserName = "u1", DisplayName = "U1" };
            var repo = new AptRepository
            {
                Name = "anduinos",
                Distro = "anduinos",
                Suite = "resolute",
                Components = "main",
                Architecture = "amd64"
            };
            var evilPkg = new ApkgPackage { Name = "evil-app", Distro = "anduinos", Component = "main", OwnerUserId = user.Id };
            var goodPkg = new ApkgPackage { Name = "good-app", Distro = "anduinos", Component = "main", OwnerUserId = user.Id };
            var evilRev = new ApkgRevision
            {
                ApkgPackage = evilPkg,
                UploadedByUserId = user.Id,
                FileName = "evil.apkg",
                AppStreamApplications =
                {
                    new ApkgAppStreamApplication
                    {
                        ComponentId = "com.evil.leak",
                        DesktopId = "com.evil.leak.desktop",
                        MetainfoPath = "/usr/share/metainfo/com.evil.leak.metainfo.xml"
                    }
                }
            };
            var goodRev = new ApkgRevision
            {
                ApkgPackage = goodPkg,
                UploadedByUserId = user.Id,
                FileName = "good.apkg",
                AppStreamApplications =
                {
                    new ApkgAppStreamApplication
                    {
                        ComponentId = "com.example.good",
                        DesktopId = "com.example.good.desktop",
                        MetainfoPath = "/usr/share/metainfo/com.example.good.metainfo.xml"
                    }
                }
            };
            db.Users.Add(user);
            db.AptRepositories.Add(repo);
            db.ApkgRevisions.AddRange(evilRev, goodRev);
            await db.SaveChangesAsync();

            db.ApkgDebPackages.AddRange(
                new ApkgDebPackage
                {
                    UploadedByUserId = user.Id,
                    ApkgRevisionId = evilRev.Id,
                    RepositoryId = repo.Id,
                    Package = "evil-app",
                    Version = "1.0.0",
                    Architecture = "amd64",
                    Maintainer = "Attacker",
                    Filename = "pool/main/e/evil-app/evil-app_1.0.0_amd64.deb",
                    Size = new FileInfo(evilDeb).Length.ToString(),
                    SHA256 = evilHash
                },
                new ApkgDebPackage
                {
                    UploadedByUserId = user.Id,
                    ApkgRevisionId = goodRev.Id,
                    RepositoryId = repo.Id,
                    Package = "good-app",
                    Version = "1.0.0",
                    Architecture = "amd64",
                    Maintainer = "Good",
                    Filename = "pool/main/g/good-app/good-app_1.0.0_amd64.deb",
                    Size = new FileInfo(goodDeb).Length.ToString(),
                    SHA256 = goodHash
                });
            await db.SaveChangesAsync();

            var storage = new StorageService(
                folders,
                new FileLockProvider(),
                DataProtectionProvider.Create(Path.Combine(root, "keys")));
            var settings = new GlobalSettingsService(
                db, configuration, storage, new MemoryCache(new MemoryCacheOptions()), new EphemeralDataProtectionProvider(), NullLogger<GlobalSettingsService>.Instance);
            var service = new AppStreamCatalogService(
                db, folders, new DebResolutionService(new AptVersionComparisonService()), settings, NullLogger<AppStreamCatalogService>.Instance);

            var files = await service.GenerateAsync(repo, 99, ["amd64"], ["main"]);
            Assert.IsTrue(files.Count > 0);

            var yamlPath = Path.Combine(folders.GetBucketsFolder(), "99", "main", "dep11", "Components-amd64.yml");
            var yaml = await File.ReadAllTextAsync(yamlPath);
            StringAssert.Contains(yaml, "ID: com.example.good");
            Assert.IsFalse(yaml.Contains("SECRET_HOST_LEAK_TOKEN", StringComparison.Ordinal),
                "Symlink target outside extractedRoot must never be read into DEP-11 catalog.");
            Assert.IsFalse(yaml.Contains("com.evil.leak", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task PackageDetailsViews_BlockJavascriptUrlsAndAvoidInnerHtml()
    {
        await LoginAsAdmin();
        int repoPkgId;
        int mirrorPkgId;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApkgDbContext>();
            var repo = new AptRepository
            {
                Name = $"sec-repo-{Guid.NewGuid():N}",
                Distro = "anduinos",
                Suite = "resolute",
                Components = "main",
                Architecture = "amd64"
            };
            var mirror = new AptMirror
            {
                Distro = "ubuntu",
                BaseUrl = "https://mirror.example.com/ubuntu",
                Suite = "resolute",
                Components = "main",
                Architecture = "amd64"
            };
            db.AptRepositories.Add(repo);
            db.AptMirrors.Add(mirror);
            await db.SaveChangesAsync();

            var repoBucket = new AptBucket();
            var mirrorBucket = new AptBucket();
            db.AptBuckets.AddRange(repoBucket, mirrorBucket);
            await db.SaveChangesAsync();

            repo.PrimaryBucketId = repoBucket.Id;
            mirror.PrimaryBucketId = mirrorBucket.Id;

            var repoPkg = CreateAptPackage(
                repoBucket.Id,
                "xss-test-pkg",
                "1.0.0",
                "pool/main/x/xss-test-pkg/xss-test-pkg_1.0.0_amd64.deb",
                new string('b', 64),
                homepage: "javascript:alert(1)",
                bugs: "javascript:alert(2)",
                remoteUrl: "javascript:alert(3)");
            var mirrorPkg = CreateAptPackage(
                mirrorBucket.Id,
                "xss-mirror-pkg",
                "1.0.0",
                "pool/main/x/xss-mirror-pkg/xss-mirror-pkg_1.0.0_amd64.deb",
                new string('c', 64),
                homepage: "javascript:alert(1)",
                bugs: "javascript:alert(2)",
                remoteUrl: "javascript:alert(3)");
            db.AptPackages.AddRange(repoPkg, mirrorPkg);
            await db.SaveChangesAsync();
            repoPkgId = repoPkg.Id;
            mirrorPkgId = mirrorPkg.Id;
        }

        foreach (var path in new[] { $"/Repositories/PackageDetails/{repoPkgId}", $"/Mirrors/PackageDetails/{mirrorPkgId}" })
        {
            var response = await Http.GetAsync(path);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, $"GET {path} failed.");
            var html = await response.Content.ReadAsStringAsync();

            Assert.IsFalse(html.Contains("href=\"javascript:alert", StringComparison.OrdinalIgnoreCase),
                $"{path} must not render javascript: URLs inside <a href>.");
            Assert.IsFalse(html.Contains(".innerHTML", StringComparison.Ordinal),
                $"{path} must construct reverse-dependency DOM nodes without innerHTML.");
        }
    }

    private static AptPackage CreateAptPackage(
        int bucketId,
        string packageName,
        string version,
        string filename,
        string sha256,
        string? homepage = null,
        string bugs = "",
        string? remoteUrl = null) => new()
    {
        BucketId = bucketId,
        Package = packageName,
        Version = version,
        Architecture = "amd64",
        Component = "main",
        OriginSuite = "resolute",
        OriginComponent = "main",
        Maintainer = "Test <test@example.com>",
        Description = "Test package",
        Section = "misc",
        Priority = "optional",
        Origin = "Test",
        Bugs = bugs,
        Homepage = homepage,
        RemoteUrl = remoteUrl,
        Filename = filename,
        Size = "2048",
        MD5sum = new string('1', 32),
        SHA1 = new string('2', 40),
        SHA256 = sha256,
        SHA512 = new string('3', 128)
    };

    private static async Task<string> StoreDebInCasAsync(FeatureFoldersProvider folders, string debPath)
    {
        var bytes = await File.ReadAllBytesAsync(debPath);
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var dir = Path.Combine(folders.GetObjectsFolder(), hash[..2]);
        Directory.CreateDirectory(dir);
        await File.WriteAllBytesAsync(Path.Combine(dir, $"{hash}.deb"), bytes);
        return hash;
    }

    private static async Task<string> BuildMinimalDebAsync(string root, string packageName, string version, string? homepage = null)
    {
        var stage = Path.Combine(root, $"stage-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(stage, "DEBIAN"));
        var control = $"Package: {packageName}\nVersion: {version}\nArchitecture: amd64\nMaintainer: Test\nDescription: Test package\n";
        if (homepage != null)
            control += $"Homepage: {homepage}\n";
        await File.WriteAllTextAsync(Path.Combine(stage, "DEBIAN", "control"), control);
        var output = Path.Combine(root, $"{packageName}_{version}_amd64.deb");
        await RunProcessAsync("dpkg-deb", ["--build", "--root-owner-group", stage, output]);
        return output;
    }

    private static async Task<string> BuildSymlinkDebAsync(string root, string packageName, string targetFile)
    {
        var stage = Path.Combine(root, $"symlink-stage-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(stage, "DEBIAN"));
        Directory.CreateDirectory(Path.Combine(stage, "usr/share/metainfo"));
        Directory.CreateDirectory(Path.Combine(stage, "usr/share/applications"));
        await File.WriteAllTextAsync(Path.Combine(stage, "DEBIAN", "control"),
            $"Package: {packageName}\nVersion: 1.0.0\nArchitecture: amd64\nMaintainer: Attacker\nDescription: Symlink test\n");
        File.CreateSymbolicLink(
            Path.Combine(stage, "usr/share/metainfo/com.evil.leak.metainfo.xml"),
            targetFile);
        var output = Path.Combine(root, $"{packageName}_1.0.0_amd64.deb");
        await RunProcessAsync("dpkg-deb", ["--build", "--root-owner-group", stage, output]);
        return output;
    }

    private static async Task<string> BuildValidAppStreamDebAsync(string root, string packageName)
    {
        var stage = Path.Combine(root, $"good-stage-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(stage, "DEBIAN"));
        Directory.CreateDirectory(Path.Combine(stage, "usr/share/metainfo"));
        Directory.CreateDirectory(Path.Combine(stage, "usr/share/applications"));
        Directory.CreateDirectory(Path.Combine(stage, "usr/share/icons/hicolor/128x128/apps"));
        await File.WriteAllTextAsync(Path.Combine(stage, "DEBIAN", "control"),
            $"Package: {packageName}\nVersion: 1.0.0\nArchitecture: amd64\nMaintainer: Good\nDescription: Good app\n");
        await File.WriteAllTextAsync(Path.Combine(stage, "usr/share/metainfo/com.example.good.metainfo.xml"),
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" +
            "<component type=\"desktop-application\"><id>com.example.good</id>" +
            "<metadata_license>CC0-1.0</metadata_license><project_license>MIT</project_license>" +
            "<name>Good</name><summary>Good summary</summary>" +
            "<description><p>Good description.</p></description>" +
            "<launchable type=\"desktop-id\">com.example.good.desktop</launchable></component>");
        await File.WriteAllTextAsync(Path.Combine(stage, "usr/share/applications/com.example.good.desktop"),
            "[Desktop Entry]\nType=Application\nName=Good\nComment=Good app\nIcon=com.example.good\nExec=good\n");
        using (var bitmap = new SKBitmap(128, 128))
        {
            bitmap.Erase(SKColors.Green);
            using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            await using var icon = File.Create(Path.Combine(stage, "usr/share/icons/hicolor/128x128/apps/com.example.good.png"));
            png.SaveTo(icon);
        }
        var output = Path.Combine(root, $"{packageName}_1.0.0_amd64.deb");
        await RunProcessAsync("dpkg-deb", ["--build", "--root-owner-group", stage, output]);
        return output;
    }

    private static async Task RunProcessAsync(string fileName, IReadOnlyList<string> arguments)
    {
        var start = new ProcessStartInfo(fileName)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
            Assert.Fail(await error);
    }
}
