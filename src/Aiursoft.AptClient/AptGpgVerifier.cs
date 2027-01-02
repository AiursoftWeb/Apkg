using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Aiursoft.AptClient;

public class AptGpgVerifier
{
    private const string DefaultSystemTrustedKeyringFile = "/etc/apt/trusted.gpg";
    private const string DefaultSystemTrustedKeyringDirectory = "/etc/apt/trusted.gpg.d";

    /// <summary>
    /// Discovers non-empty APT system trusted keyrings from /etc/apt/trusted.gpg and /etc/apt/trusted.gpg.d/.
    /// </summary>
    public static IReadOnlyList<string> GetSystemTrustedKeyrings(
        string trustedKeyringFile = DefaultSystemTrustedKeyringFile,
        string trustedKeyringDirectory = DefaultSystemTrustedKeyringDirectory)
    {
        var keyrings = new List<string>();
        if (!string.IsNullOrWhiteSpace(trustedKeyringFile) &&
            File.Exists(trustedKeyringFile) &&
            new FileInfo(trustedKeyringFile).Length > 0)
        {
            keyrings.Add(trustedKeyringFile);
        }

        if (!string.IsNullOrWhiteSpace(trustedKeyringDirectory) && Directory.Exists(trustedKeyringDirectory))
        {
            var dirKeyrings = Directory
                .EnumerateFiles(trustedKeyringDirectory)
                .Where(path =>
                    (path.EndsWith(".gpg", StringComparison.OrdinalIgnoreCase) ||
                     path.EndsWith(".asc", StringComparison.OrdinalIgnoreCase)) &&
                    new FileInfo(path).Length > 0)
                .OrderBy(path => path, StringComparer.Ordinal);
            keyrings.AddRange(dirKeyrings);
        }

        return keyrings;
    }

    /// <summary>
    /// Verifies the signature of a given content using the specified keyring.
    /// InRelease files contain the signature inline (clear-signed).
    /// </summary>
    public static async Task<(bool IsValid, string Log)> VerifyInReleaseAsync(byte[] inReleaseData, string keyringPath)
    {
        if (string.IsNullOrWhiteSpace(keyringPath))
            return (false, "Keyring path must not be empty.");

        if (!File.Exists(keyringPath))
        {
            var err = $"[Warning] Keyring not found: {keyringPath}";
            Console.Error.WriteLine(err);
            return (false, err);
        }

        var (isValid, log, _) = await VerifyInReleaseWithContentAsync(inReleaseData, [keyringPath]);
        return (isValid, log);
    }

