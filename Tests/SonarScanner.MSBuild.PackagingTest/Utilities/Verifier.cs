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

using System.Diagnostics;
using System.Formats.Asn1;
using System.IO.Compression;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;

namespace SonarScanner.MSBuild.PackagingTest.Utilities;

public static class Verifier
{
    public const string PackageSignatureEntryName = ".signature.p7s";

    private const int HeaderSize = 8; // WIN_CERTIFICATE header: dwLength(4) + wRevision(2) + wCertificateType(2) = 8 bytes, followed by the PKCS#7 blob
    private const int ChecksumOffset = 64; // Offset of the CheckSum field in the PE optional header, same for PE32 and PE32+
    private const int CertificateEntryOffsetPE32 = 128;      // Offset of the certificate table data directory entry in the PE optional header
    private const int CertificateEntryOffsetPE32Plus = 144;
    private const int DataDirectoryEntrySize = 8;
    private const string ReleaseSubject = """CN="SonarSource US, Inc.", O="SonarSource US, Inc.", L=Austin, S=Texas, C=US""";           // Azure Trusted Signing, release profile
    private const string TestSubject = """CN="SonarSource US, Inc.(TEST ONLY)", O="SonarSource US, Inc.", L=Austin, S=Texas, C=US""";   // Azure Trusted Signing, test profile
    private const string NuGetSubject = "CN=SonarSource SA, O=SonarSource SA, L=Vernier, S=Genève, C=CH";                              // DigiCert, NuGet package signature

    private static readonly Dictionary<string, HashAlgorithmName> DigestAlgorithms = new()
    {
        ["2.16.840.1.101.3.4.2.1"] = HashAlgorithmName.SHA256,
        ["2.16.840.1.101.3.4.2.2"] = HashAlgorithmName.SHA384,
        ["2.16.840.1.101.3.4.2.3"] = HashAlgorithmName.SHA512,
    };

    // The Azure signing action uses the release profile exactly when IS_RELEASE_BRANCH is true: non-PR builds of master and branch-*
    private static string ExpectedBinarySubject => TestOrchestration.IsReleaseBranch ? ReleaseSubject : TestSubject;

    public static string FindFile(string directoryName, string pattern)
    {
        var path = directoryName is null ? Paths.BinariesRoot : Path.Combine(Paths.BinariesRoot, directoryName);
        return Directory.GetFiles(path, pattern).Should().ContainSingle().Subject;
    }

    public static ZipArchive UnzipFile(string directoryName, string pattern) =>
        new(File.OpenRead(FindFile(directoryName, pattern)), ZipArchiveMode.Read);

    public static string[] UnzippedFileList(string directoryName, string pattern)
    {
        using var archive = UnzipFile(directoryName, pattern);
        return archive.Entries.Select(x => x.FullName).ToArray();
    }

