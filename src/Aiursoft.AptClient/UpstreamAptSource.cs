using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Security.Cryptography;

namespace Aiursoft.AptClient;

public class UpstreamAptSource
{
    public string BaseUrl { get; }
    public string Suite { get; }
    public string? SignedBy { get; }
    public IReadOnlyList<string> SignedByKeyrings { get; }
    public bool AllowInsecure { get; }

    /// <summary>
    /// Total number of attempts for transient HTTP/timeout/IO failures (1 = no retries).
    /// </summary>
    public int MaxAttempts { get; set; } = 3;

    /// <summary>
    /// Initial backoff delay before retrying a transient failure (doubles per attempt).
    /// </summary>
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromSeconds(2);

    private Dictionary<string, string>? _trustedHashes;
    private bool _isVerified;
    private readonly SemaphoreSlim _verifyLock = new(1, 1);

    public string? VerificationLog { get; private set; }

    public string? ContentHash { get; private set; }

    public UpstreamAptSource(string baseUrl, string suite, string? signedBy, bool allowInsecure = false, Func<HttpClient>? httpClientFactory = null)
        : this(baseUrl, suite, string.IsNullOrWhiteSpace(signedBy) ? [] : [signedBy], allowInsecure, httpClientFactory)
    {
    }

    public UpstreamAptSource(string baseUrl, string suite, IEnumerable<string>? signedByKeyrings, bool allowInsecure = false, Func<HttpClient>? httpClientFactory = null)
    {
        // Ensure BaseUrl ends with /
        BaseUrl = baseUrl.EndsWith("/") ? baseUrl : baseUrl + "/";
        Suite = suite;
        SignedByKeyrings = (signedByKeyrings ?? [])
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        SignedBy = SignedByKeyrings.FirstOrDefault();
        AllowInsecure = allowInsecure;
        _httpClientFactory = httpClientFactory ?? (() => new HttpClient());
    }

    private readonly Func<HttpClient> _httpClientFactory;

    /// <summary>
    /// Ensures the repository metadata (InRelease) is downloaded and verified.
    /// </summary>
    public Task EnsureVerifiedAsync(Action<string, long>? progress = null)
        => EnsureVerifiedCoreAsync(forceRefresh: false, progress);

    private async Task EnsureVerifiedCoreAsync(bool forceRefresh, Action<string, long>? progress)
    {
        if (!forceRefresh && _isVerified && _trustedHashes != null) return;

        await _verifyLock.WaitAsync();
        try
        {
            if (!forceRefresh && _isVerified && _trustedHashes != null) return;

            var inReleaseUrl = $"{BaseUrl}dists/{Suite}/InRelease";
            var releaseUrl = $"{BaseUrl}dists/{Suite}/Release";

            // 1. Download InRelease (fall back to Release only if InRelease is not found)
            byte[] releaseBytes;
            try
            {
                var inReleaseBytes = await DownloadBytesWithRetryAsync(inReleaseUrl, progress, allowNotFound: true);
                if (inReleaseBytes != null)
                {
                    releaseBytes = inReleaseBytes;
                }
                else
                {
                    releaseBytes = (await DownloadBytesWithRetryAsync(releaseUrl, progress, allowNotFound: false))!;
                }
            }
            catch (HttpRequestException ex)
            {
                throw new Exception($"Failed to download InRelease or Release for {Suite}", ex);
            }
            catch (TaskCanceledException ex)
            {
                throw new Exception($"Timed out downloading InRelease or Release for {Suite}", ex);
            }
            catch (IOException ex)
            {
                throw new Exception($"Failed to download InRelease or Release for {Suite}", ex);
            }

            // 2. Verify Signature and extract verified plaintext
            byte[] trustedReleaseBytes;
            if (AllowInsecure)
            {
                VerificationLog = "Verification skipped: AllowInsecure is true.";
                trustedReleaseBytes = releaseBytes;
            }
            else if (SignedByKeyrings.Count == 0)
            {
                throw new InvalidOperationException(
                    $"Mirror '{Suite}' requires a GPG key (SignedBy) because AllowInsecure is false. " +
                    "Either set a keyring path or enable AllowInsecure.");
            }
            else
            {
                var (isValid, log, verifiedContent) = await AptGpgVerifier.VerifyInReleaseWithContentAsync(releaseBytes, SignedByKeyrings);
                VerificationLog = log;
                if (!isValid || verifiedContent == null)
                {
                    throw new Exception($"GPG Verification failed for {Suite} using key {string.Join(", ", SignedByKeyrings)}");
                }

                trustedReleaseBytes = verifiedContent;
            }

            // 3. Parse Hashes strictly from gpgv-verified plaintext (or raw bytes only when AllowInsecure is explicitly true).
            var newContentHash = BitConverter.ToString(SHA256.HashData(trustedReleaseBytes)).Replace("-", "").ToLowerInvariant();
            var content = System.Text.Encoding.UTF8.GetString(trustedReleaseBytes);
            _trustedHashes = DebianPackageParser.ParseInRelease(content);
            ContentHash = newContentHash;
            _isVerified = true;
        }
        finally
        {
            _verifyLock.Release();
        }
    }

