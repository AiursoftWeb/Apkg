using System.Diagnostics;
using System.Text;
using Aiursoft.Apkg.Sdk.Models;
using Aiursoft.Apkg.Sdk.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aiursoft.Apkg.Sdk.Tests;

[TestClass]
public sealed class Dep5CopyrightGeneratorTests
{
    [TestMethod]
    public void Generate_MitDefault_ProducesValidDep5Structure()
    {
        var project = new AosprojProject
        {
            PackageName = "anduinos-demo",
            Maintainer = "Anduin <anduin@aiursoft.com>",
            RepositoryUrl = "https://gitlab.aiursoft.com/aiursoft/anduinos-packages",
            LicenseType = "MIT"
        };

        var result = Dep5CopyrightGenerator.Generate(project, year: 2026);

        Assert.IsFalse(result.Contains('\r', StringComparison.Ordinal), "DEP-5 file must use LF line endings.");
        Assert.IsTrue(result.EndsWith('\n'), "DEP-5 file must end with trailing newline.");
        StringAssert.StartsWith(result, $"Format: {Dep5CopyrightGenerator.FormatUrl}\n");
        StringAssert.Contains(result, "Upstream-Name: anduinos-demo\n");
        StringAssert.Contains(result, "Upstream-Contact: Anduin <anduin@aiursoft.com>\n");
        StringAssert.Contains(result, "Source: https://gitlab.aiursoft.com/aiursoft/anduinos-packages\n");
        StringAssert.Contains(result, "\nFiles: *\n");
        StringAssert.Contains(result, "Copyright: 2026 Anduin <anduin@aiursoft.com>\n");
        StringAssert.Contains(result, "License: MIT\n");
        StringAssert.Contains(result, " Permission is hereby granted, free of charge");
        StringAssert.Contains(result, "\n .\n");
    }

    [TestMethod]
    [DataRow("GPL-3.0-or-later", "/usr/share/common-licenses/GPL-3")]
    [DataRow("GPL-2.0-only", "/usr/share/common-licenses/GPL-2")]
    [DataRow("LGPL-3.0", "/usr/share/common-licenses/LGPL-3")]
    [DataRow("LGPL-2.1-or-later", "/usr/share/common-licenses/LGPL-2.1")]
    [DataRow("Apache-2.0", "/usr/share/common-licenses/Apache-2.0")]
    [DataRow("BSD-2-Clause", "Redistribution and use in source and binary forms")]
    [DataRow("BSD-3-Clause", "Neither the name of the copyright holder")]
    [DataRow("ISC", "Permission to use, copy, modify, and/or distribute")]
    [DataRow("MPL-2.0", "/usr/share/common-licenses/MPL-2.0")]
    [DataRow("CC0-1.0", "/usr/share/common-licenses/CC0-1.0")]
    [DataRow("Proprietary", "All rights reserved.")]
    [DataRow("MIT OR Apache-2.0", "Licensed under MIT OR Apache-2.0.")]
    public void Generate_SupportsMultipleLicenseTemplatesAndCustomSpdx(string licenseType, string expectedFragment)
    {
        var project = new AosprojProject
        {
            PackageName = "sample-pkg",
            Maintainer = "Team <team@example.com>",
            LicenseType = licenseType
        };

        var result = Dep5CopyrightGenerator.Generate(project, year: 2026);

        StringAssert.Contains(result, $"License: {licenseType}\n");
        StringAssert.Contains(result, expectedFragment);
    }

    [TestMethod]
    [DataRow("GPL-2.0-only")]
    [DataRow("GPL-3.0-only")]
    [DataRow("LGPL-2.1-only")]
    [DataRow("LGPL-3.0-only")]
    public void Generate_OnlyLicenses_DoNotGrantAnyLaterVersion(string licenseType)
    {
        var project = new AosprojProject
        {
            PackageName = "only-license-pkg",
            Maintainer = "Team <team@example.com>",
            LicenseType = licenseType
        };

        var result = Dep5CopyrightGenerator.Generate(project, year: 2026);

        StringAssert.Contains(result, $"License: {licenseType}\n");
        Assert.IsFalse(result.Contains("any later version", StringComparison.OrdinalIgnoreCase),
            $"'{licenseType}' must not contain 'any later version' wording.");
    }

