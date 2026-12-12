# TagShelf

<p align="center">
  <img alt="TagShelf Banner" src="docs/assets/feature_tagshelf.jpg" />
</p>

<p align="center">
  <strong>Tag-first local media browser with fast batch-editing for native file tags.</strong><br/>
  <em>Your tags stay in your files, not the app.</em>
</p>

**TagShelf** is a fast, lightweight, tag-first local media browser for Windows 11. Browse your photo and video libraries by tags, clean up mistyped or stray tags across thousands of files in seconds, and batch-edit embedded tags and star ratings — with every change written directly into the files themselves.

## 🔓 Why TagShelf? No Lock-In.

Most media organizers lock your tags and ratings inside a proprietary app database. The moment you stop using the app or move your files, all the time you spent organizing is lost — your metadata is held hostage by the app.

**TagShelf flips that around:**

- **Your metadata stays in your files:** Every tag and star rating is embedded directly into the media file itself.
- **Take your organization anywhere:** Move files to another folder, copy them to a new drive, sync them through OneDrive, or uninstall TagShelf completely — your tags and ratings stay with your files, readable by Windows File Explorer and other XMP-aware apps.
- **No proprietary database dependency:** TagShelf's local database is just a disposable search cache. Delete it and rescan anytime — your entire tagged library can be rebuilt from the metadata already embedded in your files.

Your files. Your metadata. No lock-in.

---

## 📦 Downloads

Download the latest release from [GitHub Releases](https://github.com/bikram-agarwal/TagShelf/releases/latest):

- **Windows Installer (`TagShelf-v*-win-x64-setup.exe`)** — Recommended self-contained installer with Start Menu shortcuts and uninstaller. Stores app data in `%LocalAppData%\TagShelf`.
- **Portable Zip (`TagShelf-v*-win-x64-portable.zip`)** — Self-contained, zero-install version. Stores settings and cache in a local `Data\` folder alongside `TagShelf.exe`, making it easy to carry on a USB drive or move anywhere.
- **Lite Zip (`TagShelf-v*-win-x64-lite.zip`)** — Lightweight framework-dependent version (~12 MB) for PCs with the .NET Desktop Runtime and Windows App Runtime already installed. Also stores data locally in `Data\`.

> **Requirements:** Windows 11 (22H2 / build 22621+), 64-bit (`x64`).

---

## ✨ Key Features

### 🏷️ Native File Tagging & Ratings

- **Writes directly to your files:** Tags and star ratings (`1★–5★`) are embedded directly into each file using Windows Property System (`System.Keywords`, `System.Rating`) and native XMP writers (`.png`, `.webp`, `.heic`, `.avif`, `.mp4`, `.mov`, etc.), so they show up natively in Windows File Explorer and stay with your files forever.
- **Fast batch editing & drag-and-drop tagging:** Select multiple photos or videos (`Ctrl+Click`, `Shift+Click`, or `Ctrl+A`) to add/remove tags (`T`), set ratings (`0`–`5`), or batch-rename files (`F2`). Drag files onto sidebar tags to apply them, or drag tags onto files.
- **Global tag cleanup & renaming:** Spotted a typo or want to standardize inconsistent tags? Combine tags with an AND filter, rename a tag globally across every file in one operation, or remove a stray tag from your entire library.
- **Full Undo / Redo (`Ctrl+Z` / `Ctrl+Y`):** Reverses tag and rating changes directly on disk.
- **Preserve Date Modified:** Keeps original file modification timestamps intact when editing metadata (enabled by default).

### 🔍 Tag-First Browsing & Organization

- **Sidebar navigation & combinable filters:** Browse **All Media**, **Untagged**, **File issues**, **Tags**, **Folders**, or **Ratings**. Combine tags, folders, and ratings using `Ctrl+Click`, or exclude tags with `Alt+Click`, with removable filter chips and live result counts.
- **Live search & filtering:** Instantly filter by filename or tag, and narrow results by **All types**, **Photos**, or **Videos**.
- **Flexible grouping:** Group media by **Dimension**, **Format**, **Orientation**, **Path**, **Ratings**, or **Tag**, with collapsible groups and quick navigation.
- **Sorting:** Sort by **Name**, **Created**, **Modified**, **Dimension**, **Duration** (Videos), or **Size**, in either direction.
- **Windows Explorer–style file management:** Copy (`Ctrl+C`), cut (`Ctrl+X`), and paste (`Ctrl+V`) files bidirectionally with Windows File Explorer. Drag files between folders, out to Explorer or external apps, or directly into TagShelf.
- **Live folder watching:** Automatically syncs external file additions, renames, and edits on disk.
- **Session persistence:** Optionally restores your last active folder, filters, grouping, and sort order on startup.

### 🎨 Modern Windows 11 UI & Custom Layouts
- **Live Appearance & Layout panel:** Restyle your workspace on the fly with **System / Light / Dark** themes, **Mica / Mica Alt / Acrylic** backdrops, **4 layout styles** (**Card**, **Tile**, **Justified**, **Masonry**), selectable metadata labels, and adjustable grid density.
- **Adaptive 3-pane workspace:** Resizable, collapsible **Library** and **Details** panels that adapt automatically into slide-over drawers on narrower windows. Or toggle them yourself. Your workspace adapts to your needs.

### 🖼️ Built-In Immersive Viewer
- **Smooth Lightbox & zoom:** Inspect photos and videos full-screen with Fit / `100%` 1:1 toggle, `Ctrl+Scroll` zoom, drag-to-pan, and multi-select slideshow scoping.
- **Inline video & metadata controls:** Play videos with speed control (`0.25×–2×`), tag (`T`), and rate (`0`–`5`) without leaving the viewer.
- **Configurable HUD & toolbar styles:** Pick a minimal clean look or a toolbar with quick edit buttons. Choose where to dock the controls and let TagShelf keep them tidy.

### 🛡️ Safety & Windows Integration

- **Large-batch guardrail:** Confirmation (defaulting to Cancel) before metadata writes affecting 50+ files, with warnings for OneDrive online-only files that may need downloading.
- **Built-in library health check & repair:** Automatically spots files with wrong extensions, malformed headers, or fragmented MP4 containers — filter them instantly under **File issues** and repair them on the spot.

- **OneDrive awareness:** Identifies cloud-only placeholders and avoids accidentally downloading them during library scans.
- **Native Windows file operations:** Rename or batch-rename files (`F2`), open them with installed applications, reveal them in File Explorer, copy filenames or paths, access Windows Properties (`I`), and safely move files to the Recycle Bin.
- **Performance overlay (`F12`):** Toggle a draggable live diagnostic overlay showing CPU, RAM, GPU VRAM, and thumbnail statistics.
- **Privacy-conscious diagnostics:** Export diagnostic logs with personal information scrubbed for bug reports.

---

## 📁 Supported Formats

| Type | Extensions |
|---|---|
| **Photos** | `.jpg`, `.jpeg`, `.png`, `.webp`, `.heic`, `.heif`, `.avif`, `.tiff`, `.tif`, `.bmp` |
| **Videos** | `.mp4`, `.mov`, `.m4v` |

---

## 📖 Documentation

See [docs/HELP.md](docs/HELP.md) for the complete user guide, including setup instructions, feature explanations, keyboard shortcuts, settings, and troubleshooting.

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
