using System.Collections.Concurrent;
using System.Globalization;
using Jellyfin.Data.Enums;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ScribeFin;

[ApiController]
[Route("ScribeFin/Items/{itemId:guid}/Sync")]
[Authorize(Policy = Policies.RequiresElevation)]
public sealed class MetadataController(ILibraryManager library, ILogger<MetadataController> logger) : ControllerBase
{
    private static readonly ConcurrentDictionary<string, byte> InProgress = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    [HttpPost]
    public async Task<IActionResult> Sync(Guid itemId, CancellationToken cancellationToken)
    {
        var item = library.GetItemById<Book>(itemId);
        if (item is null || !item.IsFileProtocol || !Path.IsPathFullyQualified(item.Path)
            || !string.Equals(Path.GetExtension(item.Path), ".epub", StringComparison.OrdinalIgnoreCase))
        {
            return NotFound(new { message = "This item does not have a local EPUB file." });
        }

        var path = Path.GetFullPath(item.Path);
        if (!InProgress.TryAdd(path, 0))
        {
            return Conflict(new { message = "This EPUB is already being synchronized." });
        }

        try
        {
            var authors = library.GetPeople(item)
                .Where(person => person.Type is PersonKind.Author or PersonKind.Writer)
                .Select(person => person.Name);

            var cover = item.GetImageInfo(ImageType.Primary, 0);
            if (cover is { IsLocalFile: false })
            {
                cover = await library.ConvertImageToLocal(item, cover, 0);
            }

            var metadata = new BookMetadata(
                item.Name,
                item.ForcedSortName,
                authors.ToArray(),
                item.Overview,
                item.PremiereDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                    ?? item.ProductionYear?.ToString(CultureInfo.InvariantCulture),
                item.Studios,
                item.Genres,
                item.Tags,
                item.SeriesName,
                item.IndexNumber?.ToString(CultureInfo.InvariantCulture),
                item.PreferredMetadataLanguage,
                item.ProviderIds,
                cover?.Path);

            var changed = await EpubMetadataWriter.SyncAsync(path, metadata, logger, cancellationToken);
            return Ok(new
            {
                changed,
                message = changed ? "Metadata synchronized to the EPUB." : "The EPUB is already synchronized."
            });
        }
        catch (EpubPathUnavailableException exception)
        {
            logger.LogWarning(exception, "ScribeFin could not find the EPUB for item {ItemId} at {EpubPath}", itemId, path);
            return NotFound(new
            {
                message = $"Jellyfin could not find the EPUB or its folder at \"{path}\". Check the library path and media mount."
            });
        }
        catch (UnauthorizedAccessException exception)
        {
            logger.LogWarning(exception, "ScribeFin was denied filesystem access while synchronizing item {ItemId} at {EpubPath}",
                itemId, path);
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                message = $"Jellyfin was denied filesystem access while syncing \"{path}\". Its service account needs permission to read the EPUB and create and replace files in its folder."
            });
        }
        catch (InvalidDataException exception)
        {
            logger.LogWarning(exception, "ScribeFin could not validate EPUB for item {ItemId} at {EpubPath}", itemId, path);
            return UnprocessableEntity(new { message = "Could not sync this EPUB. " + exception.Message });
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(exception, "ScribeFin failed to synchronize item {ItemId} at {EpubPath}", itemId, path);
            return StatusCode(StatusCodes.Status500InternalServerError,
                new { message = "Could not sync the EPUB. Check the Jellyfin server log for details." });
        }
        finally
        {
            InProgress.TryRemove(path, out _);
        }
    }
}
