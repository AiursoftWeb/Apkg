namespace Aiursoft.Apkg.Services;

public static class SafeUrlHelper
{
    /// <summary>
    /// Returns an absolute http/https URL if valid, or null for unsafe/non-HTTP schemes (e.g. javascript:, data:).
    /// </summary>
    public static string? TryGetSafeHttpUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        var trimmed = url.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return null;

        return uri.Scheme is "http" or "https" ? uri.AbsoluteUri : null;
    }
}
