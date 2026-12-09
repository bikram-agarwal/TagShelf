# TagShelf

<p align="center">
  <img alt="TagShelf Banner" src="docs/assets/feature_tagshelf.jpg" />
</p>

<p align="center">
  <strong>Tag-first local media browser with fast batch-editing for native file tags.</strong><br/>
  <em>Your tags stay in your files, not the app.</em>
</p>

**TagShelf** is a fast, lightweight, tag-first local media browser for Windows 11. Point it at your library of photos and videos to browse by tag, hunt down mistyped or stray tags across thousands of files in seconds, and batch-edit embedded tags and star ratings — with every change written directly into the files themselves.

## 🔓 Why TagShelf? No Lock-In.

Most media organizers lock your tags and ratings inside a proprietary app database. The moment you stop using the app, switch PCs, or move your files, all the time you spent organizing is lost — your metadata is held hostage by the app.

**TagShelf flips that around:**
- Every tag and star rating is written **directly into the media file itself** using standard Windows Property System (`System.Keywords`, `System.Rating`) and embedded XMP metadata.
- Move your files to another folder, copy them to a new drive, sync them via OneDrive, or **uninstall TagShelf completely** — 100% of your tags and ratings stay right inside your files, readable by Windows File Explorer and other XMP-aware apps.
- TagShelf's local database is only a disposable search cache. Delete it and rescan anytime — nothing is lost.

---

## 📦 Downloads

