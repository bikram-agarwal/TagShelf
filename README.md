# TagShelf

<p align="center"><img alt="TagShelf Banner" src="docs/assets/HeroArt_1920x1080.png" /></p>

<p align="center"><em>Your tags & ratings stay in your files, not locked in the app.</em></p>

**TagShelf** is a fast, lightweight, tag-first local media organizer for Windows 11. Browse your photo and video libraries by tags, clean up mistyped or stray tags across thousands of files in seconds, and batch-edit embedded tags and star ratings — with every change written directly into the files themselves.

## 🔓 Why TagShelf? No Lock-In.

Most media organizers lock your tags and ratings inside a proprietary app database. The moment you stop using the app or move your files, all the time you spent organizing is lost — your metadata is held hostage by the app.

**TagShelf flips that around:**

- **Your metadata stays in your files (or XMP sidecars):** Every tag and rating is embedded directly into the media file itself — or optionally saved alongside it in companion `.xmp` sidecar files.
- **Take your organization anywhere:** Move files to another folder, copy them to a new drive, sync them through OneDrive, or uninstall TagShelf completely — your tags and ratings stay with your files, readable by Windows File Explorer and other XMP-aware apps.
- **No proprietary database dependency:** TagShelf's local database is just a disposable search cache. Delete it and rescan anytime — your entire tagged library can be rebuilt from the metadata already embedded in your files.

Your files. Your metadata. No lock-in.

---

## 📦 Downloads

