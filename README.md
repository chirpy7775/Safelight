# Safelight

A portable photo and video viewer for Windows with a native Windows 11 look.

![The gallery: photos and videos in one timeline](docs/gallery.jpg)

It covers three ways of looking at pictures in one app:

- **Viewer.** Open a file, flip through the rest of the folder with the arrow keys, press Esc to close. If the folder is open in File Explorer, the order of files is the same as there. A sidebar next to the picture shows the folder tree: click a folder to look through it. With “Include subfolders” switched on, that goes through everything inside it. Settings can also show the files in the sidebar, inside their folders or below them. A double click on the picture leads back to its folder.
- **Folders.** A folder tree, thumbnails with file names or a list with dates and sizes, and a preview pane. The files can be sorted by name, size, type, and by the date they were taken, created or modified, also those of all subfolders together. Plus copy, move, rename and delete to the Recycle Bin.
- **Gallery.** All photos and videos from the chosen folders and their subfolders in one timeline, sorted by the date they were taken, like the gallery on a phone.

| Viewer | Video |
|---|---|
| ![A photo in the viewer with the filmstrip below](docs/viewer.jpg) | ![A video with its controls and the info pane](docs/video.jpg) |
| **Folders** | **Folders as a list** |
| ![The folder tree, thumbnails and the preview pane](docs/folders.jpg) | ![The same folder as a list with dates, types and sizes](docs/list.jpg) |
| **Sidebar in the viewer** | **Batch rename** |
| ![A photo in the viewer, on the left the folder tree](docs/sidebar.jpg) | ![The batch rename window with the old and the new names](docs/rename.jpg) |

Many files can be renamed at once after a template, for example by the date the photos were taken: `$Y$M$D_$H$N$S` gives `20250920_193800.jpg`. Files without such a date inside keep their names. The new names are shown before anything happens, nothing is ever overwritten, and the old names can be brought back with one click.

Deleted files go to the Recycle Bin, or, if you switch it on in Settings, to the folder `Safelight Trash` in the root of the same drive. The folders inside it are the same as on the drive, so you can look through what you have deleted, and moving its contents back to the root restores everything. Files are only moved there, never copied or overwritten: a second file with the same name gets a number. The folder is not emptied automatically.

There is no editor: the only change Safelight makes to the picture itself is lossless rotation of JPEG files.

## Formats

| | |
|---|---|
| Photos | JPEG, PNG, GIF, BMP, TIFF, WebP, AVIF, HEIC, JPEG XL, JPEG 2000, SVG, PSD, EXR and others |
| Camera RAW | DNG, CR2, CR3, NEF, ARW, RAF, ORF, RW2 and others |
| Animation | GIF, WebP, APNG, AVIF, JPEG XL |
| Video | AV1, HEVC, H.264, VP9 and whatever else mpv plays, with hardware decoding when the GPU supports it (can be switched off in Settings) |

All decoders are included, so no codecs from the Microsoft Store are needed. The full list of file extensions is in [Core/Formats.cs](Core/Formats.cs).

## Requirements

64-bit Windows 10 version 2004 or later, or Windows 11. So far it has been tested only on Windows 11 24H2.

Photos are shown in the colours of the monitor when it has a colour profile, for example a calibrated or a wide-gamut one. Videos and thumbnails are not converted.

## Portable by design

There is no installer. Everything the app writes (settings, thumbnail cache, temporary files) goes to the `Data` folder next to `Safelight.exe`, and the whole folder can be moved anywhere.

There are two exceptions, both optional and both limited to registry entries of the current user:

- **Settings → Open photos and videos in Safelight by default** adds Safelight to the Windows app list. The **Remove** button deletes the entries.
- **Settings → Picture previews in Explorer** shows pictures that open in Safelight by default as pictures instead of the app icon, including the table view. Windows makes the thumbnails, and Safelight adds the formats Windows does not know (WebP, HEIC, PSD, SVG and others on LTSC). The same goes for videos: HEVC and VP9 get a frame from the player of Safelight. While Explorer asks for such previews, `Safelight.exe` runs in the background without a window and closes a few seconds after the last one. The switch uses `safelight-thumbs.dll` from the app folder and only the entries of Safelight itself. Turning the switch off deletes them.