    /// <summary>
    /// Verifies the inline signature of an InRelease payload against one or more keyrings and returns
    /// the cryptographically verified plaintext extracted by gpgv --output.
    /// </summary>
    public static async Task<(bool IsValid, string Log, byte[]? VerifiedContent)> VerifyInReleaseWithContentAsync(
        byte[] inReleaseData,
        IEnumerable<string> keyringPaths)
    {
        var keyrings = keyringPaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (keyrings.Length == 0)
            return (false, "No GPG keyring paths were provided for verification.", null);

        var missing = keyrings.Where(path => !File.Exists(path)).ToArray();
        if (missing.Length == keyrings.Length)
        {
            var err = $"[Warning] Keyring not found: {string.Join(", ", missing)}";
            Console.Error.WriteLine(err);
            return (false, err, null);
        }

        var existingKeyrings = keyrings.Where(File.Exists).ToArray();

        // Write content to a temp file
        var tempFile = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(tempFile, inReleaseData);
            return await VerifyFileWithContentAsync(tempFile, existingKeyrings);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    // String overload for compatibility if needed (but we prefer byte[])
    [ExcludeFromCodeCoverage]
    public static async Task<(bool IsValid, string Log)> VerifyInReleaseAsync(string inReleaseContent, string keyringPath)
    {
        return await VerifyInReleaseAsync(Encoding.UTF8.GetBytes(inReleaseContent), keyringPath);
    }

    /// <summary>
    /// Verifies a file (InRelease or detached signature pair) using gpgv.
    /// Automatically converts ASCII-armored keyrings to binary format
    /// (gpgv only accepts binary OpenPGP keyring format, RFC 4880 §4).
    /// </summary>
    public static async Task<(bool IsValid, string Log)> VerifyFileAsync(string signedFilePath, string keyringPath)
    {
        if (string.IsNullOrWhiteSpace(keyringPath))
            return (false, "Keyring path must not be empty.");

        if (!File.Exists(keyringPath))
        {
            var err = $"[Warning] Keyring not found: {keyringPath}";
            Console.Error.WriteLine(err);
            return (false, err);
        }

        var (isValid, log, _) = await VerifyFileWithContentAsync(signedFilePath, [keyringPath]);
        return (isValid, log);
    }

    /// <summary>
    /// Verifies a signed file using gpgv against one or more keyrings and extracts the verified plaintext
    /// via --output so unsigned surrounding text cannot pollute parsed metadata.
    /// </summary>
    public static async Task<(bool IsValid, string Log, byte[]? VerifiedContent)> VerifyFileWithContentAsync(
        string signedFilePath,
        IEnumerable<string> keyringPaths)
    {
        var keyrings = keyringPaths
            .Where(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (keyrings.Length == 0)
            return (false, "No valid GPG keyring files found for verification.", null);

        var tempKeyrings = new List<string>();
        var verifiedOutputPath = Path.Combine(Path.GetTempPath(), $"apkg-gpgv-{Guid.NewGuid():N}.verified");

        try
        {
            var resolvedKeyrings = new List<string>(keyrings.Length);
            foreach (var keyringPath in keyrings)
            {
                var actualKeyring = keyringPath;
                var firstLine = await ReadFirstLineAsync(keyringPath);
                if (firstLine != null && firstLine.StartsWith("-----BEGIN PGP", StringComparison.Ordinal))
                {
                    var tempKeyring = Path.Combine(Path.GetTempPath(), $"apkg-keyring-{Guid.NewGuid():N}.gpg");
                    tempKeyrings.Add(tempKeyring);
                    var dearmorPsi = new ProcessStartInfo
                    {
                        FileName = "gpg",
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    dearmorPsi.ArgumentList.Add("--batch");
                    dearmorPsi.ArgumentList.Add("--no-tty");
                    dearmorPsi.ArgumentList.Add("--dearmor");
                    dearmorPsi.ArgumentList.Add("--output");
                    dearmorPsi.ArgumentList.Add(tempKeyring);
                    dearmorPsi.ArgumentList.Add(keyringPath);

                    using var dearmorProcess = Process.Start(dearmorPsi);
                    if (dearmorProcess == null)
                        return (false, "Failed to start gpg dearmor process.", null);
                    await dearmorProcess.WaitForExitAsync();
                    if (dearmorProcess.ExitCode != 0)
                    {
                        var dearmorErr = await dearmorProcess.StandardError.ReadToEndAsync();
                        return (false, $"Failed to dearmor keyring '{keyringPath}': {dearmorErr}", null);
                    }
                    actualKeyring = tempKeyring;
                }

                resolvedKeyrings.Add(actualKeyring);
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = "gpgv",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("--status-fd");
            startInfo.ArgumentList.Add("1");
            startInfo.ArgumentList.Add("--output");
            startInfo.ArgumentList.Add(verifiedOutputPath);
            foreach (var actualKeyring in resolvedKeyrings)
            {
                startInfo.ArgumentList.Add("--keyring");
                startInfo.ArgumentList.Add(actualKeyring);
            }
            startInfo.ArgumentList.Add(signedFilePath);

            using var process = Process.Start(startInfo);
            if (process == null) return (false, "Failed to start gpgv process.", null);

            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();

            await process.WaitForExitAsync();

            var output = await outputTask;
            var err = await errorTask;
            var log = $"Output:\n{output}\nError:\n{err}";

            // A good signature packet alone does not mean verification succeeded.
            if (process.ExitCode == 0 &&
                output.Contains("[GNUPG:] VALIDSIG", StringComparison.Ordinal) &&
                File.Exists(verifiedOutputPath))
            {
                var verifiedContent = await File.ReadAllBytesAsync(verifiedOutputPath);
                if (verifiedContent.Length > 0)
                {
                    return (true, log, verifiedContent);
                }
            }

            // If we are here, verification failed.
            if (!string.IsNullOrWhiteSpace(err))
            {
                Console.Error.WriteLine($"[GPG Error on {signedFilePath}] code {process.ExitCode}:\n{err}");
            }
            return (false, log, null);
        }
        catch (Exception ex)
        {
            var msg = $"Error running gpgv: {ex.Message}";
            Console.Error.WriteLine(msg);
            return (false, msg, null);
        }
        finally
        {
            if (File.Exists(verifiedOutputPath))
                File.Delete(verifiedOutputPath);
            foreach (var tempKeyring in tempKeyrings)
            {
                if (File.Exists(tempKeyring))
                    File.Delete(tempKeyring);
            }
        }
    }

    private static async Task<string?> ReadFirstLineAsync(string path)
    {
        try
        {
            using var reader = new StreamReader(path, Encoding.UTF8);
            return await reader.ReadLineAsync();
        }
        catch
        {
            return null;
        }
    }
}