[<img src="docs/assets/badge_msstore.png" alt="Download TagShelf from Microsoft Store" height="54">](https://apps.microsoft.com/detail/9PK6BRH68XWD)
&nbsp;
[<img src="docs/assets/badge_github.png" alt="Get TagShelf on GitHub" height="54">](https://github.com/bikram-agarwal/TagShelf/releases/latest)

Available for **Windows 11 (22H2+, 64-bit)**:

- **[Microsoft Store](https://apps.microsoft.com/detail/9PK6BRH68XWD)** — Recommended. Signed by Microsoft (no SmartScreen prompt) with automatic updates.
- **WinGet** — Install or update the Windows Installer from the terminal: `winget install WizardWork.TagShelf`
- **[GitHub Releases](https://github.com/bikram-agarwal/TagShelf/releases/latest)**
  - **Windows Installer (`*-setup.exe`)** — Standard self-contained Windows installer with Start Menu/Desktop shortcuts, clean in-place upgrades, and Windows *Installed Apps* uninstallation. Stores app data in `%LocalAppData%\TagShelf`.
  - **Portable Zip (`*-portable.zip`)** — Self-contained, zero-install build. Extract anywhere and run `TagShelf.exe` (includes an optional `.bat` script to create Start Menu and Desktop shortcuts). Stores settings and cache in a local `Data\` folder alongside the executable.
  - **Lite Zip (`*-lite.zip`)** — Lightweight (~12 MB) framework-dependent build. Extract and run `TagShelf.exe` (also includes the shortcut `.bat` script and stores data in `Data\`). Requires the **.NET Desktop Runtime** and **Windows App Runtime** — if either is missing, you'll be prompted to download it on first launch.

> [!IMPORTANT]
> **Windows SmartScreen (GitHub builds):** Because the GitHub builds are unsigned open-source releases, Windows may show *"Windows protected your PC"* when running the installer or `TagShelf.exe` for the first time. Click **More info → Run anyway** to continue — or install from the **Microsoft Store** for a Microsoft-signed build.

See the 📖 **[User Guide](docs/HELP.md)** for setup instructions, feature walkthroughs, keyboard shortcuts, settings, and troubleshooting.

---

## ✨ Key Features

### 🏷️ Native File Tagging & Ratings
- **Writes directly to your files (or XMP sidecars):** Tags and star ratings (`1★–5★`) are embedded directly into each file using Windows Property System (`System.Keywords`, `System.Rating`) and native XMP writers (`.png`, `.webp`, `.heic`, `.avif`, `.mp4`, `.mov`, etc.), so they show up natively in Windows File Explorer and stay with your files forever. Prefer to leave original media files untouched? Switch **Metadata storage** in Settings to write to `.xmp` sidecar files. Or do both, with automatic sidecar-first reading and paired rename/recycle support.
- **Fast batch editing & drag-and-drop tagging:** Select multiple photos or videos (`Click+Drag` marquee selection, `Ctrl+Click`, `Shift+Click`, or `Ctrl+A`) to add/remove tags (`T`), set ratings (`0`–`5`), or batch-rename files (`F2`). Drag files onto sidebar tags to apply them, or drag tags onto files.
- **Advanced filters & tag cleanup:** Spotted a typo or want to standardize inconsistent tags? Combine tags, folder and ratings with include/exclude filters, rename a tag globally across every file in one operation, or remove a stray tag from your entire library.
- **Full Undo / Redo (`Ctrl+Z` / `Ctrl+Y`):** Safely reverses tag/rating edits on disk and restores files moved to the Recycle Bin.
- **Preserve Date Modified:** Keeps original file modification timestamps intact when editing metadata (enabled by default).

### 🔍 Tag-First Browsing & Organization
- **Sidebar navigation & combinable filters:** Browse **All Media**, **Untagged**, **File issues**, **Tags**, **Folders**, or **Ratings**. Combine tags, folders, and ratings using `Ctrl+Click`, or exclude tags and folders with `Alt+Click`, with removable filter chips and live result counts.
- **Live search & filtering:** Instantly filter by filename or tag, and narrow results by **All types**, **Photos**, or **Videos**.
- **Flexible grouping:** Group media by **Dimension**, **Format**, **Orientation**, **Path**, **Ratings**, or **Tag**, with collapsible groups and quick navigation.
- **Sorting:** Sort by **Name**, **Created**, **Modified**, **Dimension**, **Duration** (Videos), or **Size**, in either direction.
- **Windows Explorer–style file management:** Marquee drag-select across all layouts, copy (`Ctrl+C`), cut (`Ctrl+X`), and paste (`Ctrl+V`) files bidirectionally with Windows File Explorer. Drag files between folders, out to Explorer or external apps, or directly into TagShelf.
- **Fast sync & live folder watching:** Quickly picks up files added, moved, or edited while TagShelf was closed without rescanning your entire library, and watches your folders in real time while the app is open.
- **Session persistence:** Optionally restores your last active folder, filters, grouping, and sort order on startup.

### 🎨 Modern Windows 11 UI & Custom Layouts
- **Live Appearance & Layout panel:** Restyle your workspace on the fly with **System / Light / Dark** themes, **Mica / Mica Alt / Acrylic** backdrops, **4 layout styles** (**Card**, **Tile**, **Justified**, **Masonry**), selectable metadata labels, and adjustable grid density.
- **Adaptive 3-pane workspace:** Resizable, collapsible **Library** and **Details** panels that adapt automatically into slide-over drawers on narrower windows. Or toggle them yourself. Your workspace adapts to your needs.

### 🖼️ Built-In Immersive Viewer
- **Smooth Lightbox & zoom:** Inspect photos and videos full-screen with Fit / `100%` 1:1 toggle, `Ctrl+Scroll` zoom, drag-to-pan, and multi-select slideshow scoping.
- **Inline video & metadata controls:** Play videos with speed control (`0.25×–2×`), tag (`T`), and rate (`0`–`5`) without leaving the viewer.
- **Configurable HUD & toolbar styles:** Pick a minimal clean look or a toolbar with quick edit buttons. Choose where to dock the controls and let TagShelf keep them tidy.

### 🔄 Folder Compare & Visual Photo Finder
- **Compare Folders:** Recursively compare multiple source and destination folders by embedded tags and star ratings, track down missing files, and sync changes in either direction in one click.
- **Visual Photo Finder:** Find visually matching photos across folders — even when renamed, resized, or moved. Powered by perceptual image hashing. Also helps locate missing photos in Folder Compare.

### 🛡️ Safety & Windows Integration
- **Large-batch guardrail:** Confirmation (defaulting to Cancel) before metadata writes affecting 50+ files, with warnings for OneDrive online-only files that may need downloading.
- **Built-in library health check & repair:** Automatically spots files with wrong extensions, malformed headers, or fragmented MP4 containers — filter them instantly under **File issues** and repair them on the spot.
- **OneDrive awareness:** Identifies cloud-only placeholders and avoids accidentally downloading them during library scans.
- **Custom & shared Data folder:** Move TagShelf's local database and cache to any folder (or share one folder between Microsoft Store and GitHub builds) from **Settings → Files & Metadata → Data folder**, protected by a schema-version safeguard.
- **Windows File Explorer integration & Temporary View:** Right-click any folder in File Explorer → **Open in TagShelf**, or right-click photos/videos → **Edit with TagShelf** to tag, rate, or rename files outside your library in a lightweight temporary window (with one-click **Add to Library** if you want to keep the folder).
- **Windows Jump List quick actions:** Jump straight into **Compare Folders**, **Photo Finder**, or **Settings** from Start Menu Search or the taskbar right-click menu (Microsoft Store build).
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

## 🛠️ Building from Source

**Prerequisites:**
- [.NET SDK](https://dotnet.microsoft.com/) (targeting `net11.0-windows10.0.26100.0`)
- Windows 11 (`x64`)

```powershell
# Run core unit tests
dotnet test .\tests\TagShelf.Core.Tests\TagShelf.Core.Tests.csproj -p:Platform=x64 -c Debug

# Build the app
dotnet build .\src\TagShelf.App\TagShelf.App.csproj -p:Platform=x64 -c Debug

# Build release packages (msix, setup .exe, portable .zip, lite .zip, or all)
.\scripts\build-release.ps1 -Target all
.\scripts\build-release.ps1 -Target msix
.\scripts\build-release.ps1 -Target setup
.\scripts\build-release.ps1 -Target portable
.\scripts\build-release.ps1 -Target lite
```

---

## 🖼️ Screenshots

<table>
<tr>
<td width="50%" align="center" valign="top">
<img src="docs/assets/1-Gallery.jpg" alt="Main app window" width="450" /><br />
</td>
<td width="50%" align="center" valign="top">
<img src="docs/assets/2-Gallery-Dark-Details.jpg" alt="Main app window dark mode with details pane" width="450" /><br />
</td>
</tr>

<tr>
<td width="50%" align="center" valign="top">
<img src="docs/assets/3-Photo-Viewer.jpg" alt="Photo viewer" width="450" /><br />
</td>
<td width="50%" align="center" valign="top">
<img src="docs/assets/4-Filtering-and-Tagging.jpg" alt="Advanced filtering and batch tagging" width="450" /><br />
</td>
</tr>

<tr>
<td width="50%" align="center" valign="top">
<img src="docs/assets/5-Folder-Compare.jpg" alt="Folder compare utility" width="450" /><br />
</td>
<td width="50%" align="center" valign="top">
<img src="docs/assets/6-Photo-Finder.jpg" alt="Photo finder utility" width="450" /><br />
</td>
</tr>

</table>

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
  <img alt="Windows 11" src="docs/assets/badge_windows_11.svg"/>
  <img alt="WinUI 3" src="docs/assets/badge_winui_3.svg"/>
  <img alt=".NET" src="docs/assets/badge_dotnet.svg"/>
  <img alt="C#" src="docs/assets/badge_csharp.svg"/>
  <img alt="SQLite" src="docs/assets/badge_sqlite.svg"/>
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
  <a href="https://github.com/bikram-agarwal/TagShelf/releases/latest"><img alt="Release" src="https://img.shields.io/github/v/release/bikram-agarwal/TagShelf?color=57606A&include_prereleases&logo=github&style=for-the-badge&labelColor=24292F"/></a>
  <a href="https://apps.microsoft.com/detail/9PK6BRH68XWD"><img alt="Microsoft Store" src="https://img.shields.io/badge/Microsoft%20Store-v1.3.1-0078D4?logo=microsoftstore&logoColor=white&style=for-the-badge&labelColor=004E8C"/></a>
  <a href="#-downloads"><img alt="WinGet" src="https://img.shields.io/winget/v/WizardWork.TagShelf?color=00A4EF&label=WinGet&logo=windowsterminal&logoColor=white&style=for-the-badge&labelColor=006B9E"/></a>
  <br/>
  Made with ❤️ by Bikram Agarwal
</p>