    public async Task<IEnumerable<string>> GetSupportedFilesAsync()
    {
        if (!_isVerified) await EnsureVerifiedAsync();
        return _trustedHashes?.Keys ?? Enumerable.Empty<string>();
    }

    /// <summary>
    /// Downloads a file that MUST exist in the trusted hash list.
    /// Automatically retries transient network/timeout/5xx errors, and refreshes InRelease once
    /// if a mirror updates metadata mid-fetch causing a transient hash mismatch.
    /// </summary>
    public Task<Stream> GetValidatedStreamAsync(string relativePath, Action<string, long>? progress = null)
        => GetValidatedStreamAsync(relativePath, progress, maxAttemptsOverride: null);

    internal async Task<Stream> GetValidatedStreamAsync(string relativePath, Action<string, long>? progress, int? maxAttemptsOverride)
    {
        // Ensure verification
        if (!_isVerified) await EnsureVerifiedAsync(progress);

        for (var hashAttempt = 0; hashAttempt < 2; hashAttempt++)
        {
            var expectedHash = ResolveExpectedHash(relativePath);
            var url = $"{BaseUrl}dists/{Suite}/{relativePath}";
            var data = (await DownloadBytesWithRetryAsync(url, progress, allowNotFound: false, maxAttemptsOverride))!;

            if (expectedHash == null)
            {
                return new MemoryStream(data);
            }

            using var hasher = AptChecksum.FromDigest(expectedHash).CreateHasher();
            var actualHashBytes = hasher.ComputeHash(data);
            var actualHash = BitConverter.ToString(actualHashBytes).Replace("-", "").ToLowerInvariant();

            if (string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                return new MemoryStream(data);
            }

            if (hashAttempt == 0)
            {
                var previousReleaseHash = ContentHash;
                await EnsureVerifiedCoreAsync(forceRefresh: true, progress);
                if (!string.Equals(ContentHash, previousReleaseHash, StringComparison.OrdinalIgnoreCase))
                {
                    // Mirror rotated InRelease while we were fetching the index; retry once with refreshed hashes.
                    continue;
                }
            }

            throw new Exception($"Hash mismatch for {url}.\nExpected: {expectedHash}\nActual:   {actualHash}");
        }

        throw new InvalidOperationException($"Unexpected validation loop exit for {relativePath}.");
    }

    private string? ResolveExpectedHash(string relativePath)
    {
        if (_trustedHashes == null || !_trustedHashes.TryGetValue(relativePath, out var expectedHash))
        {
            if (!string.IsNullOrWhiteSpace(SignedBy))
            {
                throw new Exception($"File {relativePath} is not listed in InRelease checksums! Cannot trust it.");
            }
            return null;
        }

        return expectedHash;
    }

    private async Task<byte[]?> DownloadBytesWithRetryAsync(
        string url,
        Action<string, long>? progress,
        bool allowNotFound,
        int? maxAttemptsOverride = null)
    {
        var attempts = Math.Max(1, maxAttemptsOverride ?? MaxAttempts);
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                using var client = _httpClientFactory();
                using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
                if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }

                response.EnsureSuccessStatusCode();
                var totalBytes = response.Content.Headers.ContentLength ?? 0;
                progress?.Invoke(url, totalBytes);
                return await response.Content.ReadAsByteArrayAsync();
            }
            catch (Exception ex) when (attempt < attempts && IsTransientException(ex))
            {
                await DelayBeforeRetryAsync(attempt);
            }
        }

        throw new InvalidOperationException($"Unexpected retry loop exit for {url}.");
    }

    internal Task DelayBeforeRetryAsync(int attempt)
    {
        if (RetryBaseDelay <= TimeSpan.Zero)
        {
            return Task.CompletedTask;
        }

        var factor = 1 << Math.Min(attempt - 1, 6);
        var delay = TimeSpan.FromMilliseconds(RetryBaseDelay.TotalMilliseconds * factor);
        return Task.Delay(delay);
    }

    internal static bool IsTransientException(Exception ex)
    {
        return ex switch
        {
            HttpRequestException httpEx => httpEx.StatusCode is null || IsTransientStatusCode(httpEx.StatusCode.Value),
            TaskCanceledException => true,
            IOException => true,
            _ => false
        };
    }

    internal static bool IsTransientStatusCode(HttpStatusCode statusCode)
    {
        return statusCode == HttpStatusCode.RequestTimeout
            || statusCode == HttpStatusCode.TooManyRequests
            || (int)statusCode >= 500;
    }

    [ExcludeFromCodeCoverage]
    public override string ToString() => $"{BaseUrl} ({Suite})";
}
