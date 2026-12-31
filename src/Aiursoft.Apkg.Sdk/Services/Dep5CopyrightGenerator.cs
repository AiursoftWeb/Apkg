using System.Globalization;
using System.Text;
using Aiursoft.Apkg.Sdk.Models;

namespace Aiursoft.Apkg.Sdk.Services;

/// <summary>
/// Generates Debian DEP-5 (copyright-format/1.0) machine-readable copyright files
/// in compliance with Debian Policy §12.5 when a package does not supply its own
/// <c>/usr/share/doc/&lt;PackageName&gt;/copyright</c>.
/// </summary>
public static class Dep5CopyrightGenerator
{
    public const string FormatUrl = "https://www.debian.org/doc/packaging-manuals/copyright-format/1.0/";

    /// <summary>
    /// Generates a DEP-5 formatted copyright document from <paramref name="project"/> metadata.
    /// If <paramref name="projectDir"/> is provided and <see cref="AosprojProject.LicenseFile"/>
    /// points to an existing file, that file's text is embedded as the license body.
    /// </summary>
    public static string Generate(
        AosprojProject project,
        string? projectDir = null,
        int? year = null)
    {
        ArgumentNullException.ThrowIfNull(project);

        var packageName = SanitizeSingleLine(project.PackageName);
        if (string.IsNullOrEmpty(packageName))
            packageName = "unknown";

        var contact = FirstNonEmptySingleLine(project.Maintainer, project.PackageAuthors);
        var source = FirstNonEmptySingleLine(project.RepositoryUrl, project.PackageHomepage);
        var holder = !string.IsNullOrEmpty(contact)
            ? contact
            : $"{packageName} contributors";
        var effectiveYear = (year ?? DateTimeOffset.UtcNow.Year).ToString(CultureInfo.InvariantCulture);

        var rawLicense = SanitizeSingleLine(project.LicenseType);
        var licenseId = string.IsNullOrEmpty(rawLicense) ? "Unspecified" : rawLicense;

        var licenseBody = TryReadLicenseFile(project, projectDir)
            ?? ResolveLicenseBody(licenseId, holder, effectiveYear);

        var sb = new StringBuilder();
        sb.Append("Format: ").Append(FormatUrl).Append('\n');
        sb.Append("Upstream-Name: ").Append(packageName).Append('\n');
        if (!string.IsNullOrEmpty(contact))
            sb.Append("Upstream-Contact: ").Append(contact).Append('\n');
        if (!string.IsNullOrEmpty(source))
            sb.Append("Source: ").Append(source).Append('\n');

        sb.Append('\n');
        sb.Append("Files: *\n");
        sb.Append("Copyright: ").Append(effectiveYear).Append(' ').Append(holder).Append('\n');
        sb.Append("License: ").Append(licenseId).Append('\n');
        AppendMultilineFieldBody(sb, licenseBody);

        return sb.ToString();
    }

