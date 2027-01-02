using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Aiursoft.Apkg.Sdk.Models;
using Aiursoft.Apkg.Sdk.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aiursoft.Apkg.Sdk.Tests;

[TestClass]
public class UpstreamAptResilienceTests
{
    private static string _gpgHome = null!;
    private static string _testKeyringPath = null!;

    [ClassInitialize]
    public static void InitTestGpgKey(TestContext _)
    {
        _gpgHome = Path.Combine(Path.GetTempPath(), $"apkg-sdk-gpg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_gpgHome);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(_gpgHome, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        RunGpg(_gpgHome, "--batch --pinentry-mode loopback --passphrase '' --quick-gen-key \"Apkg SDK Test Key\" default default");
        _testKeyringPath = Path.Combine(_gpgHome, "test-keyring.asc");
        var armoredKey = RunGpg(_gpgHome, "--export --armor \"Apkg SDK Test Key\"");
        File.WriteAllText(_testKeyringPath, armoredKey);
    }

    [ClassCleanup]
    public static void CleanupTestGpgKey()
    {
        if (!string.IsNullOrWhiteSpace(_gpgHome) && Directory.Exists(_gpgHome))
        {
            try { Directory.Delete(_gpgHome, recursive: true); }
            catch (Exception) { /* best-effort */ }
        }
    }

