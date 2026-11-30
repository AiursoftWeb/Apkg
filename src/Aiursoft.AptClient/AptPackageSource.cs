using System.IO.Compression;
using System.Runtime.ExceptionServices;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Aiursoft.AptClient.Tests")]

namespace Aiursoft.AptClient;

using Abstractions;

public class AptPackageSource
{
    private readonly UpstreamAptSource _repository;

    public string Component { get; }
    public string Arch { get; }

    // Legacy properties for compatibility if needed (or remove them)
    public string ServerUrl => _repository.BaseUrl;
    public string Suite => _repository.Suite;

    private readonly Func<HttpClient> _httpClientFactory;

    public AptPackageSource(UpstreamAptSource repository, string component, string arch, Func<HttpClient>? httpClientFactory = null)
    {
        _repository = repository;
        Component = component;
        Arch = arch;
        _httpClientFactory = httpClientFactory ?? (() => new HttpClient());
    }

    public async IAsyncEnumerable<DebianPackageFromApt> FetchPackagesAsync(Action<string, long>? progress = null)
    {
        // 1. Get supported files from repository
        var supportedFiles = (await _repository.GetSupportedFilesAsync()).ToList();

        // 2. Construct candidate paths in order of preference (xz -> gz -> raw)
        var relPathXz = $"{Component}/binary-{Arch}/Packages.xz";
        var relPathGz = $"{Component}/binary-{Arch}/Packages.gz";
        var relPathRaw = $"{Component}/binary-{Arch}/Packages";

        var candidates = new List<(string RelativePath, Func<Stream, Stream> WrapStream)>();
        if (supportedFiles.Contains(relPathXz, StringComparer.OrdinalIgnoreCase))
        {
            candidates.Add((relPathXz, raw => new SharpCompress.Compressors.Xz.XZStream(raw)));
        }
        if (supportedFiles.Contains(relPathGz, StringComparer.OrdinalIgnoreCase))
        {
            candidates.Add((relPathGz, raw => new GZipStream(raw, CompressionMode.Decompress)));
        }
        if (supportedFiles.Contains(relPathRaw, StringComparer.OrdinalIgnoreCase))
        {
            candidates.Add((relPathRaw, raw => raw));
        }

        if (candidates.Count == 0)
        {
            throw new FileNotFoundException($"None of the supported package formats (xz, gz, raw) were found in the repository for {Component}/{Arch} in suite {_repository.Suite}. Available files: {string.Join(", ", supportedFiles.Where(f => f.Contains($"{Component}/binary-{Arch}")))}");
        }

        Stream? stream = null;
        List<string>? failures = null;
        Exception? lastException = null;
        var maxRounds = Math.Max(1, _repository.MaxAttempts);

        // Try verified formats round-by-round (xz -> gz -> raw) so a stalled or missing format
        // immediately falls back to another verified format before waiting on retry backoff.
        for (var round = 1; round <= maxRounds && stream == null; round++)
        {
            var roundFailures = new List<string>();
            var anyTransient = false;

            foreach (var (relativePath, wrapStream) in candidates)
            {
                try
                {
                    var rawStream = await _repository.GetValidatedStreamAsync(relativePath, progress, maxAttemptsOverride: 1);
                    stream = wrapStream(rawStream);
                    break;
                }
                catch (Exception ex)
                {
                    lastException = ex;
                    roundFailures.Add($"{relativePath}: {ex.Message}");
                    if (UpstreamAptSource.IsTransientException(ex))
                    {
                        anyTransient = true;
                    }
                }
            }

            if (stream != null)
            {
                break;
            }

            failures = roundFailures;
            if (!anyTransient || round >= maxRounds)
            {
                break;
            }

            await _repository.DelayBeforeRetryAsync(round);
        }

        if (stream == null)
        {
            if (candidates.Count == 1 && lastException != null)
            {
                ExceptionDispatchInfo.Capture(lastException).Throw();
            }

            throw new Exception(
                $"Failed to fetch package index for {Component}/{Arch} in suite {_repository.Suite} across {candidates.Count} format(s): {string.Join("; ", failures ?? [])}",
                lastException);
        }

        // 3. Parse
        using (stream)
        {
            var dicts = DebianPackageParser.Parse(stream);
            foreach (var dict in dicts)
            {
                var pkg = DebianPackageParser.MapToPackage(dict, Suite, Component);
                yield return new DebianPackageFromApt { Package = pkg, Source = this };
            }
        }
    }

    /// <summary>
    /// Downloads a specific package (.deb) and verifies its strongest advertised checksum.
    /// Automatically retries transient network/timeout/5xx failures.
    /// </summary>
    public async Task DownloadPackageAsync(DebianPackage package, string destinationPath, Action<long, long>? progress = null)
    {
        var checksum = AptChecksum.ForPackage(package);

        // Filename in package is relative to the repository root (e.g. pool/main/a/acl/acl_2.2.53-6_amd64.deb)
        var url = $"{_repository.BaseUrl}{package.Filename}";

        // Ensure directory exists
        var dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var attempts = Math.Max(1, _repository.MaxAttempts);
        var tempFile = destinationPath + ".tmp";

        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                using var client = _httpClientFactory();
                using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
                response.EnsureSuccessStatusCode();

                var totalBytes = response.Content.Headers.ContentLength ?? 0;
                using var stream = await response.Content.ReadAsStreamAsync();

                var buffer = new byte[8192];
                int bytesRead;
                long totalRead = 0;

                // Use a temporary file for download to avoid partial files
                using (var tempFs = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    while ((bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length)) > 0)
                    {
                        await tempFs.WriteAsync(buffer, 0, bytesRead);
                        totalRead += bytesRead;
                        progress?.Invoke(totalRead, totalBytes);
                    }
                }

                // Verify
                using (var verifyStream = File.OpenRead(tempFile))
                using (var hasher = checksum.CreateHasher())
                {
                    var hashBytes = await hasher.ComputeHashAsync(verifyStream);
                    var actualHash = BitConverter.ToString(hashBytes).Replace("-", "").ToLowerInvariant();

                    if (!string.Equals(actualHash, checksum.Value, StringComparison.OrdinalIgnoreCase))
                    {
                        File.Delete(tempFile);
                        throw new System.Security.SecurityException($"Package hash mismatch! \nUrl: {url}\nExpected: {checksum.Value}\nActual:   {actualHash}");
                    }
                }

                // Move to final destination
                if (File.Exists(destinationPath)) File.Delete(destinationPath);
                File.Move(tempFile, destinationPath);
                return;
            }
            catch (Exception ex) when (attempt < attempts && UpstreamAptSource.IsTransientException(ex))
            {
                if (File.Exists(tempFile)) File.Delete(tempFile);
                await _repository.DelayBeforeRetryAsync(attempt);
            }
            catch
            {
                if (File.Exists(tempFile)) File.Delete(tempFile);
                throw;
            }
        }
    }
}
