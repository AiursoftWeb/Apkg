using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Text;
using Aiursoft.Apkg.Sdk.Models;
using Aiursoft.AptClient;

namespace Aiursoft.Apkg.Sdk.Services;

/// <summary>
/// Downloads and caches APT Packages.gz indexes from an apt server,
/// returning the set of available package names (including virtual packages via Provides:).
/// </summary>
public class AptPackageIndexClient
{
    private readonly HttpClient _http;

    // Cache key: "{aptUrl}|{suite}|{component}|{binArch}"
    private readonly ConcurrentDictionary<string, Task<IReadOnlySet<string>>> _cache = new();

    internal int MaxAttempts { get; set; } = 3;
    internal TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromSeconds(2);

    public AptPackageIndexClient(HttpClient http)
    {
        _http = http;
    }

    /// <summary>Checks exact published versions using only public APT metadata.</summary>
    public async Task<bool> IsPublishedAsync(PackageBuildPlan plan, string serverUrl)
    {
        foreach (var target in plan.Targets)
        {
            var suiteUrl = $"{serverUrl.TrimEnd('/')}/artifacts/{Uri.EscapeDataString(plan.Distro)}"
                           + $"/dists/{Uri.EscapeDataString(target.Suite)}";
            var architectures = new[] { target.Architecture };
            if (target.Architecture == "all")
            {
                // Architecture-independent packages are repeated in the native indexes.
                var releaseBytes = await DownloadBytesWithRetryAsync($"{suiteUrl}/Release", allowNotFound: true, CancellationToken.None);
                if (releaseBytes == null)
                    return false;
                using var content = new MemoryStream(releaseBytes);
                var metadata = DebianPackageParser.Parse(content).FirstOrDefault();
                if (metadata == null || !metadata.TryGetValue("Architectures", out var available))
                    return false;
                architectures = available.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (architectures.Length == 0)
                    return false;
            }

            foreach (var architecture in architectures)
            {
                var url = $"{suiteUrl}/{Uri.EscapeDataString(plan.Component)}"
                          + $"/binary-{Uri.EscapeDataString(architecture)}/Packages.gz";
                var indexBytes = await DownloadBytesWithRetryAsync(url, allowNotFound: true, CancellationToken.None);
                if (indexBytes == null)
                    return false;
                using var stream = new MemoryStream(indexBytes);
                using var gzip = new GZipStream(stream, CompressionMode.Decompress);
                if (!DebianPackageParser.Parse(gzip).Any(package =>
                        package.GetValueOrDefault("Package") == plan.Name
                        && package.GetValueOrDefault("Version") == target.Version
                        && package.GetValueOrDefault("Architecture") == target.Architecture))
                    return false;
            }
        }

        return plan.Targets.Count > 0;
    }

    /// <summary>
    /// Returns all package names available in the given suite on the apt server.
    /// Checks main + universe components, binary-all + binary-{arch}.
    /// Results are cached for the lifetime of this service instance.
    /// </summary>
    public async Task<IReadOnlySet<string>> GetAvailablePackagesAsync(
        string aptServerUrl,
        string suite,
        string arch = "amd64",
        CancellationToken ct = default)
    {
        var combined = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var component in new[] { "main", "universe" })
        foreach (var binArch in new[] { "binary-all", $"binary-{arch}" })
        {
            var key = $"{aptServerUrl}|{suite}|{component}|{binArch}";
            var task = _cache.GetOrAdd(key,
                _ => FetchPackagesAsync(aptServerUrl, suite, component, binArch, ct));
            IReadOnlySet<string> packages;
            try
            {
                packages = await task;
            }
            catch
            {
                // Do not poison the cache with a transient failure.
                _cache.TryRemove(new KeyValuePair<string, Task<IReadOnlySet<string>>>(key, task));
                throw;
            }

            foreach (var p in packages)
                combined.Add(p);
        }

        return combined;
    }

    private async Task<IReadOnlySet<string>> FetchPackagesAsync(
        string aptServerUrl, string suite, string component, string binArch, CancellationToken ct)
    {
        var url = $"{aptServerUrl.TrimEnd('/')}/dists/{suite}/{component}/{binArch}/Packages.gz";
        var bytes = await DownloadBytesWithRetryAsync(url, allowNotFound: true, ct);

        // 404 means this arch/component combination simply doesn't exist on this mirror
        // (e.g. some mirrors omit binary-all since arch=all packages are already in binary-amd64).
        // Treat as empty rather than an error.
        if (bytes == null)
            return new HashSet<string>();

        return ParsePackagesGz(bytes);
    }

    private async Task<byte[]?> DownloadBytesWithRetryAsync(string url, bool allowNotFound, CancellationToken ct)
    {
        var attempts = Math.Max(1, MaxAttempts);
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                using var response = await _http.GetAsync(url, ct);
                if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
                    return null;

                response.EnsureSuccessStatusCode();
                return await response.Content.ReadAsByteArrayAsync(ct);
            }
            catch (Exception ex) when (attempt < attempts && IsTransient(ex, ct))
            {
                if (RetryBaseDelay > TimeSpan.Zero)
                {
                    var factor = 1 << Math.Min(attempt - 1, 6);
                    await Task.Delay(TimeSpan.FromMilliseconds(RetryBaseDelay.TotalMilliseconds * factor), ct);
                }
            }
        }

        throw new InvalidOperationException($"Unexpected retry loop exit for {url}.");
    }

    private static bool IsTransient(Exception ex, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return false;

        return ex switch
        {
            HttpRequestException httpEx => httpEx.StatusCode is null
                || httpEx.StatusCode == HttpStatusCode.RequestTimeout
                || httpEx.StatusCode == HttpStatusCode.TooManyRequests
                || (int)httpEx.StatusCode >= 500,
            TaskCanceledException => true,
            IOException => true,
            _ => false
        };
    }

    private static IReadOnlySet<string> ParsePackagesGz(byte[] gzippedData)
    {
        var packages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        using var ms = new MemoryStream(gzippedData);
        using var gz = new GZipStream(ms, CompressionMode.Decompress);
        using var reader = new StreamReader(gz, Encoding.UTF8);

        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            if (line.StartsWith("Package: ", StringComparison.Ordinal))
            {
                packages.Add(line[9..].Trim());
            }
            else if (line.StartsWith("Provides: ", StringComparison.Ordinal))
            {
                // "Provides: gsettings-backend, foo (= 1.0), bar"
                foreach (var token in line[10..].Split(','))
                {
                    var name = token.Trim();
                    var parenIdx = name.IndexOf('(');
                    if (parenIdx > 0)
                        name = name[..parenIdx].Trim();
                    if (!string.IsNullOrEmpty(name))
                        packages.Add(name);
                }
            }
        }

        return packages;
    }
}