    private static string RunGpg(string home, string args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "gpg",
            Arguments = $"--homedir \"{home}\" --no-random-seed-file {args}",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start gpg process.");
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"gpg exited with {process.ExitCode}: {stderr}");
        }
        return stdout;
    }

    private static string SignContent(string gpgHome, string unsignedContent)
    {
        var inputPath = Path.Combine(gpgHome, $"inrelease-{Guid.NewGuid():N}.txt");
        var outputPath = inputPath + ".asc";
        try
        {
            File.WriteAllText(inputPath, unsignedContent);
            RunGpg(gpgHome, $"--batch --yes --pinentry-mode loopback --passphrase '' --clearsign --output \"{outputPath}\" \"{inputPath}\"");
            return File.ReadAllText(outputPath);
        }
        finally
        {
            if (File.Exists(inputPath)) File.Delete(inputPath);
            if (File.Exists(outputPath)) File.Delete(outputPath);
        }
    }

    private static string BuildUnsignedInRelease(params (string RelPath, byte[] Data)[] files)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Origin: Mock");
        sb.AppendLine("Suite: resolute");
        sb.AppendLine("SHA256:");
        foreach (var (relPath, data) in files)
        {
            sb.AppendLine($" {Sha256Hex(data)} {data.Length} {relPath}");
        }
        return sb.ToString();
    }
    private static byte[] CompressGzip(string content)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionMode.Compress))
        using (var sw = new StreamWriter(gz, Encoding.UTF8))
        {
            sw.Write(content);
        }
        return ms.ToArray();
    }

    private static string Sha256Hex(byte[] data)
        => Convert.ToHexStringLower(SHA256.HashData(data));

    private static string BuildPackagesIndex(string packageName, string version, string arch)
    {
        var fakeDeb = Encoding.UTF8.GetBytes($"{packageName}-{version}");
        return $"""
            Package: {packageName}
            Version: {version}
            Architecture: {arch}
            Maintainer: Ubuntu Developers <ubuntu-devel-discuss@lists.ubuntu.com>
            Description: upstream test package
            Section: misc
            Priority: optional
            Filename: pool/main/p/{packageName}/{packageName}_{version}_{arch}.deb
            Size: {fakeDeb.Length}
            SHA256: {Sha256Hex(fakeDeb)}

            """;
    }

    private static string BuildInRelease(params (string RelPath, byte[] Data)[] files)
        => SignContent(_gpgHome, BuildUnsignedInRelease(files));

    private static AosprojProject CreateUpstreamProject(
        string upstreamPackage = "plymouth-theme-spinner",
        string upstreamArch = "$(Arch)")
    {
        return new AosprojProject
        {
            PackageName = "plymouth-anduinos",
            PackageVersion = "2.1.0+$(UpstreamVersion)-1+$(SuiteShortName)",
            Maintainer = "Test <test@example.com>",
            PackageDescription = "Derived package",
            TargetDistro = "anduinos",
            TargetSuites = "resolute-addon",
            SuiteShortNameMap = "resolute-addon=resolute",
            TargetArchitectures = "amd64",
            Component = "main",
            UpstreamUrls = [new() { Value = "https://mirror.mock.local/ubuntu" }],
            UpstreamDistro = "ubuntu",
            UpstreamPackage = upstreamPackage,
            UpstreamSuite = "$(Suite)",
            UpstreamSuiteMapping = "resolute-addon=resolute",
            UpstreamComponent = "$(Component)",
            UpstreamArch = upstreamArch
        };
    }

    private static DebBuilder CreateBuilder(DelegateHttpMessageHandler handler, int maxAttempts = 2)
    {
        var builder = new DebBuilder(new ConditionEvaluator(), NullLogger<DebBuilder>.Instance)
        {
            HttpClientFactory = () => new HttpClient(handler, disposeHandler: false),
            UpstreamMaxAttempts = maxAttempts,
            UpstreamRetryBaseDelay = TimeSpan.Zero,
            SystemKeyringProvider = () => [_testKeyringPath]
        };
        return builder;
    }

    [TestMethod]
    public async Task ResolvePackageVersionAsync_UpstreamIndexTimeout_PropagatesFetchErrorInsteadOfNotFound()
    {
        var fakeXz = Encoding.UTF8.GetBytes("xz-entry");
        var inRelease = BuildInRelease(("main/binary-amd64/Packages.xz", fakeXz));

        var handler = new DelegateHttpMessageHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.EndsWith("/InRelease", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(inRelease)
                });
            }
            if (url.EndsWith("/Packages.xz", StringComparison.Ordinal))
            {
                throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing.");
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var builder = CreateBuilder(handler, maxAttempts: 2);
        var project = CreateUpstreamProject();

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            builder.ResolvePackageVersionAsync("/tmp", project, "anduinos", "resolute-addon", "amd64"));

        StringAssert.Contains(ex.Message, "Failed to fetch upstream APT package index");
        Assert.IsFalse(ex.Message.Contains("not found in", StringComparison.OrdinalIgnoreCase),
            $"Must not misreport a network timeout as 'not found'. Actual: {ex.Message}");
    }

    [TestMethod]
    public async Task ResolvePackageVersionAsync_InReleaseTimeout_PropagatesVerificationError()
    {
        var handler = new DelegateHttpMessageHandler(_ =>
            throw new TaskCanceledException("Simulated InRelease timeout"));

        var builder = CreateBuilder(handler, maxAttempts: 2);
        var project = CreateUpstreamProject();

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            builder.ResolvePackageVersionAsync("/tmp", project, "anduinos", "resolute-addon", "amd64"));

        StringAssert.Contains(ex.Message, "Failed to verify upstream APT repository");
        Assert.IsFalse(ex.Message.Contains("not found in", StringComparison.OrdinalIgnoreCase),
            $"Must not misreport an InRelease timeout as 'not found'. Actual: {ex.Message}");
    }

    [TestMethod]
    public async Task ResolvePackageVersionAsync_PackagesXzTimesOut_FallsBackToPackagesGzAndResolvesVersion()
    {
        var fakeXz = Encoding.UTF8.GetBytes("xz-entry");
        var packagesGz = CompressGzip(BuildPackagesIndex("plymouth-theme-spinner", "24.004.60-5ubuntu7", "amd64"));
        var inRelease = BuildInRelease(
            ("main/binary-amd64/Packages.xz", fakeXz),
            ("main/binary-amd64/Packages.gz", packagesGz));
        var requestedUrls = new List<string>();

        var handler = new DelegateHttpMessageHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            requestedUrls.Add(url);
            if (url.EndsWith("/InRelease", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(inRelease)
                });
            }
            if (url.EndsWith("/Packages.xz", StringComparison.Ordinal))
            {
                throw new TaskCanceledException("Simulated Packages.xz stall");
            }
            if (url.EndsWith("/Packages.gz", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(packagesGz)
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var builder = CreateBuilder(handler, maxAttempts: 2);
        var project = CreateUpstreamProject();

        var version = await builder.ResolvePackageVersionAsync("/tmp", project, "anduinos", "resolute-addon", "amd64");

        Assert.AreEqual("2.1.0+24.004.60-5ubuntu7-1+resolute", version);
        Assert.IsFalse(requestedUrls.Any(u => u.Contains("binary-all", StringComparison.Ordinal)),
            "Should skip binary-all without HTTP requests when InRelease does not list binary-all.");
    }

    [TestMethod]
    public async Task ResolvePackageVersionAsync_CachesRepoAndIndexAcrossRepeatedResolutions()
    {
        var packagesGz = CompressGzip(BuildPackagesIndex("plymouth-theme-spinner", "24.004.60-5ubuntu7", "amd64"));
        var inRelease = BuildInRelease(("main/binary-amd64/Packages.gz", packagesGz));
        var inReleaseCalls = 0;
        var gzCalls = 0;

        var handler = new DelegateHttpMessageHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.EndsWith("/InRelease", StringComparison.Ordinal))
            {
                inReleaseCalls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(inRelease)
                });
            }
            if (url.EndsWith("/Packages.gz", StringComparison.Ordinal))
            {
                gzCalls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(packagesGz)
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var builder = CreateBuilder(handler);
        var project = CreateUpstreamProject();

        var v1 = await builder.ResolvePackageVersionAsync("/tmp", project, "anduinos", "resolute-addon", "amd64");
        var v2 = await builder.ResolvePackageVersionAsync("/tmp", project, "anduinos", "resolute-addon", "amd64");

        Assert.AreEqual("2.1.0+24.004.60-5ubuntu7-1+resolute", v1);
        Assert.AreEqual(v1, v2);
        Assert.AreEqual(1, inReleaseCalls, "InRelease should be cached across repeated resolutions.");
        Assert.AreEqual(1, gzCalls, "Packages index should be cached across repeated resolutions.");
    }

    [TestMethod]
    public async Task ResolvePackageVersionAsync_GenuineMissingPackage_ReportsNotFound()
    {
        var packagesGz = CompressGzip(BuildPackagesIndex("other-package", "1.0-1", "amd64"));
        var inRelease = BuildInRelease(("main/binary-amd64/Packages.gz", packagesGz));

        var handler = new DelegateHttpMessageHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.EndsWith("/InRelease", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(inRelease)
                });
            }
            if (url.EndsWith("/Packages.gz", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(packagesGz)
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var builder = CreateBuilder(handler);
        var project = CreateUpstreamProject(upstreamPackage: "nonexistent-pkg");

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            builder.ResolvePackageVersionAsync("/tmp", project, "anduinos", "resolute-addon", "amd64"));

        StringAssert.Contains(ex.Message, "Package 'nonexistent-pkg' not found in");
    }

    [TestMethod]
    public async Task AptPackageIndexClient_TransientFailure_RetriesAndEvictsFaultedCacheEntries()
    {
        var packagesGz = CompressGzip("Package: dracut\nProvides: initramfs-tool\n\n");
        var mainCalls = 0;

        var handler = new DelegateHttpMessageHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("/main/binary-amd64/Packages.gz", StringComparison.Ordinal))
            {
                mainCalls++;
                // First 2 calls fail (exhausting MaxAttempts=2 on first invocation), 3rd call succeeds on second invocation.
                if (mainCalls <= 2)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(packagesGz)
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var http = new HttpClient(handler);
        var client = new AptPackageIndexClient(http)
        {
            MaxAttempts = 2,
            RetryBaseDelay = TimeSpan.Zero
        };

        // Call 1 exhausts retries and throws
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() =>
            client.GetAvailablePackagesAsync("https://mirror.mock.local/ubuntu", "resolute"));

        // Call 2 must NOT see a cached faulted task; it retries and succeeds
        var available = await client.GetAvailablePackagesAsync("https://mirror.mock.local/ubuntu", "resolute");
        Assert.IsTrue(available.Contains("dracut"));
        Assert.IsTrue(available.Contains("initramfs-tool"));
        Assert.AreEqual(3, mainCalls);
    }

    /// <summary>
    /// Regression test for P0-073: omitting UpstreamSignedBy on a remote URL must NEVER silently
    /// fall back to allowInsecure=true; an unsigned InRelease must fail closed.
    /// </summary>
    [TestMethod]
    public async Task ResolvePackageVersionAsync_NoUpstreamSignedBy_UnsignedInRelease_FailsClosed()
    {
        var packagesGz = CompressGzip(BuildPackagesIndex("plymouth-theme-spinner", "24.004.60-5ubuntu7", "amd64"));
        var unsignedInRelease = BuildUnsignedInRelease(("main/binary-amd64/Packages.gz", packagesGz));

        var handler = new DelegateHttpMessageHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.EndsWith("/InRelease", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(unsignedInRelease)
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var builder = CreateBuilder(handler);
        var project = CreateUpstreamProject();

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            builder.ResolvePackageVersionAsync("/tmp", project, "anduinos", "resolute-addon", "amd64"));

        StringAssert.Contains(ex.Message, "GPG Verification failed");
    }

    /// <summary>
    /// Regression test for P0-073: omitting UpstreamSignedBy when no system APT keyrings exist
    /// must fail closed with an actionable error.
    /// </summary>
    [TestMethod]
    public async Task ResolvePackageVersionAsync_NoUpstreamSignedBy_EmptySystemTrustStore_FailsClosed()
    {
        var handler = new DelegateHttpMessageHandler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)));

        var builder = CreateBuilder(handler);
        builder.SystemKeyringProvider = () => [];
        var project = CreateUpstreamProject();

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            builder.ResolvePackageVersionAsync("/tmp", project, "anduinos", "resolute-addon", "amd64"));

        StringAssert.Contains(ex.Message, "No GPG keyring is available");
        StringAssert.Contains(ex.Message, "UpstreamSignedBy");
    }

    /// <summary>
    /// Regression test for P0-073: an InRelease signed by a key outside the trusted system keyrings
    /// must be rejected.
    /// </summary>
    [TestMethod]
    public async Task ResolvePackageVersionAsync_NoUpstreamSignedBy_UntrustedKeySignature_FailsClosed()
    {
        var untrustedHome = Path.Combine(Path.GetTempPath(), $"apkg-untrusted-gpg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(untrustedHome);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(untrustedHome, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        try
        {
            RunGpg(untrustedHome, "--batch --pinentry-mode loopback --passphrase '' --quick-gen-key \"Untrusted Key\" default default");
            var packagesGz = CompressGzip(BuildPackagesIndex("plymouth-theme-spinner", "24.004.60-5ubuntu7", "amd64"));
            var untrustedInRelease = SignContent(untrustedHome, BuildUnsignedInRelease(("main/binary-amd64/Packages.gz", packagesGz)));

            var handler = new DelegateHttpMessageHandler(req =>
            {
                var url = req.RequestUri!.ToString();
                if (url.EndsWith("/InRelease", StringComparison.Ordinal))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(untrustedInRelease)
                    });
                }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            });

            var builder = CreateBuilder(handler);
            var project = CreateUpstreamProject();

            var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                builder.ResolvePackageVersionAsync("/tmp", project, "anduinos", "resolute-addon", "amd64"));

            StringAssert.Contains(ex.Message, "GPG Verification failed");
        }
        finally
        {
            try { Directory.Delete(untrustedHome, recursive: true); }
            catch (Exception) { /* best-effort */ }
        }
    }

    private sealed class DelegateHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request);
    }
}