Safelight changes these entries only when you press a button in Settings, never on its own. After moving the folder, press **Turn on…** there again: the entries, including the one Windows makes for **Open with → Always**, will point to the new place.

Turn both off before deleting the app folder. While the previews are on, Explorer keeps `safelight-thumbs.dll` open: if Windows says that the file is in use when you update or delete the app, restart Explorer in Task Manager and try again.

The interface is in English. Russian can be selected in Settings.

## Building

You need Windows, an internet connection and the [.NET SDK 10](https://dotnet.microsoft.com/download). Visual Studio is not required.

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

The script downloads `libmpv-2.dll`, the libwebp sources and the Zig compiler on the first run, checks their SHA-256, compiles `safelight-thumbs.dll`, restores the NuGet packages and publishes the app to `dist\Safelight` (about 370 MB). Run `dist\Safelight\Safelight.exe`, or copy the folder wherever you like.

If the pinned libmpv release is no longer available, take `libmpv-2.dll` from any recent `mpv-dev-lgpl-x86_64` archive at [zhongfly/mpv-winbuild](https://github.com/zhongfly/mpv-winbuild/releases), put it into `native\` and run the script again. The build must support `d3d11-output-mode=composition`.

To make a release archive, add `-Zip`. It creates `dist\Safelight-<version>-win-x64.zip` with the app and all the licenses but without the `Data` folder, and prints its SHA-256.

## Tests

```powershell
dotnet run --project tests -c Release   # decoding, colours, settings, gallery index, Explorer previews
powershell -ExecutionPolicy Bypass -File tests\ui.ps1   # the built app: windows, keys, folders
```

Build the app first. The second script presses keys in real windows, so leave the mouse and the keyboard alone for a minute; it works on a copy of the app and leaves pictures of the windows in `tests\out`. On every push GitHub only builds the app, runs the unit tests and checks that the app starts and shows a photo. Run the second script yourself before a release. Two of its tests change settings of Windows (a monitor profile and the previews in Explorer) and therefore never run on your computer, only on GitHub when the workflow is started by hand.

## Releasing

Raise the version in `Safelight.csproj` and `app.manifest`, commit it and push it to `main`. When GitHub has built and tested it, push a tag with the same version:

```powershell
git tag v1.2.3
git push origin v1.2.3
```

GitHub then publishes the archive that it has already built from this commit, with the list of commits since the last version. Nothing is built twice. If the build is not finished or has failed, or if the versions differ, nothing is published. The archive is kept for a week; after that, run the build of the commit again before pushing the tag.

## Keyboard shortcuts

| Key | Viewer |
|---|---|
| ← / → | Previous / next file |
| Esc | Leave full screen, then close or go back |
| F11 or Enter | Full screen |
| Ctrl+0 / Ctrl+1 | Fit to window / actual size |
| + / − | Zoom |
| Ctrl+R / Ctrl+Shift+R | Rotate right / left |
| F | Show or hide the filmstrip |
| B | Show or hide the sidebar with the folders |
| I | File info |
| F5 | Slideshow |
| Del | Delete to the Recycle Bin or to `Safelight Trash` |
| Shift+F2 | Batch rename, also on the pages with folders and the gallery |
| Space | Play or pause a video; next file for photos |
| Ctrl+← / Ctrl+→ | Seek 5 seconds in a video |
| ↑ / ↓, M | Volume and mute in a video |
| Click on a photo | One picture pixel per screen pixel at this place. Drag to move the picture, the next photos are shown at the same place and zoom. Another click shows the whole photo again |
| Hold the left button on a photo | Magnifier: one picture pixel per screen pixel at the place under the mouse, the wheel and the arrow keys show the same place of the next photo, to compare two shots, Shift+wheel changes the zoom. Released, the whole photo is back |
| Double click on a photo or a video | Back to its folder |
| Triple click | Full screen on / off |
| Click on a video | Hide or show the controls |
| Wheel over the picture | Previous / next file. With Ctrl: zoom, or the volume in a video. Can be swapped in Settings |
| Wheel over the bottom bar | Previous / next file |

## Source layout

| Path | Contents |
|---|---|
| `Program.cs` | Entry point: one instance for all files, the first picture is decoded before there is a window |
| `MainWindow.xaml.cs` | The window: the main page, the viewer over it, the dialogs |
| `Views/ShellView.*` | The main page: `Gallery`, `Folders`, `Commands` for the chosen files; `SettingsPage.cs` |
| `Views/MediaGrid.*` | The list of files as tiles or lines: `Tiles` on the screen, `Selection`, `Input`; `MediaCell.cs` is one tile, `MediaLayout.cs` tells where it is |
| `Views/ViewerView.*` | The viewer: `Folder` (the files it goes through and the sidebar), `Input`, `Info`, `Commands` |
| `Views/PictureStore.cs`, `ZoomCanvas.cs`, `Filmstrip.xaml.cs`, `VideoView.xaml.cs` | Parts of the viewer: the pictures made ready ahead, the picture with zoom and magnifier, the filmstrip, the video player |
| `Views/SidePane.*`, `SideTree.*`, `SideSplit.*` | The sidebar of the viewer as a tree or as two lists |
| `Core/ImageLoader.cs` | Decoding: `Wic`, `Webp`, `HdrStill`, Magick.NET for the rest; `Animator.cs` for animations |
| `Core/ThumbService.cs` | Thumbnails: from the memory, the database (`Cache.cs`) or the file; `VideoThumbnailer.cs` for videos |
| `Core/Helper.cs` | The second `Safelight.exe` with a low priority: it makes the thumbnails and reads the dates, so the window never waits for that |
| `Core/Library.cs`, `FolderReader.cs`, `FileScan.cs` | The files of the gallery, of one folder, and the search on the disk |
| `Core/MetaReader.cs`, `BatchRename.cs`, `JpegRotate.cs` | Dates and details of a file, new names, rotation without loss |
| `Core/Mpv*.cs` | Binding to libmpv |
| `Core/Shell.cs`, `RecycleBin.cs`, `Thumbnails.cs` | What Windows does: clipboard, deleting, file associations, previews in Explorer |
| `Core/Trash.cs` | The folder for deleted files that can be used instead of the Recycle Bin |
| `Core/Loc.cs` | Translations. The English text in the code is the key |
| `thumbnails/` | Thumbnail and icon handlers for Explorer, in C |
| `Assets/` | The icon and `icon.py`, the script that draws it (Python with Pillow, Firefox) |
| `tests/` | Unit tests, and `ui.ps1`, which uses the app like a person |

The interface is built with WinUI 3 and Win2D.

## License

Safelight is under the [GNU General Public License v3.0](LICENSE).

Additional permission under section 7 of the GPL: if you modify Safelight, or any covered work, by linking or combining it with the Windows App SDK, WebView2 or .NET (or a modified version of them), containing parts covered by the terms of their licenses, the licensors of Safelight grant you additional permission to convey the resulting work.

The photos in the screenshots are from [Unsplash](https://unsplash.com).

The built app also includes [mpv](https://mpv.io) with FFmpeg (video), [Magick.NET](https://github.com/dlemstra/Magick.NET) (image formats), [MetadataExtractor](https://github.com/drewnoakes/metadata-extractor-dotnet) (EXIF), [Win2D](https://github.com/microsoft/Win2D), Windows App SDK, .NET and SQLite, each under its own license. They are listed in [THIRD-PARTY.txt](THIRD-PARTY.txt), with links to the sources of mpv and FFmpeg.

mpv is taken in its LGPL build. Do not replace it with the regular GPL build in a copy that you publish: its GPL conflicts with the license of the Windows App SDK, and the permission above does not cover mpv.
