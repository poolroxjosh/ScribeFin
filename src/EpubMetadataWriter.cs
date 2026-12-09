using System.Globalization;
using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ScribeFin;

internal sealed record BookMetadata(
    string Title, string? SortTitle, string[] Authors, string? Description, string? PublicationDate,
    string[] Publishers, string[] Genres, string[] Tags, string? Series, string? SeriesIndex,
    string? Language, IReadOnlyDictionary<string, string> Identifiers, string? CoverPath);

internal sealed class EpubPathUnavailableException(Exception cause)
    : IOException("The EPUB or its containing directory could not be found.", cause);

internal static class EpubMetadataWriter
{
    internal static readonly XNamespace Opf = "http://www.idpf.org/2007/opf";
    internal static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";
    private static ReadOnlySpan<byte> Mimetype => "application/epub+zip"u8;

    public static async Task<bool> SyncAsync(string path, BookMetadata metadata, ILogger logger, CancellationToken cancellationToken)
    {
        var file = new FileInfo(path);
        CheckLibraryPath(file);

        var originalLength = file.Length;
        var originalWriteTime = file.LastWriteTimeUtc;
        UnixFileMode? mode = OperatingSystem.IsWindows() ? null : File.GetUnixFileMode(path);
        var temporary = Path.Combine(file.DirectoryName!, $".scribefin-{Guid.NewGuid():N}.tmp");

        var temporaryExists = false;
        try
        {
            // Close the original and temporary file handles before replacing the EPUB.
            await using (var input = OpenLibraryFile(path))
            using (var source = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true))
            {
                var sourceMimetype = source.Entries.FirstOrDefault();
                var repairMimetype = MimetypeNeedsRepair(sourceMimetype);
                var package = ReadPackage(source, out var packagePath);
                var original = new XDocument(package);
                var fields = new PackageMetadata(package);
                fields.Apply(metadata);
                var cover = metadata.CoverPath is null
                    ? null
                    : EpubCover.Apply(source, packagePath, fields, metadata.CoverPath);

                var packageChanged = !XNode.DeepEquals(original, package);
                if (!repairMimetype && !packageChanged && (cover is null || !cover.Changed))
                {
                    return false;
                }

                if (fields.IsEpub3 && (packageChanged || cover is { Changed: true }))
                {
                    fields.UpsertMeta("dcterms:modified", DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
                    packageChanged = true;
                }

                var options = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.ReadWrite,
                    Options = FileOptions.Asynchronous
                };
                if (!OperatingSystem.IsWindows())
                {
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                }

                await using (var output = new FileStream(temporary, options))
                {
                    temporaryExists = true;
                    using (var target = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
                    {
                        using (var mime = CreateEntry(target, "mimetype", sourceMimetype, CompressionLevel.NoCompression).Open())
                        {
                            mime.Write(Mimetype);
                        }
                        foreach (var entry in source.Entries)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (entry.FullName == "mimetype")
                            {
                                continue;
                            }

                            if (entry.FullName == packagePath && packageChanged)
                            {
                                await using var xml = CreateEntry(target, packagePath, entry).Open();
                                await using var writer = XmlWriter.Create(xml, new XmlWriterSettings
                                {
                                    Async = true,
                                    NewLineHandling = NewLineHandling.Entitize
                                });
                                await package.SaveAsync(writer, cancellationToken);
                            }
                            else if (cover is { Changed: true } && entry.FullName == cover.EntryPath)
                            {
                                await WriteCoverAsync(target, cover, entry, cancellationToken);
                            }
                            else
                            {
                                await CopyAsync(entry, target, CompressionLevel.Optimal, cancellationToken);
                            }
                        }

                        if (cover is { Changed: true, IsNew: true })
                        {
                            await WriteCoverAsync(target, cover, null, cancellationToken);
                        }
                    }

                    output.Flush(flushToDisk: true);
                    output.Position = 0;
                    if (!IsStoredMimetype(output))
                    {
                        throw new InvalidDataException("The rewritten archive has an invalid EPUB mimetype entry.");
                    }
                    output.Position = 0;
                    using var verification = new ZipArchive(output, ZipArchiveMode.Read, leaveOpen: true);
                    if (MimetypeNeedsRepair(verification.Entries.FirstOrDefault()))
                    {
                        throw new InvalidDataException("The rewritten archive has an invalid EPUB mimetype entry.");
                    }
                    var verified = ReadPackage(verification, out var verifiedPath);
                    if (verifiedPath != packagePath || !SameXml(package.Root!, verified.Root!))
                    {
                        throw new InvalidDataException("The rewritten package metadata failed validation.");
                    }
                    if (verification.Entries.Count != source.Entries.Count + (cover is { IsNew: true } ? 1 : 0))
                    {
                        throw new InvalidDataException("The rewritten archive has the wrong number of resources.");
                    }
                    if (cover is not null && !EpubCover.Matches(verification.GetEntry(cover.EntryPath), cover.Bytes))
                    {
                        throw new InvalidDataException("The rewritten cover failed validation.");
                    }

                    foreach (var entry in source.Entries)
                    {
                        var copy = verification.GetEntry(entry.FullName);
                        if (copy is null || (entry.FullName != "mimetype" && entry.FullName != packagePath
                            && entry.FullName != cover?.EntryPath
                            && (copy.Length != entry.Length || copy.Crc32 != entry.Crc32)))
                        {
                            throw new InvalidDataException("An existing EPUB resource changed during the rewrite.");
                        }
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            file.Refresh();
            CheckLibraryPath(file);
            if (file.Length != originalLength || file.LastWriteTimeUtc != originalWriteTime)
            {
                throw new InvalidDataException("The EPUB changed during synchronization. Try again.");
            }

            if (!OperatingSystem.IsWindows() && mode is { } unixMode)
            {
                File.SetUnixFileMode(temporary, unixMode);
            }

            File.Replace(temporary, path, destinationBackupFileName: null);
            temporaryExists = false;
            return true;
        }
        finally
        {
            if (temporaryExists)
            {
                try
                {
                    File.Delete(temporary);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(exception, "ScribeFin could not remove temporary EPUB {TemporaryPath}", temporary);
                }
            }
        }
    }

    private static void CheckLibraryPath(FileInfo file)
    {
        FileAttributes attributes;
        try
        {
            // FileInfo.Exists can return false on a permission or mount error.
            attributes = File.GetAttributes(file.FullName);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new EpubPathUnavailableException(exception);
        }

        if (file.LinkTarget is not null || attributes.HasFlag(FileAttributes.ReadOnly))
        {
            throw new InvalidDataException("The library file is a symbolic link or is marked read-only.");
        }
    }

    private static FileStream OpenLibraryFile(string path)
    {
        try
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new EpubPathUnavailableException(exception);
        }
    }

    private static bool MimetypeNeedsRepair(ZipArchiveEntry? entry)
    {
        if (entry is null || entry.FullName != "mimetype")
        {
            throw new InvalidDataException("The first archive entry must be the EPUB mimetype file.");
        }

        var suffixLength = entry.Length - Mimetype.Length;
        if (suffixLength is < 0 or > 2)
        {
            throw new InvalidDataException("The mimetype entry does not identify an EPUB.");
        }

        Span<byte> data = stackalloc byte[Mimetype.Length + (int)suffixLength];
        using var content = entry.Open();
        content.ReadExactly(data);
        var suffix = data[Mimetype.Length..];
        if (!data[..Mimetype.Length].SequenceEqual(Mimetype) || content.ReadByte() != -1
            || !(suffix.IsEmpty || suffix.SequenceEqual("\n"u8) || suffix.SequenceEqual("\r\n"u8)))
        {
            throw new InvalidDataException("The mimetype entry does not identify an EPUB.");
        }
        return !suffix.IsEmpty;
    }

    private static XDocument ReadPackage(ZipArchive archive, out string packagePath)
    {
        if (archive.Entries.Select(entry => entry.FullName).Distinct(StringComparer.Ordinal).Count() != archive.Entries.Count
            || archive.GetEntry("META-INF/signatures.xml") is not null
            || archive.GetEntry("META-INF/rights.xml") is not null)
        {
            throw new InvalidDataException("Signed, DRM-protected, or ambiguous EPUB archives are unsupported.");
        }

        if (archive.GetEntry("META-INF/encryption.xml") is { } encryption)
        {
            XNamespace enc = "http://www.w3.org/2001/04/xmlenc#";
            var methods = ReadXml(encryption).Descendants(enc + "EncryptionMethod").ToArray();
            if (methods.Length == 0 || methods.Any(method => (string?)method.Attribute("Algorithm") is not
                ("http://www.idpf.org/2008/embedding" or "http://ns.adobe.com/pdf/enc#RC")))
            {
                throw new InvalidDataException("The EPUB uses unsupported encryption.");
            }
        }

        XNamespace ocf = "urn:oasis:names:tc:opendocument:xmlns:container";
        var rootfiles = ReadXml(archive.GetEntry("META-INF/container.xml"))
            .Root?.Element(ocf + "rootfiles")?.Elements(ocf + "rootfile").ToArray() ?? [];
        if (rootfiles.Length != 1 || (string?)rootfiles[0].Attribute("media-type") != "application/oebps-package+xml"
            || (string?)rootfiles[0].Attribute("full-path") is not { Length: > 0 } path)
        {
            throw new InvalidDataException("The EPUB must have one supported package document.");
        }

        packagePath = path;
        return ReadXml(archive.GetEntry(packagePath));
    }

    private static XDocument ReadXml(ZipArchiveEntry? entry)
    {
        if (entry is null || entry.Length > 16 * 1024 * 1024)
        {
            throw new InvalidDataException("A required EPUB document is missing or too large.");
        }

        using var content = entry.Open();
        using var reader = XmlReader.Create(content, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null,
            MaxCharactersInDocument = 16 * 1024 * 1024
        });
        try
        {
            return XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        }
        catch (XmlException exception)
        {
            throw new InvalidDataException("An EPUB document contains invalid XML.", exception);
        }
    }

