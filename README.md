# ScribeFin for Jellyfin

ScribeFin adds **Sync Metadata to File** to the three-dot menu for local EPUB books in Jellyfin Web. Use it after editing a book’s metadata or primary image to write those changes into the file itself. Only administrators can see and run the action.

## Install

ScribeFin targets Jellyfin Server **12.4** and its bundled Jellyfin Web client.

1. Open **Dashboard → Plugins → Manage Repositories**, then add a repository named **ScribeFin**.
2. Paste `https://raw.githubusercontent.com/poolroxjosh/ScribeFin/main/manifest.json`.
3. Return to **Plugins**, select **All**, open **ScribeFin**, select **Install**, then restart Jellyfin.
4. Open an EPUB book in Jellyfin Web and choose **⋯ → Sync Metadata to File**. Hard-refresh the page if it was open during installation.

If you installed Bookbind 1.0, uninstall **Bookbind** and restart Jellyfin before installing ScribeFin. Remove the old Bookbind repository entry and use the URL above. A clean reinstall avoids repeated restart prompts from Jellyfin's plugin updater when it sees the superseded Bookbind version.

### If Jellyfin reports permission denied

Jellyfin must be able to read the EPUB and create and replace files in its containing directory. For a container, check that the mount is read-write and that the host or NAS permissions grant the account running Jellyfin permission to replace the existing EPUB. Permissions to edit Jellyfin metadata or create a new file alone are insufficient to replace an existing file on some shares. The server log identifies the affected EPUB.

### If Jellyfin cannot find the EPUB

Check the **Path** on the item's **Edit metadata** screen. For a container, this is the path inside the container. Compare it with the exact filename and location on the storage mounted into Jellyfin. If the file was moved or renamed, scan the library once Jellyfin can see the new location and open the newly indexed item.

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

ScribeFin keeps embedded values when the corresponding Jellyfin fields are blank. It preserves unrelated metadata, chapters, resources, and the EPUB’s publication identifier. Reading progress and favorites stay in Jellyfin. The sync uses the current saved Jellyfin values, so save your changes in the editor before running it.

ScribeFin checks for changes before writing. When a write is needed, it rebuilds and validates the archive in a temporary file beside the original, then replaces the original in one filesystem operation. If the EPUB already matches, it leaves the file untouched.

Signed, DRM-protected, and multi-rendition EPUBs are rejected. Existing covers retain their resource path and format. ScribeFin supports JPEG, PNG, GIF, and WebP cover resources. Replacing a GIF cover requires a GIF primary image. If a book has no declared cover, ScribeFin embeds the primary image as JPEG or PNG.

## Jellyfin Web compatibility

The item menu extension targets the shared menu bundle in the official Jellyfin Web 12.4 distribution. ScribeFin serves the modified bundle at request time without editing files in the web installation. A separately hosted or rebuilt web client and native client menus do not get the action. Clear any reverse-proxy cache for the menu bundle after installation if your proxy caches Jellyfin’s web assets.

The administrator API is `POST /ScribeFin/Items/{itemId}/Sync` and uses Jellyfin’s normal authentication. The server resolves the item, EPUB path, metadata, and cover.

## Build

Run `dotnet build src/ScribeFin.csproj -c Release` using the .NET 10 SDK, then run `python3 scripts/package.py` to create the install ZIP and update the manifest. The install ZIP contains `Jellyfin.Plugin.ScribeFin.dll` at its root. Jellyfin provides the runtime dependencies.
