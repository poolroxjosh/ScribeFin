using System.IO.Compression;
using System.Xml.Linq;
using SkiaSharp;
using static Jellyfin.Plugin.ScribeFin.EpubMetadataWriter;

namespace Jellyfin.Plugin.ScribeFin;

internal sealed record EpubCover(string EntryPath, byte[] Bytes, bool IsNew, bool Changed)
{
    private const int MaximumBytes = 40 * 1024 * 1024;
    private const long MaximumPixels = 40_000_000;

    public static EpubCover Apply(ZipArchive archive, string packagePath, PackageMetadata package, string imagePath)
    {
        using var input = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length <= 0 || input.Length > MaximumBytes)
        {
            throw new InvalidDataException("The primary image is empty or exceeds 40 MB.");
        }

        var original = new byte[(int)input.Length];
        input.ReadExactly(original);
        using var data = SKData.CreateCopy(original);
        using var codec = SKCodec.Create(data);
        if (codec is null || (long)codec.Info.Width * codec.Info.Height > MaximumPixels)
        {
            throw new InvalidDataException("The primary image is unreadable or exceeds 40 megapixels.");
        }

        var files = package.Manifest.Elements(Opf + "item").ToArray();
        var legacy = package.Metas.FirstOrDefault(e => (string?)e.Attribute("name") == "cover");
        var legacyId = (string?)legacy?.Attribute("content");
        var declared = files.Where(file =>
            ((string?)file.Attribute("properties") ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .Contains("cover-image")
            || (legacyId is not null && (string?)file.Attribute("id") == legacyId)).ToArray();
        if (declared.Length > 1)
        {
            throw new InvalidDataException("The EPUB declares more than one cover image.");
        }

        var existing = declared.SingleOrDefault();
        var originalFormat = codec.EncodedFormat;
        if (existing is not null)
        {
            var path = ResolvePath(packagePath, (string?)existing.Attribute("href"));
            var entry = archive.GetEntry(path) ?? throw new InvalidDataException("The declared EPUB cover is missing.");
            var format = (string?)existing.Attribute("media-type") switch
            {
                "image/jpeg" => SKEncodedImageFormat.Jpeg,
                "image/png" => SKEncodedImageFormat.Png,
                "image/gif" => SKEncodedImageFormat.Gif,
                "image/webp" => SKEncodedImageFormat.Webp,
                _ => throw new InvalidDataException("The current EPUB cover must be a JPEG, PNG, GIF, or WebP image.")
            };
            var bytes = GetImage(original, originalFormat, codec, format);
            return new EpubCover(path, bytes, false, !Matches(entry, bytes));
        }

        var isJpeg = originalFormat == SKEncodedImageFormat.Jpeg;
        var output = GetImage(original, originalFormat, codec, isJpeg ? SKEncodedImageFormat.Jpeg : SKEncodedImageFormat.Png);
        var type = isJpeg ? "image/jpeg" : "image/png";
        var extension = isJpeg ? ".jpg" : ".png";
        var name = "scribefin-cover" + extension;
        for (var suffix = 2; archive.GetEntry(ResolvePath(packagePath, name)) is not null
            || files.Any(e => (string?)e.Attribute("href") == name); suffix++)
        {
            name = FormattableString.Invariant($"scribefin-cover-{suffix}{extension}");
        }

        var id = package.NewId("scribefin-cover");
        var item = new XElement(Opf + "item", new XAttribute("id", id), new XAttribute("href", name),
            new XAttribute("media-type", type));
        package.Manifest.Add(item);
        if (package.IsEpub3)
        {
            item.SetAttributeValue("properties", "cover-image");
        }
        if (!package.IsEpub3 || legacy is not null)
        {
            package.UpsertLegacyMeta("cover", id);
        }
        return new EpubCover(ResolvePath(packagePath, name), output, true, true);
    }

    private static byte[] GetImage(byte[] original, SKEncodedImageFormat originalFormat, SKCodec codec,
        SKEncodedImageFormat targetFormat)
    {
        // Keep the cover resource path and media type stable for existing XHTML/SVG references.
        if (originalFormat == targetFormat)
        {
            using var validation = SKBitmap.Decode(codec)
                ?? throw new InvalidDataException("The primary image could not be decoded.");
            return original;
        }
        if (targetFormat == SKEncodedImageFormat.Gif)
        {
            throw new InvalidDataException("Replacing a GIF cover requires a GIF primary image.");
        }

        using var bitmap = SKBitmap.Decode(codec)
            ?? throw new InvalidDataException("The primary image could not be decoded.");
        using var result = bitmap.Encode(targetFormat, targetFormat == SKEncodedImageFormat.Png ? 100 : 94)
            ?? throw new InvalidDataException("The primary image could not be converted to the EPUB cover format.");
        if (result.Size > MaximumBytes)
        {
            throw new InvalidDataException("The converted cover exceeds 40 MB.");
        }
        return result.ToArray();
    }

    internal static bool Matches(ZipArchiveEntry? entry, byte[] bytes)
    {
        if (entry?.Length != bytes.Length)
        {
            return false;
        }

        using var stream = entry.Open();
        Span<byte> buffer = stackalloc byte[8192];
        var offset = 0;
        int read;
        while ((read = stream.Read(buffer)) > 0)
        {
            if (read > bytes.Length - offset || !buffer[..read].SequenceEqual(bytes.AsSpan(offset, read)))
            {
                return false;
            }
            offset += read;
        }
        return offset == bytes.Length;
    }

    private static string ResolvePath(string packagePath, string? href)
    {
        if (string.IsNullOrWhiteSpace(href) || href.StartsWith('/') || href.Contains('\\') || href.Contains(':')
            || href.Contains('#') || href.Contains('?'))
        {
            throw new InvalidDataException("The EPUB cover uses an unsupported resource path.");
        }

        var parts = packagePath.Split('/').SkipLast(1).ToList();
        foreach (var segment in href.Split('/').Select(Uri.UnescapeDataString))
        {
            if (segment.Contains('/') || segment.Contains('\\') || segment.Contains('\0'))
            {
                throw new InvalidDataException("The EPUB cover has an invalid resource path.");
            }
            if (segment == "..")
            {
                if (parts.Count == 0)
                {
                    throw new InvalidDataException("The EPUB cover path goes outside the EPUB container.");
                }
                parts.RemoveAt(parts.Count - 1);
            }
            else if (segment is not ("." or ""))
            {
                parts.Add(segment);
            }
        }
        return string.Join('/', parts);
    }
}
