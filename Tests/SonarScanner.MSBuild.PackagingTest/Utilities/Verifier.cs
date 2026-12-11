/*
 * SonarScanner for .NET
 * Copyright (C) SonarSource Sàrl
 * mailto: info AT sonarsource DOT com
 *
 * This program is free software; you can redistribute it and/or
 * modify it under the terms of the GNU Lesser General Public
 * License as published by the Free Software Foundation; either
 * version 3 of the License, or (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the GNU
 * Lesser General Public License for more details.
 *
 * You should have received a copy of the GNU Lesser General Public License
 * along with this program; if not, write to the Free Software Foundation,
 * Inc., 51 Franklin Street, Fifth Floor, Boston, MA  02110-1301, USA.
 */

using System.IO.Compression;

namespace SonarScanner.MSBuild.PackagingTest.Utilities;

// Signatures are verified by scripts/verify-signatures.ps1. This class validates the content of the packages.
public static class Verifier
{
    public const string PackageSignatureEntryName = ".signature.p7s";

    public static ZipArchive UnzipFile(string directoryName, string pattern)
    {
        var path = directoryName is null ? Paths.BinariesRoot : Path.Combine(Paths.BinariesRoot, directoryName);
        var file = Directory.GetFiles(path, pattern).Should().ContainSingle().Subject;
        return new(File.OpenRead(file), ZipArchiveMode.Read);
    }

    public static string[] UnzippedFileList(string directoryName, string pattern)
    {
        using var archive = UnzipFile(directoryName, pattern);
        return archive.Entries.Select(x => x.FullName).ToArray();
    }

    // Protects against corrupted archives: https://github.com/SonarSource/sonar-scanner-msbuild/issues/2086 and ZipSlip
    public static void ValidateEntries(ZipArchive archive)
    {
        var names = archive.Entries.Select(x => x.FullName).ToArray();
        // Case-insensitive: such names would collide when extracted on Windows and macOS
        names.Should().OnlyHaveUniqueItems(x => x.ToUpperInvariant()).And.Contain(x => x.Contains('/'), "the archive should contain nested entries");
        foreach (var entry in archive.Entries)
        {
            ValidateEntryName(entry.FullName);
            ValidateEntryContent(entry);
        }
    }

    private static void ValidateEntryName(string name)
    {
        name.Should().NotContain("\\", $"'{name}' should use '/' as path separator");
        name.Should().NotStartWith("/", $"'{name}' should be a relative path");
        name.Should().NotContain(":", $"'{name}' should not contain a drive or a stream name");
        name.Split('/').Should().NotContain("..", $"'{name}' should not point outside of the extraction directory");
    }

    // .NET 10 doesn't validate the CRC, but a corrupted deflate stream throws and a truncated one has the wrong length
    private static void ValidateEntryContent(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        var buffer = new byte[81920];
        var length = 0L;
        int read;
        while ((read = stream.Read(buffer)) > 0)
        {
            length += read;
        }
        length.Should().Be(entry.Length, $"'{entry.FullName}' should decompress to its declared size");
    }
}