    private static string? TryReadLicenseFile(AosprojProject project, string? projectDir)
    {
        if (string.IsNullOrWhiteSpace(project.LicenseFile) || string.IsNullOrWhiteSpace(projectDir))
            return null;

        var fullPath = Path.GetFullPath(Path.Combine(projectDir, project.LicenseFile));
        if (!File.Exists(fullPath))
            return null;

        var text = File.ReadAllText(fullPath, Encoding.UTF8);
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static string ResolveLicenseBody(string licenseId, string holder, string year)
    {
        var normalized = licenseId.Trim().ToUpperInvariant();
        return normalized switch
        {
            "MIT" or "EXPAT" =>
                $"Permission is hereby granted, free of charge, to any person obtaining a copy\n" +
                $"of this software and associated documentation files (the \"Software\"), to deal\n" +
                $"in the Software without restriction, including without limitation the rights\n" +
                $"to use, copy, modify, merge, publish, distribute, sublicense, and/or sell\n" +
                $"copies of the Software, and to permit persons to whom the Software is\n" +
                $"furnished to do so, subject to the following conditions:\n" +
                $"\n" +
                $"The above copyright notice and this permission notice shall be included in all\n" +
                $"copies or substantial portions of the Software.\n" +
                $"\n" +
                $"THE SOFTWARE IS PROVIDED \"AS IS\", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR\n" +
                $"IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,\n" +
                $"FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE\n" +
                $"AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER\n" +
                $"LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,\n" +
                $"OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE\n" +
                $"SOFTWARE.",

            "GPL-3.0-ONLY" or "GPL-3.0" or "GPL-3" =>
                "This program is free software: you can redistribute it and/or modify\n" +
                "it under the terms of the GNU General Public License, version 3,\n" +
                "as published by the Free Software Foundation.\n" +
                "\n" +
                "This program is distributed in the hope that it will be useful,\n" +
                "but WITHOUT ANY WARRANTY; without even the implied warranty of\n" +
                "MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the\n" +
                "GNU General Public License for more details.\n" +
                "\n" +
                "On Debian systems, the complete text of the GNU General Public\n" +
                "License version 3 can be found in \"/usr/share/common-licenses/GPL-3\".",

            "GPL-3.0-OR-LATER" or "GPL-3+" =>
                "This program is free software: you can redistribute it and/or modify\n" +
                "it under the terms of the GNU General Public License as published by\n" +
                "the Free Software Foundation, either version 3 of the License, or\n" +
                "(at your option) any later version.\n" +
                "\n" +
                "This program is distributed in the hope that it will be useful,\n" +
                "but WITHOUT ANY WARRANTY; without even the implied warranty of\n" +
                "MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the\n" +
                "GNU General Public License for more details.\n" +
                "\n" +
                "On Debian systems, the complete text of the GNU General Public\n" +
                "License version 3 can be found in \"/usr/share/common-licenses/GPL-3\".",

            "GPL-2.0-ONLY" or "GPL-2.0" or "GPL-2" =>
                "This program is free software; you can redistribute it and/or modify\n" +
                "it under the terms of the GNU General Public License, version 2,\n" +
                "as published by the Free Software Foundation.\n" +
                "\n" +
                "On Debian systems, the complete text of the GNU General Public\n" +
                "License version 2 can be found in \"/usr/share/common-licenses/GPL-2\".",

            "GPL-2.0-OR-LATER" or "GPL-2+" =>
                "This program is free software; you can redistribute it and/or modify\n" +
                "it under the terms of the GNU General Public License as published by\n" +
                "the Free Software Foundation; either version 2 of the License, or\n" +
                "(at your option) any later version.\n" +
                "\n" +
                "On Debian systems, the complete text of the GNU General Public\n" +
                "License version 2 can be found in \"/usr/share/common-licenses/GPL-2\".",

            "LGPL-3.0-ONLY" or "LGPL-3.0" or "LGPL-3" =>
                "This library is free software; you can redistribute it and/or modify\n" +
                "it under the terms of the GNU Lesser General Public License, version 3,\n" +
                "as published by the Free Software Foundation.\n" +
                "\n" +
                "On Debian systems, the complete text of the GNU Lesser General Public\n" +
                "License version 3 can be found in \"/usr/share/common-licenses/LGPL-3\".",

            "LGPL-3.0-OR-LATER" or "LGPL-3+" =>
                "This library is free software; you can redistribute it and/or modify\n" +
                "it under the terms of the GNU Lesser General Public License as published\n" +
                "by the Free Software Foundation; either version 3 of the License, or\n" +
                "(at your option) any later version.\n" +
                "\n" +
                "On Debian systems, the complete text of the GNU Lesser General Public\n" +
                "License version 3 can be found in \"/usr/share/common-licenses/LGPL-3\".",

            "LGPL-2.1-ONLY" or "LGPL-2.1" =>
                "This library is free software; you can redistribute it and/or modify\n" +
                "it under the terms of the GNU Lesser General Public License, version 2.1,\n" +
                "as published by the Free Software Foundation.\n" +
                "\n" +
                "On Debian systems, the complete text of the GNU Lesser General Public\n" +
                "License version 2.1 can be found in \"/usr/share/common-licenses/LGPL-2.1\".",

            "LGPL-2.1-OR-LATER" or "LGPL-2.1+" =>
                "This library is free software; you can redistribute it and/or modify\n" +
                "it under the terms of the GNU Lesser General Public License as published\n" +
                "by the Free Software Foundation; either version 2.1 of the License, or\n" +
                "(at your option) any later version.\n" +
                "\n" +
                "On Debian systems, the complete text of the GNU Lesser General Public\n" +
                "License version 2.1 can be found in \"/usr/share/common-licenses/LGPL-2.1\".",

            "APACHE-2.0" or "APACHE2" or "APACHE" =>
                "Licensed under the Apache License, Version 2.0 (the \"License\");\n" +
                "you may not use this file except in compliance with the License.\n" +
                "You may obtain a copy of the License at\n" +
                "\n" +
                "    https://www.apache.org/licenses/LICENSE-2.0\n" +
                "\n" +
                "Unless required by applicable law or agreed to in writing, software\n" +
                "distributed under the License is distributed on an \"AS IS\" BASIS,\n" +
                "WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.\n" +
                "\n" +
                "On Debian systems, the complete text of the Apache License version 2.0\n" +
                "can be found in \"/usr/share/common-licenses/Apache-2.0\".",

            "BSD-2-CLAUSE" =>
                $"Copyright (c) {year}, {holder}\n" +
                "Redistribution and use in source and binary forms, with or without\n" +
                "modification, are permitted provided that the following conditions are met:\n" +
                "\n" +
                "1. Redistributions of source code must retain the above copyright notice,\n" +
                "   this list of conditions and the following disclaimer.\n" +
                "2. Redistributions in binary form must reproduce the above copyright notice,\n" +
                "   this list of conditions and the following disclaimer in the documentation\n" +
                "   and/or other materials provided with the distribution.\n" +
                "\n" +
                "THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS \"AS IS\"\n" +
                "AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE\n" +
                "IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE\n" +
                "ARE DISCLAIMED.",

            "BSD-3-CLAUSE" =>
                $"Copyright (c) {year}, {holder}\n" +
                "Redistribution and use in source and binary forms, with or without\n" +
                "modification, are permitted provided that the following conditions are met:\n" +
                "\n" +
                "1. Redistributions of source code must retain the above copyright notice,\n" +
                "   this list of conditions and the following disclaimer.\n" +
                "2. Redistributions in binary form must reproduce the above copyright notice,\n" +
                "   this list of conditions and the following disclaimer in the documentation\n" +
                "   and/or other materials provided with the distribution.\n" +
                "3. Neither the name of the copyright holder nor the names of its contributors\n" +
                "   may be used to endorse or promote products derived from this software\n" +
                "   without specific prior written permission.\n" +
                "\n" +
                "THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS \"AS IS\"\n" +
                "AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE\n" +
                "IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE\n" +
                "ARE DISCLAIMED.",

            "ISC" =>
                "Permission to use, copy, modify, and/or distribute this software for any\n" +
                "purpose with or without fee is hereby granted, provided that the above\n" +
                "copyright notice and this permission notice appear in all copies.\n" +
                "\n" +
                "THE SOFTWARE IS PROVIDED \"AS IS\" AND THE AUTHOR DISCLAIMS ALL WARRANTIES\n" +
                "WITH REGARD TO THIS SOFTWARE INCLUDING ALL IMPLIED WARRANTIES OF\n" +
                "MERCHANTABILITY AND FITNESS.",

            "MPL-2.0" =>
                "This Source Code Form is subject to the terms of the Mozilla Public\n" +
                "License, v. 2.0. If a copy of the MPL was not distributed with this\n" +
                "file, You can obtain one at https://mozilla.org/MPL/2.0/.\n" +
                "\n" +
                "On Debian systems, the complete text of the Mozilla Public License\n" +
                "version 2.0 can be found in \"/usr/share/common-licenses/MPL-2.0\".",

            "CC0-1.0" =>
                "To the extent possible under law, the author(s) have dedicated all\n" +
                "copyright and related and neighboring rights to this software to the\n" +
                "public domain worldwide.\n" +
                "\n" +
                "On Debian systems, the complete text of the CC0 1.0 Universal license\n" +
                "can be found in \"/usr/share/common-licenses/CC0-1.0\".",

            "PROPRIETARY" or "ALL-RIGHTS-RESERVED" or "COMMERCIAL" =>
                "All rights reserved. Redistribution and use are governed by the\n" +
                "applicable license agreement.",

            "UNSPECIFIED" =>
                "See the upstream source repository or package documentation for full\n" +
                "license terms.",

            _ =>
                $"Licensed under {licenseId}. See the upstream source repository or\n" +
                "package documentation for the complete license text."
        };
    }

    private static void AppendMultilineFieldBody(StringBuilder sb, string body)
    {
        var normalized = body.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Trim('\n');
        var lines = normalized.Split('\n');
        foreach (var line in lines)
        {
            var trimmedEnd = line.TrimEnd();
            if (string.IsNullOrEmpty(trimmedEnd))
                sb.Append(" .\n");
            else
                sb.Append(' ').Append(trimmedEnd).Append('\n');
        }
    }

    private static string FirstNonEmptySingleLine(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            var sanitized = SanitizeSingleLine(candidate);
            if (!string.IsNullOrEmpty(sanitized))
                return sanitized;
        }
        return string.Empty;
    }

    private static string SanitizeSingleLine(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var flattened = value
            .Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\r', ' ')
            .Replace('\n', ' ');
        return flattened.Trim();
    }
}
