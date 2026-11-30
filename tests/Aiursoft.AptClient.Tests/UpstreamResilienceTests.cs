using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Aiursoft.AptClient.Tests;

[TestClass]
public class UpstreamResilienceTests
{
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

    private static string BuildPackagesText(string name = "plymouth-theme-spinner", string version = "24.004.60-5ubuntu7", string arch = "amd64", byte[]? debBytes = null)
    {
        debBytes ??= Encoding.UTF8.GetBytes("fake deb payload");
        return $"""
            Package: {name}
            Version: {version}
            Architecture: {arch}
            Maintainer: Ubuntu Developers <ubuntu-devel-discuss@lists.ubuntu.com>
            Description: boot animation
            Section: misc
            Priority: optional
            Filename: pool/main/p/plymouth/{name}_{version}_{arch}.deb
            Size: {debBytes.Length}
            SHA256: {Sha256Hex(debBytes)}

            """;
    }

    private static string BuildInRelease(params (string RelPath, byte[] Data)[] files)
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

    [TestMethod]
    public async Task EnsureVerifiedAsync_TransientTimeoutAnd503_RetriesAndSucceeds()
    {
        var packagesGz = CompressGzip(BuildPackagesText());
        var inRelease = BuildInRelease(("main/binary-amd64/Packages.gz", packagesGz));
        var inReleaseCalls = 0;
        var releaseCalls = 0;

        var handler = new DelegateHttpMessageHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.EndsWith("/InRelease", StringComparison.Ordinal))
            {
                inReleaseCalls++;
                if (inReleaseCalls == 1)
                    throw new TaskCanceledException("Simulated timeout");
                if (inReleaseCalls == 2)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(inRelease)
                });
            }
            if (url.EndsWith("/Release", StringComparison.Ordinal))
            {
                releaseCalls++;
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var repo = new UpstreamAptSource("https://mock.local/ubuntu/", "resolute", signedBy: null, allowInsecure: true,
            httpClientFactory: () => new HttpClient(handler, disposeHandler: false))
        {
            MaxAttempts = 3,
            RetryBaseDelay = TimeSpan.Zero
        };

        await repo.EnsureVerifiedAsync();

        Assert.AreEqual(3, inReleaseCalls);
        Assert.AreEqual(0, releaseCalls, "Should retry InRelease on transient errors instead of falling back to Release.");
    }

    [TestMethod]
    public async Task EnsureVerifiedAsync_InRelease404_FallsBackToReleaseWithoutRetrying()
    {
        var packagesGz = CompressGzip(BuildPackagesText());
        var release = BuildInRelease(("main/binary-amd64/Packages.gz", packagesGz));
        var inReleaseCalls = 0;
        var releaseCalls = 0;

        var handler = new DelegateHttpMessageHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.EndsWith("/InRelease", StringComparison.Ordinal))
            {
                inReleaseCalls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }
            if (url.EndsWith("/Release", StringComparison.Ordinal))
            {
                releaseCalls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(release)
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var repo = new UpstreamAptSource("https://mock.local/ubuntu/", "resolute", signedBy: null, allowInsecure: true,
            httpClientFactory: () => new HttpClient(handler, disposeHandler: false))
        {
            MaxAttempts = 3,
            RetryBaseDelay = TimeSpan.Zero
        };

        await repo.EnsureVerifiedAsync();

        Assert.AreEqual(1, inReleaseCalls, "404 on InRelease must not be retried.");
        Assert.AreEqual(1, releaseCalls);
    }

    [TestMethod]
    public async Task GetValidatedStreamAsync_TransientTimeoutAnd502_RetriesAndSucceeds()
    {
        var packagesGz = CompressGzip(BuildPackagesText());
        var inRelease = BuildInRelease(("main/binary-amd64/Packages.gz", packagesGz));
        var gzCalls = 0;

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
                gzCalls++;
                if (gzCalls == 1)
                    throw new TaskCanceledException("Simulated 100s timeout");
                if (gzCalls == 2)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(packagesGz)
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var repo = new UpstreamAptSource("https://mock.local/ubuntu/", "resolute", signedBy: null, allowInsecure: true,
            httpClientFactory: () => new HttpClient(handler, disposeHandler: false))
        {
            MaxAttempts = 3,
            RetryBaseDelay = TimeSpan.Zero
        };

        var source = new AptPackageSource(repo, "main", "amd64", () => new HttpClient(handler, disposeHandler: false));
        var packages = await source.FetchPackagesAsync().ToListAsync();

        Assert.AreEqual(3, gzCalls);
        Assert.HasCount(1, packages);
        Assert.AreEqual("plymouth-theme-spinner", packages[0].Package.Package);
    }

    [TestMethod]
    public async Task GetValidatedStreamAsync_HashMismatchDuringMirrorSync_RefreshesInReleaseAndSelfHeals()
    {
        var oldPackagesGz = CompressGzip(BuildPackagesText(version: "1.0-1"));
        var newPackagesGz = CompressGzip(BuildPackagesText(version: "1.0-2"));
        var oldInRelease = BuildInRelease(("main/binary-amd64/Packages.gz", oldPackagesGz));
        var newInRelease = BuildInRelease(("main/binary-amd64/Packages.gz", newPackagesGz));
        var inReleaseCalls = 0;
        var gzCalls = 0;

        var handler = new DelegateHttpMessageHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.EndsWith("/InRelease", StringComparison.Ordinal))
            {
                inReleaseCalls++;
                var content = inReleaseCalls == 1 ? oldInRelease : newInRelease;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(content)
                });
            }
            if (url.EndsWith("/Packages.gz", StringComparison.Ordinal))
            {
                gzCalls++;
                // Mirror already swapped Packages.gz to the new version
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(newPackagesGz)
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var repo = new UpstreamAptSource("https://mock.local/ubuntu/", "resolute", signedBy: null, allowInsecure: true,
            httpClientFactory: () => new HttpClient(handler, disposeHandler: false))
        {
            MaxAttempts = 2,
            RetryBaseDelay = TimeSpan.Zero
        };

        var source = new AptPackageSource(repo, "main", "amd64", () => new HttpClient(handler, disposeHandler: false));
        var packages = await source.FetchPackagesAsync().ToListAsync();

        Assert.AreEqual(2, inReleaseCalls, "Should refresh InRelease once after hash mismatch.");
        Assert.AreEqual(2, gzCalls);
        Assert.HasCount(1, packages);
        Assert.AreEqual("1.0-2", packages[0].Package.Version);
    }

    [TestMethod]
    public async Task GetValidatedStreamAsync_PersistentHashMismatchWithUnchangedInRelease_FailsImmediately()
    {
        var expectedBytes = CompressGzip(BuildPackagesText(version: "1.0-1"));
        var tamperedBytes = CompressGzip(BuildPackagesText(version: "1.0-evil"));
        var inRelease = BuildInRelease(("main/binary-amd64/Packages.gz", expectedBytes));
        var gzCalls = 0;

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
                gzCalls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(tamperedBytes)
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var repo = new UpstreamAptSource("https://mock.local/ubuntu/", "resolute", signedBy: null, allowInsecure: true,
            httpClientFactory: () => new HttpClient(handler, disposeHandler: false))
        {
            MaxAttempts = 3,
            RetryBaseDelay = TimeSpan.Zero
        };

        var ex = await Assert.ThrowsExactlyAsync<Exception>(
            () => repo.GetValidatedStreamAsync("main/binary-amd64/Packages.gz"));
        StringAssert.StartsWith(ex.Message, "Hash mismatch for ");
        Assert.AreEqual(1, gzCalls, "Should not re-download Packages.gz if InRelease did not change.");
    }

    [TestMethod]
    public async Task FetchPackagesAsync_PackagesXzTimesOut_FallsBackToVerifiedPackagesGz()
    {
        var fakeXzBytes = Encoding.UTF8.GetBytes("unused-xz-hash-entry");
        var packagesGz = CompressGzip(BuildPackagesText(name: "plymouth-theme-spinner", version: "24.004.60-5ubuntu7"));
        var inRelease = BuildInRelease(
            ("main/binary-amd64/Packages.xz", fakeXzBytes),
            ("main/binary-amd64/Packages.gz", packagesGz));
        var xzCalls = 0;
        var gzCalls = 0;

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
                xzCalls++;
                throw new TaskCanceledException("Packages.xz timed out on mirror");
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

        var repo = new UpstreamAptSource("https://mock.local/ubuntu/", "resolute", signedBy: null, allowInsecure: true,
            httpClientFactory: () => new HttpClient(handler, disposeHandler: false))
        {
            MaxAttempts = 2,
            RetryBaseDelay = TimeSpan.Zero
        };

        var source = new AptPackageSource(repo, "main", "amd64", () => new HttpClient(handler, disposeHandler: false));
        var packages = await source.FetchPackagesAsync().ToListAsync();

        Assert.AreEqual(1, xzCalls, "Should fall back immediately to Packages.gz after Packages.xz fails in round 1.");
        Assert.AreEqual(1, gzCalls);
        Assert.HasCount(1, packages);
        Assert.AreEqual("plymouth-theme-spinner", packages[0].Package.Package);
        Assert.AreEqual("24.004.60-5ubuntu7", packages[0].Package.Version);
    }

    [TestMethod]
    public async Task FetchPackagesAsync_AllFormatsFail_ThrowsDetailedError()
    {
        var fakeXzBytes = Encoding.UTF8.GetBytes("xz");
        var fakeGzBytes = Encoding.UTF8.GetBytes("gz");
        var inRelease = BuildInRelease(
            ("main/binary-amd64/Packages.xz", fakeXzBytes),
            ("main/binary-amd64/Packages.gz", fakeGzBytes));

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
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        });

        var repo = new UpstreamAptSource("https://mock.local/ubuntu/", "resolute", signedBy: null, allowInsecure: true,
            httpClientFactory: () => new HttpClient(handler, disposeHandler: false))
        {
            MaxAttempts = 1,
            RetryBaseDelay = TimeSpan.Zero
        };

        var source = new AptPackageSource(repo, "main", "amd64", () => new HttpClient(handler, disposeHandler: false));
        var ex = await Assert.ThrowsExactlyAsync<Exception>(() => source.FetchPackagesAsync().ToListAsync());
        StringAssert.Contains(ex.Message, "Packages.xz");
        StringAssert.Contains(ex.Message, "Packages.gz");
    }

    [TestMethod]
    public async Task DownloadPackageAsync_TransientIoAnd503_RetriesAndVerifiesChecksum()
    {
        var debBytes = Encoding.UTF8.GetBytes("valid deb file bytes");
        var packagesGz = CompressGzip(BuildPackagesText(name: "demo", version: "1.2.3", debBytes: debBytes));
        var inRelease = BuildInRelease(("main/binary-amd64/Packages.gz", packagesGz));
        var debCalls = 0;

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
            if (url.EndsWith(".deb", StringComparison.Ordinal))
            {
                debCalls++;
                if (debCalls == 1)
                    throw new IOException("Connection reset by peer");
                if (debCalls == 2)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(debBytes)
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var repo = new UpstreamAptSource("https://mock.local/ubuntu/", "resolute", signedBy: null, allowInsecure: true,
            httpClientFactory: () => new HttpClient(handler, disposeHandler: false))
        {
            MaxAttempts = 3,
            RetryBaseDelay = TimeSpan.Zero
        };

        var source = new AptPackageSource(repo, "main", "amd64", () => new HttpClient(handler, disposeHandler: false));
        var pkg = (await source.FetchPackagesAsync().ToListAsync()).Single().Package;

        var destPath = Path.Combine(Path.GetTempPath(), $"apt-retry-{Guid.NewGuid():N}.deb");
        try
        {
            await source.DownloadPackageAsync(pkg, destPath);
            Assert.AreEqual(3, debCalls);
            Assert.IsTrue(File.Exists(destPath));
            Assert.IsFalse(File.Exists(destPath + ".tmp"));
            CollectionAssert.AreEqual(debBytes, await File.ReadAllBytesAsync(destPath));
        }
        finally
        {
            if (File.Exists(destPath)) File.Delete(destPath);
            if (File.Exists(destPath + ".tmp")) File.Delete(destPath + ".tmp");
        }
    }


    [TestMethod]
    public async Task FetchPackagesAsync_AllFormatsTransientlyFailThenRecover_RetriesAcrossRounds()
    {
        var fakeXzBytes = Encoding.UTF8.GetBytes("unused-xz");
        var packagesGz = CompressGzip(BuildPackagesText(name: "plymouth-theme-spinner", version: "24.004.60-5ubuntu7"));
        var inRelease = BuildInRelease(
            ("main/binary-amd64/Packages.xz", fakeXzBytes),
            ("main/binary-amd64/Packages.gz", packagesGz));
        var xzCalls = 0;
        var gzCalls = 0;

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
                xzCalls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }
            if (url.EndsWith("/Packages.gz", StringComparison.Ordinal))
            {
                gzCalls++;
                if (gzCalls == 1)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(packagesGz)
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var repo = new UpstreamAptSource("https://mock.local/ubuntu/", "resolute", signedBy: null, allowInsecure: true,
            httpClientFactory: () => new HttpClient(handler, disposeHandler: false))
        {
            MaxAttempts = 3,
            RetryBaseDelay = TimeSpan.Zero
        };

        var source = new AptPackageSource(repo, "main", "amd64", () => new HttpClient(handler, disposeHandler: false));
        var packages = await source.FetchPackagesAsync().ToListAsync();

        Assert.AreEqual(2, xzCalls);
        Assert.AreEqual(2, gzCalls);
        Assert.HasCount(1, packages);
    }

    private sealed class DelegateHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request);
    }
}