    public static bool IsSonarBinary(ZipArchiveEntry entry) =>
        entry.Name.StartsWith("Sonar", StringComparison.OrdinalIgnoreCase)
        && (entry.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || entry.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));

    public static void ValidateDllSignature(ZipArchiveEntry entry)
    {
        var image = ReadBytes(entry);
        using var peReader = new PEReader(ImmutableCollectionsMarshal.AsImmutableArray(image));
        var certificates = peReader.PEHeaders.PEHeader.CertificateTableDirectory;
        certificates.Size.Should().NotBe(0, $"file {entry.FullName} should contain signature");
        var cms = new SignedCms();
        cms.Decode(image.AsSpan(certificates.RelativeVirtualAddress + HeaderSize, certificates.Size - HeaderSize));
        ValidateSignature(cms, entry.FullName, ExpectedBinarySubject);
        var (algorithm, signedDigest) = AuthenticodeDigest(cms);
        Convert.ToHexString(ImageDigest(image, peReader.PEHeaders, algorithm)).Should().Be(Convert.ToHexString(signedDigest), $"file {entry.FullName} should not be modified after signing");
    }

    public static void ValidatePackageSignature(ZipArchive archive)
    {
        var entry = archive.GetEntry(PackageSignatureEntryName);
        entry.Should().NotBeNull($"the package should contain the '{PackageSignatureEntryName}' entry");
        var cms = new SignedCms();
        cms.Decode(ReadBytes(entry));
        ValidateSignature(cms, entry.FullName, NuGetSubject);
    }

    // Checks the content hash of the package against its signature, and the certificate chain.
    public static void ValidatePackageIntegrity(string path)
    {
        using var process = Process.Start(new ProcessStartInfo("dotnet", ["nuget", "verify", "--all", path]) { RedirectStandardOutput = true, RedirectStandardError = true });
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        process.ExitCode.Should().Be(0, $"'dotnet nuget verify' should succeed for {path}:{Environment.NewLine}{output.Result}{error.Result}");
    }

    // Protects against corrupted archives: https://github.com/SonarSource/sonar-scanner-msbuild/issues/2086 and ZipSlip
    public static void ValidateEntries(ZipArchive archive)
    {
        var names = archive.Entries.Select(x => x.FullName).ToArray();
        names.Should().OnlyHaveUniqueItems().And.Contain(x => x.Contains('/'), "the archive should contain nested entries");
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

    private static void ValidateSignature(SignedCms cms, string entryName, string expectedSubject)
    {
        cms.SignerInfos.Cast<SignerInfo>().Select(x => x.Certificate?.Subject).Should().ContainSingle($"'{entryName}' should have a single signer")
            .Which.Should().Be(expectedSubject, $"'{entryName}' should be signed with the expected SonarSource certificate");
        cms.Invoking(x => x.CheckSignature(verifySignatureOnly: true)).Should().NotThrow($"the signature of '{entryName}' should be valid");
    }

    // SpcIndirectDataContent ::= SEQUENCE { data SpcAttributeTypeAndOptionalValue, messageDigest DigestInfo }
    // DigestInfo ::= SEQUENCE { digestAlgorithm AlgorithmIdentifier, digest OCTET STRING }
    private static (HashAlgorithmName Algorithm, byte[] Digest) AuthenticodeDigest(SignedCms cms)
    {
        var content = new AsnReader(cms.ContentInfo.Content, AsnEncodingRules.BER).ReadSequence();
        content.ReadSequence();
        var digestInfo = content.ReadSequence();
        var oid = digestInfo.ReadSequence().ReadObjectIdentifier();
        var algorithm = DigestAlgorithms.Should().ContainKey(oid, "the Authenticode digest algorithm should be SHA-2").WhoseValue;
        return (algorithm, digestInfo.ReadOctetString());
    }

    // Authenticode PE image hash: the whole file except the CheckSum field, the certificate table data directory entry and the certificate table itself.
    private static byte[] ImageDigest(byte[] image, PEHeaders headers, HashAlgorithmName algorithm)
    {
        var checksum = headers.PEHeaderStartOffset + ChecksumOffset;
        var certificateEntry = headers.PEHeaderStartOffset + (headers.PEHeader.Magic == PEMagic.PE32Plus ? CertificateEntryOffsetPE32Plus : CertificateEntryOffsetPE32);
        var certificates = headers.PEHeader.CertificateTableDirectory;
        using var hash = IncrementalHash.CreateHash(algorithm);
        hash.AppendData(image.AsSpan(0, checksum));
        hash.AppendData(image.AsSpan(checksum + sizeof(uint), certificateEntry - checksum - sizeof(uint)));
        hash.AppendData(image.AsSpan(certificateEntry + DataDirectoryEntrySize, certificates.RelativeVirtualAddress - certificateEntry - DataDirectoryEntrySize));
        hash.AppendData(image.AsSpan(certificates.RelativeVirtualAddress + certificates.Size));
        return hash.GetHashAndReset();
    }

    private static byte[] ReadBytes(ZipArchiveEntry entry)
    {
        var buffer = new byte[entry.Length];
        using var entryStream = entry.Open();
        entryStream.ReadExactly(buffer);
        return buffer;
    }
}