Download the latest release from [GitHub Releases](https://github.com/bikram-agarwal/TagShelf/releases/latest):

- **Windows Installer (`TagShelf-v*-win-x64-setup.exe`)** — Recommended self-contained installer with Start Menu shortcuts and uninstaller (no extra runtime needed; stores app data in `%LocalAppData%\TagShelf`).
- **Portable Zip (`TagShelf-v*-win-x64-portable.zip`)** — Self-contained zero-install zip (no extra runtime needed; stores settings and cache in a local `Data\` folder next to `TagShelf.exe`).
- **Lite Zip (`TagShelf-v*-win-x64-lite.zip`)** — Lightweight framework-dependent zip for systems that already have the .NET Desktop Runtime and Windows App Runtime installed (also stores settings and cache locally in `Data\`).

> **Requirements:** Windows 11 (22H2 / build 22621+), 64-bit (`x64`).

---

## ✨ Key Features

### 🏷️ Native File Tagging & Ratings
- **Writes directly to your files:** Tags and star ratings (`1★–5★`) are embedded directly into each file using Windows Property System (`System.Keywords`, `System.Rating`) and native XMP writers (`.png`, `.webp`, `.heic`, `.avif`, `.mp4`, `.mov`, etc.), so they show up natively in Windows File Explorer and stay with your files forever.
- **Fast batch editing & drag-and-drop tagging:** Select multiple photos or videos (`Ctrl+Click`, `Shift+Click`, or `Ctrl+A`) to add/remove tags (`T`), set star ratings (`0`–`5`), batch rename (`F2`), or drag files directly onto sidebar tags (or tags onto files).
- **Global tag cleanup & renaming:** Spot a typo'd tag or decide to standardize a tag name across thousands of files? Hover any tag in the sidebar and click `•••` (or right-click) to combine tags with an AND filter, rename a tag globally across every file in one shot, or delete a stray tag from your entire library.
- **Full Undo / Redo (`Ctrl+Z` / `Ctrl+Y`):** Reverses tag and rating writes directly on disk.
- **Preserve Date Modified:** Keeps original file timestamps intact when editing tags or ratings (enabled by default).

### 🔍 Tag-First Browsing & Organization
- **Sidebar navigation & combinable filters:** Jump straight into **All Media**, **Untagged**, **Tags** (sortable by Count or A–Z, searchable), **Folders** (with optional subfolder inclusion), or **Ratings** (`5★` down to `1★` + Unrated). Hold `Ctrl+Click` to combine multiple filters (tags, folder, untagged, rating) with removable chips and a live filtered file count.
- **Live search & filtering:** Filter instantaneously by filename or tag, and narrow by media type (**All types**, **Photos**, **Videos**).
- **Flexible grouping:** Group media by **Dimension**, **Format**, **Orientation**, **Path**, **Ratings**, or **Tag** (with collapsible sections).
- **Sorting:** Sort ascending or descending by **Name**, **Created**, **Modified**, **Dimension**, **Duration** (Videos), or **Size**.
- **Live folder watching:** Automatically syncs external file additions, renames, and edits on disk.
- **Session persistence:** Optionally restores your last active folder, tags, grouping, and sort order on every launch.

### 🎨 Modern Windows 11 UI & Custom Layouts
- **Live Appearance & Layout slide-out panel:** Click the palette icon in the title bar to customize everything live without switching back and forth from Settings panel:
  - **Themes:** `System`, `Light`, or `Dark`.
  - **Window Backdrops:** `Mica`, `Mica Alt`, or `Acrylic`.
  - **4 Layout Styles:** **Card view**, **Tile view**, **Justified view** (aspect-ratio-preserving horizontal rows), and **Masonry view** (aspect-ratio-preserving waterfall columns) — plus a quick layout-switcher button right in the toolbar.
  - **Thumbnail Scaling:** **Fit entire photo** or **Crop to fill** (for Card and Tile views).
  - **Customizable Labels:** Pick mutually exclusive primary and secondary metadata labels for Card view (`Name`, `Created`, `Modified`, `Dimension`, `Folder`, `Format`, `Size`, `Tags`, or `(Empty)`), plus an optional **Label on hover** chip for non-card views.
- **Adjustable thumbnail size & grid density:** Drag the toolbar slider or use `Ctrl+Mouse Wheel` to make thumbnails larger or smaller so more or fewer items fit on screen at once.
- **Resizable 3-pane layout:** Drag the left sidebar, right preview pane, and collapsible sidebar sections to fit your workflow; all sizes persist automatically.

### 🖼️ Built-In Immersive Viewer
- **Smooth lightbox:** Open any photo or video in the full-window lightbox with smooth thumbnail-to-fullscreen morph transitions.
- **Fit & 100% pan/zoom:** Toggle between Fit-to-window and 1:1 original size, zoom photos and videos with `Ctrl+Scroll`, drag to pan, and step through media with arrow keys or mouse wheel.
- **Video playback controls:** Play/pause/replay with `Space`, adjust playback speed (`0.25×–2×`), and tag (`T`), rate (`0`–`5`), rename (`F2`), or inspect Properties (`I`) right inside the viewer.
- **Multi-select scoped viewing:** Open the viewer with multiple files selected to cycle cleanly through only your selected subset.
- **Configurable HUD:** Dock the floating viewer controls to any of 5 screen positions.

### 🛡️ Safety & Windows Integration
- **Large-batch guardrail:** Prompts for confirmation (defaulting to Cancel) before writing metadata across 50+ files at once, with a notice if any selected files are OneDrive online-only.
- **OneDrive aware:** Displays cloud-only indicators and avoids accidentally hydrating online-only files during scans.
- **Recycle Bin delete, Shell actions & Diagnostics:** Rename or batch-rename files (`F2`), open with any installed Windows app, reveal in File Explorer, copy filename/path, open single or multi-file Windows Properties (`I`), move files safely to the Recycle Bin, and export privacy-scrubbed diagnostic logs for bug reports.

---

## 📁 Supported Formats

| Type | Extensions |
|---|---|
| **Photos** | `.jpg`, `.jpeg`, `.png`, `.webp`, `.heic`, `.heif`, `.avif`, `.tiff`, `.tif`, `.bmp` |
| **Videos** | `.mp4`, `.mov`, `.m4v` |

---

## 📖 Documentation

- See [docs/HELP.md](docs/HELP.md) for the full user guide, workflow tips, and troubleshooting FAQ.

---

## 🛠️ Building from Source

**Prerequisites:**
- [.NET SDK](https://dotnet.microsoft.com/) (targeting `net11.0-windows10.0.26100.0`)
- Windows 11 (`x64`)

```powershell
# Run core unit tests
dotnet test .\tests\TagShelf.Core.Tests\TagShelf.Core.Tests.csproj -p:Platform=x64 -c Debug

# Build the app
dotnet build .\src\TagShelf.App\TagShelf.App.csproj -p:Platform=x64 -c Debug

# Build release packages (setup .exe, portable .zip, lite .zip, or all)
.\scripts\build-release.ps1 -Target all
.\scripts\build-release.ps1 -Target setup
.\scripts\build-release.ps1 -Target portable
.\scripts\build-release.ps1 -Target lite
```

---

## ➕ More Apps

<table>
  <tr>
    <td width="33%" align="center">
      <a href="https://github.com/bikram-agarwal/Remember">
        <img src="docs/assets/feature_remember.jpg" alt="Remember feature graphic" width="100%">
      <b>Remember</b></a><br/>
      <sub>Notes, tasks, and reminders that keep coming back until they are done.</sub>
    </td>
    <td width="33%" align="center">
      <a href="https://github.com/bikram-agarwal/FilePipe">
        <img src="docs/assets/feature_filepipe.jpg" alt="FilePipe feature graphic" width="100%">
      <b>FilePipe</b></a><br/>
      <sub>Your files, your rules. Automatically sort and move media with smart rules.</sub>
    </td>
    <td width="33%" align="center">
      <a href="https://github.com/bikram-agarwal/ObtainX">
        <img src="docs/assets/feature_obtainx.jpg" alt="ObtainX feature graphic" width="100%">
      <b>ObtainX</b></a><br/>
      <sub>Supercharged Obtainium: get Android app updates straight from the source.</sub>
    </td>    
  </tr>
</table>

---

<p align="center">
  <!-- Stack / Technical Chips -->
  <img alt="Windows 11" src="https://img.shields.io/badge/Windows%2011-0078D6?logo=windows11&logoColor=white&style=for-the-badge"/>
  <img alt="WinUI 3" src="https://img.shields.io/badge/WinUI%203-005FB8?logo=windows11&logoColor=white&style=for-the-badge"/>
  <img alt=".NET" src="https://img.shields.io/badge/.NET-512BD4?logo=dotnet&logoColor=white&style=for-the-badge"/>
  <img alt="C#" src="https://img.shields.io/badge/C%23-239120?logo=csharp&logoColor=white&style=for-the-badge"/>
  <img alt="SQLite" src="https://img.shields.io/badge/SQLite-003B57?logo=sqlite&logoColor=white&style=for-the-badge"/>
  <br/>
  <!-- Dynamic Lines of Code Badge -->
  <img alt="Lines of Code" src="https://img.shields.io/endpoint?url=https%3A%2F%2Ftokei.kojix2.net%2Fbadge%2Fgithub%2Fbikram-agarwal%2FTagShelf%2Flines&style=for-the-badge&color=aeff4d&labelColor=4b731a&label=Lines%20of%20code"/>
  <!-- Forks -->
  <a href="https://github.com/bikram-agarwal/TagShelf/network/members"><img alt="Forks" src="https://img.shields.io/github/forks/bikram-agarwal/TagShelf?color=DAA520&style=for-the-badge&labelColor=664D0F"/></a>
  <!-- Stars -->
  <a href="https://github.com/bikram-agarwal/TagShelf/stargazers"><img alt="Stars" src="https://img.shields.io/github/stars/bikram-agarwal/TagShelf?color=ffff00&style=for-the-badge&labelColor=a1a116"/></a>
  <a href="https://github.com/bikram-agarwal/TagShelf/releases"><img alt="Downloads" src="https://img.shields.io/github/downloads/bikram-agarwal/TagShelf/total?color=00bcd4&style=for-the-badge&labelColor=006064"/></a>
  <br/>
  <!-- Distribution Badges -->
  <a href="https://github.com/bikram-agarwal/TagShelf/releases/latest"><img alt="Release" src="https://img.shields.io/github/v/release/bikram-agarwal/TagShelf?color=a1168e&include_prereleases&logo=github&style=for-the-badge&labelColor=700f63"/></a>
  <br/>
  Made with ❤️ by Bikram Agarwal
</p>
