# Bookbind for Jellyfin

Bookbind adds **Sync Metadata to File** to the three-dot menu for local EPUB books in Jellyfin Web. Use it after editing a book’s metadata or primary image to write those changes into the file itself. Only administrators can see and run the action.

## Install

Bookbind 1.0 targets Jellyfin Server **12.4** and its bundled Jellyfin Web client.

1. Open **Dashboard → Plugins → Manage Repositories**, then add a repository named **Bookbind**.
2. Paste `https://raw.githubusercontent.com/poolroxjosh/jellyfin-metadata-writer/main/manifest.json`.
3. Return to **Plugins**, search for **Bookbind**, select **Install**, then restart Jellyfin.
4. Open an EPUB book in Jellyfin Web and choose **⋯ → Sync Metadata to File**. Hard-refresh the page if it was open during installation.

Jellyfin needs permission to read the EPUB and write and replace files in its containing directory. For a container, mount the books directory read-write.

## What it writes

| Jellyfin field | EPUB metadata |
| --- | --- |
| Title and explicit sort title | Dublin Core title and EPUB 3 title refinement or EPUB 2 sort metadata |
| People with Author or Writer roles | Dublin Core creators |
| Overview and release date or year | Dublin Core description and publication date |
| Studios | Dublin Core publishers |
| Genres and tags | Dublin Core subjects |
| Series and book number | EPUB 3 collection metadata or Calibre series metadata for EPUB 2 |
| Explicit metadata language | Dublin Core language |
| ISBN, ISSN, DOI, ASIN, OCLC, and LCCN when present | Dublin Core identifiers |
| Primary image | Embedded EPUB cover |

Bookbind keeps embedded values when the corresponding Jellyfin fields are blank. It preserves unrelated metadata, chapters, resources, and the EPUB’s publication identifier. Reading progress and favorites stay in Jellyfin. The sync uses the current saved Jellyfin values, so save your changes in the editor before running it.

Bookbind checks for changes before writing. When a write is needed, it rebuilds and validates the archive in a temporary file beside the original, then replaces the original in one filesystem operation. If the EPUB already matches, it leaves the file untouched.

Signed, DRM-protected, and multi-rendition EPUBs are rejected. Existing covers retain their resource path and format. Bookbind supports JPEG, PNG, GIF, and WebP cover resources. Replacing a GIF cover requires a GIF primary image. If a book has no declared cover, Bookbind embeds the primary image as JPEG or PNG.

## Jellyfin Web compatibility

The item menu extension targets the shared menu bundle in the official Jellyfin Web 12.4 distribution. Bookbind serves the modified bundle at request time without editing files in the web installation. A separately hosted or rebuilt web client and native client menus do not get the action. Clear any reverse-proxy cache for the menu bundle after installation if your proxy caches Jellyfin’s web assets.

The administrator API is `POST /Bookbind/Items/{itemId}/Sync` and uses Jellyfin’s normal authentication. The server resolves the item, EPUB path, metadata, and cover.

## Build

Run `dotnet build src/Bookbind.csproj -c Release` using the .NET 10 SDK, then run `python3 scripts/package.py` to create the install ZIP and update the manifest. The install ZIP contains `Jellyfin.Plugin.Bookbind.dll` at its root. Jellyfin provides the runtime dependencies.