    [TestMethod]
    public async Task BuildAsync_PreservesDanglingDocDirectorySymlinkWithoutThrowing()
    {
        var tempDir = Directory.CreateTempSubdirectory("apkg-deb-dangling-doc-").FullName;
        var outputDir = Path.Combine(tempDir, "out");
        var extractDir = Path.Combine(tempDir, "extracted");
        try
        {
            var project = new AosprojProject
            {
                PackageName = "symlink-doc-pkg",
                PackageVersion = "1.0.0",
                PackageDescription = "Dangling doc symlink test",
                Maintainer = "Tester <tester@example.com>",
                LicenseType = "MIT",
                PrebuildCommands =
                [
                    new PrebuildCommandItem
                    {
                        Run = "mkdir -p \"$APKG_STAGE_DIR/usr/share/doc\" && ln -s other-pkg \"$APKG_STAGE_DIR/usr/share/doc/symlink-doc-pkg\""
                    }
                ]
            };

            var builder = new DebBuilder(new ConditionEvaluator(), NullLogger<DebBuilder>.Instance);
            var buildResult = await builder.BuildAsync(tempDir, project, "ubuntu", "noble", "all", outputDir);

            ExtractDeb(buildResult.DebPath, extractDir);

            var docPath = Path.Combine(extractDir, "usr", "share", "doc", "symlink-doc-pkg");
            Assert.AreEqual("other-pkg", new DirectoryInfo(docPath).LinkTarget,
                "Expected dangling /usr/share/doc/<pkg> symlink to be preserved untouched.");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public void Generate_MissingMetadataFields_FallsBackCleanly()
    {
        var project = new AosprojProject
        {
            PackageName = "minimal-pkg",
            Maintainer = "",
            PackageAuthors = "",
            RepositoryUrl = "",
            PackageHomepage = "",
            LicenseType = ""
        };

        var result = Dep5CopyrightGenerator.Generate(project, year: 2026);

        StringAssert.Contains(result, "Upstream-Name: minimal-pkg\n");
        Assert.IsFalse(result.Contains("Upstream-Contact:", StringComparison.Ordinal));
        Assert.IsFalse(result.Contains("Source:", StringComparison.Ordinal));
        StringAssert.Contains(result, "Copyright: 2026 minimal-pkg contributors\n");
        StringAssert.Contains(result, "License: Unspecified\n");
    }

    [TestMethod]
    public void Generate_FallsBackToPackageAuthorsAndHomepage_AndSanitizesNewlines()
    {
        var project = new AosprojProject
        {
            PackageName = "fallback-pkg",
            Maintainer = "",
            PackageAuthors = "Alice\n<alice@example.com>",
            RepositoryUrl = "",
            PackageHomepage = "https://example.com/app\r\n",
            LicenseType = "MIT"
        };

        var result = Dep5CopyrightGenerator.Generate(project, year: 2026);

        StringAssert.Contains(result, "Upstream-Contact: Alice <alice@example.com>\n");
        StringAssert.Contains(result, "Source: https://example.com/app\n");
        StringAssert.Contains(result, "Copyright: 2026 Alice <alice@example.com>\n");
    }

    [TestMethod]
    public void Generate_EmbedsLicenseFileWhenPresent()
    {
        var tempDir = Directory.CreateTempSubdirectory("apkg-lic-file-").FullName;
        try
        {
            File.WriteAllText(
                Path.Combine(tempDir, "LICENSE"),
                "Custom License Line 1\r\n\r\nCustom License Paragraph 2\r\n",
                new UTF8Encoding(false));

            var project = new AosprojProject
            {
                PackageName = "custom-lic-pkg",
                Maintainer = "Author <author@example.com>",
                LicenseType = "Custom-1.0",
                LicenseFile = "LICENSE"
            };

            var result = Dep5CopyrightGenerator.Generate(project, projectDir: tempDir, year: 2026);

            StringAssert.Contains(result, "License: Custom-1.0\n Custom License Line 1\n .\n Custom License Paragraph 2\n");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public async Task BuildAsync_AutoGeneratesDep5CopyrightWhenMissing()
    {
        var tempDir = Directory.CreateTempSubdirectory("apkg-deb-auto-copy-").FullName;
        var outputDir = Path.Combine(tempDir, "out");
        var extractDir = Path.Combine(tempDir, "extracted");
        try
        {
            var payloadFile = Path.Combine(tempDir, "hello.txt");
            await File.WriteAllTextAsync(payloadFile, "hello world\n");

            var project = new AosprojProject
            {
                PackageName = "auto-copyright-pkg",
                PackageVersion = "1.0.0",
                PackageDescription = "Auto copyright test",
                Maintainer = "Tester <tester@example.com>",
                RepositoryUrl = "https://example.com/repo",
                LicenseType = "GPL-3.0-or-later",
                IncludeFiles =
                [
                    new IncludeFileItem { Source = "hello.txt", Target = "/usr/share/auto-copyright-pkg/hello.txt" }
                ]
            };

            var builder = new DebBuilder(new ConditionEvaluator(), NullLogger<DebBuilder>.Instance);
            var buildResult = await builder.BuildAsync(tempDir, project, "ubuntu", "noble", "all", outputDir);

            ExtractDeb(buildResult.DebPath, extractDir);

            var copyrightPath = Path.Combine(extractDir, "usr", "share", "doc", "auto-copyright-pkg", "copyright");
            Assert.IsTrue(File.Exists(copyrightPath), "Expected auto-generated /usr/share/doc/<pkg>/copyright in .deb.");

            var content = await File.ReadAllTextAsync(copyrightPath);
            StringAssert.StartsWith(content, $"Format: {Dep5CopyrightGenerator.FormatUrl}\n");
            StringAssert.Contains(content, "Upstream-Name: auto-copyright-pkg\n");
            StringAssert.Contains(content, "Upstream-Contact: Tester <tester@example.com>\n");
            StringAssert.Contains(content, "Source: https://example.com/repo\n");
            StringAssert.Contains(content, "License: GPL-3.0-or-later\n");
            StringAssert.Contains(content, "/usr/share/common-licenses/GPL-3");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public async Task BuildAsync_PreservesManualCopyrightWithoutOverwriting()
    {
        var tempDir = Directory.CreateTempSubdirectory("apkg-deb-manual-copy-").FullName;
        var outputDir = Path.Combine(tempDir, "out");
        var extractDir = Path.Combine(tempDir, "extracted");
        try
        {
            const string manualText = "CUSTOM MANUAL COPYRIGHT NOTICE - DO NOT OVERWRITE\n";
            var manualFile = Path.Combine(tempDir, "copyright.manual");
            await File.WriteAllTextAsync(manualFile, manualText, new UTF8Encoding(false));

            var project = new AosprojProject
            {
                PackageName = "manual-copyright-pkg",
                PackageVersion = "1.0.0",
                PackageDescription = "Manual copyright test",
                Maintainer = "Tester <tester@example.com>",
                LicenseType = "MIT",
                IncludeFiles =
                [
                    new IncludeFileItem
                    {
                        Source = "copyright.manual",
                        Target = "/usr/share/doc/manual-copyright-pkg/copyright"
                    }
                ]
            };

            var builder = new DebBuilder(new ConditionEvaluator(), NullLogger<DebBuilder>.Instance);
            var buildResult = await builder.BuildAsync(tempDir, project, "ubuntu", "noble", "all", outputDir);

            ExtractDeb(buildResult.DebPath, extractDir);

            var copyrightPath = Path.Combine(extractDir, "usr", "share", "doc", "manual-copyright-pkg", "copyright");
            Assert.IsTrue(File.Exists(copyrightPath));
            Assert.AreEqual(manualText, await File.ReadAllTextAsync(copyrightPath));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void ExtractDeb(string debPath, string destination)
    {
        Directory.CreateDirectory(destination);
        var psi = new ProcessStartInfo("dpkg-deb", ["-x", debPath, destination])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using var process = Process.Start(psi)!;
        process.WaitForExit();
        Assert.AreEqual(0, process.ExitCode, $"dpkg-deb -x failed: {process.StandardError.ReadToEnd()}");
    }
}