    private static bool IsStoredMimetype(Stream stream)
    {
        using var reader = new BinaryReader(stream, System.Text.Encoding.ASCII, leaveOpen: true);
        if (reader.ReadUInt32() != 0x04034b50)
        {
            return false;
        }
        stream.Position = 8;
        var method = reader.ReadUInt16();
        stream.Position = 26;
        return method == 0 && reader.ReadUInt16() == 8 && reader.ReadUInt16() == 0
            && new string(reader.ReadChars(8)) == "mimetype";
    }

    private static bool SameXml(XElement expected, XElement actual)
    {
        var left = new XElement(expected);
        var right = new XElement(actual);
        // Serialization can introduce prefixes for namespaced attributes. Compare expanded names.
        left.DescendantsAndSelf().Attributes().Where(attribute => attribute.IsNamespaceDeclaration).Remove();
        right.DescendantsAndSelf().Attributes().Where(attribute => attribute.IsNamespaceDeclaration).Remove();
        return XNode.DeepEquals(left, right);
    }

    private static ZipArchiveEntry CreateEntry(ZipArchive archive, string name, ZipArchiveEntry? original,
        CompressionLevel compression = CompressionLevel.Optimal)
    {
        var entry = archive.CreateEntry(name, compression);
        if (original is not null)
        {
            entry.ExternalAttributes = original.ExternalAttributes;
            entry.LastWriteTime = original.LastWriteTime;
        }
        return entry;
    }

    private static async Task CopyAsync(ZipArchiveEntry entry, ZipArchive archive, CompressionLevel compression,
        CancellationToken cancellationToken)
    {
        await using var source = entry.Open();
        await using var target = CreateEntry(archive, entry.FullName, entry, compression).Open();
        await source.CopyToAsync(target, cancellationToken);
    }

    private static async Task WriteCoverAsync(ZipArchive archive, EpubCover cover, ZipArchiveEntry? original,
        CancellationToken cancellationToken)
    {
        await using var output = CreateEntry(archive, cover.EntryPath, original).Open();
        await output.WriteAsync(cover.Bytes, cancellationToken);
    }
}
