using System.CommandLine;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Aiursoft.Apkg.Sdk.Models;
using Aiursoft.Apkg.Sdk.Services;
using Aiursoft.CommandFramework.Framework;
using Aiursoft.CommandFramework.Models;
using Aiursoft.CommandFramework.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Aiursoft.Apkg.Client.Handlers;

public partial class AddSourceHandler : ExecutableCommandHandlerBuilder
{
    private const string SourcesDirectory = "/etc/apt/sources.list.d";
    private const string KeyringsDirectory = "/usr/share/keyrings";

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeFileNameRegex();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._/+:-]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeDeb822TokenRegex();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeArchitectureTokenRegex();

    protected override string Name => "add-source";
    protected override string Description => "Add an APT source from an Apkg source config URL.";

    private static readonly Option<string> UrlOption =
        new(name: "--url", aliases: ["-u"])
        {
            Description = "Source config URL (e.g. https://server/api/sources/42).",
            Required = true
        };

    protected override IEnumerable<Option> GetCommandOptions() =>
    [
        UrlOption,
        CommonOptionsProvider.DryRunOption,
    ];

    protected override async Task Execute(ParseResult context)
    {
        var verbose = context.GetValue(CommonOptionsProvider.VerboseOption);
        var dryRun = context.GetValue(CommonOptionsProvider.DryRunOption);
        var url = context.GetValue(UrlOption)!;

        var sourceUri = ValidateHttpUrl(url, "source URL");

        if (!IsRunningAsRoot())
            throw new InvalidOperationException($"This command requires root privileges. Try: sudo env \"PATH=$PATH\" apkg add-source {url}");

        var services = ServiceBuilder
            .CreateCommandHostBuilder<Startup>(verbose)
            .Build()
            .Services;

        var sourceService = services.GetRequiredService<ApkgSourceService>();
        var httpClientFactory = services.GetRequiredService<IHttpClientFactory>();
        var logger = services.GetRequiredService<ILogger<AddSourceHandler>>();

        logger.LogInformation("Fetching source config from {Url}", sourceUri.AbsoluteUri);
        var config = await sourceService.GetSourceConfigAsync(sourceUri.AbsoluteUri);

        var sourcesPath = ResolveSafeFilePath(SourcesDirectory, config.SourcesFileName, [".sources"], "sourcesFileName");
        var keyringPath = string.IsNullOrWhiteSpace(config.KeyFileName)
            ? null
            : ResolveSafeFilePath(KeyringsDirectory, config.KeyFileName, [".gpg", ".asc"], "keyFileName");

        if (config.EnableGpgSign)
        {
            if (string.IsNullOrWhiteSpace(config.KeyUrl) || string.IsNullOrWhiteSpace(config.KeyFileName) || string.IsNullOrWhiteSpace(keyringPath))
                throw new InvalidOperationException("The source config requires GPG signing, but keyUrl or keyFileName is missing.");

            var keyUri = ValidateDownstreamUrl(config.KeyUrl, sourceUri, "keyUrl");

            logger.LogInformation("Downloading repository signing key from {KeyUrl}", keyUri.AbsoluteUri);
            if (dryRun)
            {
                logger.LogInformation("Dry run: would write keyring to {KeyringPath}", keyringPath);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(keyringPath)!);
                using var httpClient = httpClientFactory.CreateClient();
                var armoredKey = await DownloadBytesAsync(httpClient, keyUri.AbsoluteUri);
                var dearmoredKey = await DearmorAsync(armoredKey);
                await File.WriteAllBytesAsync(keyringPath, dearmoredKey);
            }
        }

        var sourcesContent = BuildSourcesContent(config, sourceUri.AbsoluteUri, keyringPath);
        logger.LogInformation("Preparing source file at {SourcesPath}", sourcesPath);
        if (dryRun)
        {
            logger.LogInformation("Dry run: would write source file:{NewLine}{Content}", Environment.NewLine, sourcesContent);
            logger.LogInformation("Dry run: would run apt-get update");
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(sourcesPath)!);
        await File.WriteAllTextAsync(sourcesPath, sourcesContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        logger.LogInformation("Running apt-get update...");
        await RunProcessAsync("apt-get", ["update"], "apt-get update failed.");
        logger.LogInformation("Source '{Name}' added successfully.", config.Name);
    }

    internal static Uri ValidateHttpUrl(string url, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(url) || ContainsControlCharacters(url))
            throw new InvalidOperationException($"Invalid {fieldName}: value must be a single-line HTTP(S) URL.");

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new InvalidOperationException($"Invalid {fieldName}: '{url}' must use http or https.");
        }

        return uri;
    }

    internal static Uri ValidateDownstreamUrl(string url, Uri sourceUri, string fieldName)
    {
        var uri = ValidateHttpUrl(url, fieldName);
        if (sourceUri.Scheme == Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException(
                $"Invalid {fieldName}: '{url}' cannot downgrade from an HTTPS source URL to plaintext HTTP.");
        }

        return uri;
    }

    internal static string ResolveSafeFilePath(
        string baseDirectory,
        string? fileName,
        IReadOnlyList<string> allowedExtensions,
        string fieldName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || ContainsControlCharacters(fileName))
            throw new InvalidOperationException($"Invalid {fieldName}: filename is required.");

        var trimmed = fileName.Trim();
        if (trimmed.Contains('/') ||
            trimmed.Contains('\\') ||
            trimmed.Contains("..", StringComparison.Ordinal) ||
            !SafeFileNameRegex().IsMatch(trimmed))
        {
            throw new InvalidOperationException($"Invalid {fieldName}: '{fileName}' must be a plain filename without path segments.");
        }

        if (!allowedExtensions.Any(ext => trimmed.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(
                $"Invalid {fieldName}: '{fileName}' must end with {string.Join(" or ", allowedExtensions)}.");
        }

        var fullBase = Path.GetFullPath(baseDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var fullTarget = Path.GetFullPath(Path.Combine(baseDirectory, trimmed));
        if (!fullTarget.StartsWith(fullBase, StringComparison.Ordinal))
            throw new InvalidOperationException($"Invalid {fieldName}: resolved path escapes '{baseDirectory}'.");

        return fullTarget;
    }

    internal static string BuildSourcesContent(SourceConfig config, string sourceUrl, string? keyringPath)
    {
        var sourceUri = ValidateHttpUrl(sourceUrl, "source URL");
        var aptBaseUri = ValidateDownstreamUrl(config.AptBaseUrl, sourceUri, "aptBaseUrl");
        var suite = ValidateSingleToken(config.Suite, "suite", SafeDeb822TokenRegex());
        var components = NormalizeComponents(config.Components);
        var architectures = NormalizeArchitectures(config.Architecture);

        var builder = new StringBuilder()
            .AppendLine("# Added by apkg add-source")
            .AppendLine($"# Source: {sourceUri.AbsoluteUri}")
            .AppendLine("Types: deb")
            .AppendLine($"URIs: {aptBaseUri.AbsoluteUri}")
            .AppendLine($"Suites: {suite}")
            .AppendLine($"Components: {components}")
            .AppendLine($"Architectures: {architectures}");

        if (config.EnableGpgSign)
        {
            if (string.IsNullOrWhiteSpace(keyringPath))
                throw new InvalidOperationException("A signed source requires a keyring path.");

            var normalizedKeyring = ValidateContainedKeyringPath(keyringPath);
            builder.AppendLine($"Signed-By: {normalizedKeyring}");
        }
        else
        {
            builder.AppendLine("Trusted: yes");
        }

        return builder.ToString();
    }

    private static string ValidateContainedKeyringPath(string keyringPath)
    {
        if (ContainsControlCharacters(keyringPath) || keyringPath.Any(char.IsWhiteSpace))
            throw new InvalidOperationException("Keyring path must not contain whitespace or control characters.");

        var fullBase = Path.GetFullPath(KeyringsDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(keyringPath);
        if (!fullPath.StartsWith(fullBase, StringComparison.Ordinal))
            throw new InvalidOperationException($"Keyring path '{keyringPath}' must reside under '{KeyringsDirectory}'.");

        return fullPath;
    }

    private static string ValidateSingleToken(string? value, string fieldName, Regex pattern)
    {
        if (string.IsNullOrWhiteSpace(value) || ContainsControlCharacters(value))
            throw new InvalidOperationException($"Invalid {fieldName}: value is required and must not contain control characters.");

        var trimmed = value.Trim();
        if (trimmed.Contains("..", StringComparison.Ordinal) || !pattern.IsMatch(trimmed))
            throw new InvalidOperationException($"Invalid {fieldName}: '{value}' contains forbidden characters.");

        return trimmed;
    }

    private static string NormalizeArchitectures(string? architectures)
    {
        if (string.IsNullOrWhiteSpace(architectures) || ContainsControlCharacters(architectures))
            throw new InvalidOperationException("Invalid architecture: value is required and must not contain control characters.");

        var values = architectures
            .Split([',', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (values.Length == 0)
            throw new InvalidOperationException("Invalid architecture: at least one architecture is required.");

        foreach (var value in values)
        {
            if (!SafeArchitectureTokenRegex().IsMatch(value))
                throw new InvalidOperationException($"Invalid architecture token: '{value}'.");
        }

        return string.Join(' ', values);
    }

    private static string NormalizeComponents(string? components)
    {
        if (components != null && ContainsControlCharacters(components))
            throw new InvalidOperationException("Invalid components: value must not contain control characters.");

        var values = (components ?? string.Empty)
            .Split([',', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (values.Length == 0)
            return "main";

        foreach (var value in values)
        {
            if (value.Contains("..", StringComparison.Ordinal) || !SafeDeb822TokenRegex().IsMatch(value))
                throw new InvalidOperationException($"Invalid component token: '{value}'.");
        }

        return string.Join(' ', values);
    }

    private static bool ContainsControlCharacters(string value)
        => value.Any(c => char.IsControl(c));

    private static bool IsRunningAsRoot()
    {
        const string statusPath = "/proc/self/status";
        if (File.Exists(statusPath))
        {
            foreach (var line in File.ReadLines(statusPath))
            {
                if (!line.StartsWith("Uid:", StringComparison.Ordinal))
                    continue;

                var parts = line[4..]
                    .Split(['\t', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (parts.Length >= 2 && int.TryParse(parts[1], out var effectiveUid))
                    return effectiveUid == 0;
            }
        }

        return string.Equals(Environment.UserName, "root", StringComparison.Ordinal);
    }

    private static async Task<byte[]> DownloadBytesAsync(HttpClient httpClient, string url)
    {
        using var response = await httpClient.GetAsync(url);
        var body = await response.Content.ReadAsByteArrayAsync();

        if (!response.IsSuccessStatusCode)
        {
            var text = Encoding.UTF8.GetString(body);
            throw new InvalidOperationException($"Failed to download key from {url}: {response.StatusCode}{Environment.NewLine}{text}");
        }

        return body;
    }

    private static async Task<byte[]> DearmorAsync(byte[] armoredKey)
    {
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = "gpg",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        process.StartInfo.ArgumentList.Add("--dearmor");

        try
        {
            process.Start();
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 2)
        {
            throw new InvalidOperationException("gpg was not found. Please install GnuPG and try again.", ex);
        }

        await process.StandardInput.BaseStream.WriteAsync(armoredKey);
        await process.StandardInput.BaseStream.FlushAsync();
        process.StandardInput.Close();

        await using var output = new MemoryStream();
        var stdoutTask = process.StandardOutput.BaseStream.CopyToAsync(output);
        var stderrTask = process.StandardError.ReadToEndAsync();
        await Task.WhenAll(stdoutTask, stderrTask, process.WaitForExitAsync());

        if (process.ExitCode != 0)
            throw new InvalidOperationException($"gpg --dearmor failed with exit code {process.ExitCode}: {stderrTask.Result}".Trim());

        return output.ToArray();
    }

    private static async Task RunProcessAsync(string fileName, IReadOnlyList<string> arguments, string errorMessage)
    {
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false
        };
        foreach (var argument in arguments)
            process.StartInfo.ArgumentList.Add(argument);

        try
        {
            process.Start();
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 2)
        {
            throw new InvalidOperationException($"{fileName} was not found.", ex);
        }

        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{errorMessage} Exit code: {process.ExitCode}");
    }
}
