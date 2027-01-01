# TagShelf Help

## Getting started

### What's the difference between the Microsoft Store and different GitHub versions?
- **Microsoft Store:** Recommended for most users. Signed by Microsoft (no SmartScreen warning), with automatic updates managed by the Microsoft Store and clean installation/uninstallation.
- **GitHub Releases:** Unsigned open-source builds with built-in update checks, available in three variants:
  - **Windows Installer (`setup.exe`):** Self-contained (no extra runtimes needed) with a standard Windows install experience — clean in-place upgrades, desktop & Start Menu shortcuts, and standard uninstallation via Windows *Installed Apps*. Also available via **WinGet** (`winget install WizardWork.TagShelf`). Stores its local cache and settings in `%LocalAppData%\TagShelf`.
  - **Portable Zip (`portable.zip`):** Self-contained, zero-install zip (no extra runtimes needed). Extract to any folder and run `TagShelf.exe`. Includes an optional `.bat` script if you want to add Start Menu and Desktop shortcuts. Stores all settings and cache in a local `Data\` folder next to `TagShelf.exe`, making it easy to carry on a USB drive or move anywhere.
  - **Lite Zip (`lite.zip`):** Much smaller download (~12 MB) for PCs that already have the **.NET Desktop Runtime** and **Windows App Runtime** installed. Extract and run `TagShelf.exe` (also includes the shortcut `.bat` script and stores data in `Data\`). If either runtime is missing, you'll be prompted to download it when launching the app.

### Why does Windows SmartScreen say "Windows protected your PC"?
GitHub releases are unsigned, so Windows SmartScreen may flag the installer or `TagShelf.exe` as an unrecognized app on first launch. This is normal for independent open-source Windows apps. Click **More info → Run anyway** to proceed — or install the Microsoft-signed version from the [Microsoft Store](https://apps.microsoft.com/detail/9PK6BRH68XWD).

### Can I change where TagShelf stores its database, or share it between Store and GitHub builds?
- Yes — open **Settings → Files & Metadata → Data folder** and click **Change…** to pick any folder (for example, on another drive or a shared folder like `D:\TagShelfData`).
- When picking an existing Lite/Portable data folder, choose its `Data` subfolder (the folder containing `library.db`). To share data with the Microsoft Store version, pick a folder **outside** `%LocalAppData%` so Windows MSIX virtualization doesn't isolate it.
- TagShelf lets you copy your current data, use existing data in the target folder, or start fresh, and automatically restarts to apply the change. Click **Reset** anytime to switch back to the default folder (your custom folder is never deleted).
- If an older version of TagShelf ever tries to open a data folder updated by a newer breaking schema, TagShelf warns you on startup and lets you pick another folder or switch back to the default without modifying the newer database.

### How do I add my photo and video folders?
- On first launch, click **Add Media Folder…** in the center pane, or click the **+** button in the **Folders** panel on the left sidebar.
- You can also manage all library folders anytime from **Settings → Library**, or right-click any root folder in the **Folders** sidebar and choose **Remove from library…** (your files on disk are never deleted).
- TagShelf indexes your folders recursively into a fast local cache while keeping your actual files untouched.
- If you add a parent folder that already contains a previously added subfolder, TagShelf automatically absorbs the child root so files are never duplicated.

### How do I open folders or files straight from Windows File Explorer?
- Right-click any folder (or folder background) in Windows File Explorer and choose **Open in TagShelf**, or right-click one or more supported photos/videos and choose **Edit with TagShelf** (TagShelf is also registered under **Open with**).
- If the folder or files aren't in your library, TagShelf opens them in a **Temporary View** backed by a disposable session cache — any tag, rating, or rename edits save directly to the files without adding the folder to your library. Click **Add to Library** in the top banner if you'd like to keep the folder permanently, or **Back to Library** to return to your main library.
- On the **Microsoft Store** build, the top-level Windows 11 right-click menu entry is registered automatically. On **GitHub** builds (Setup, Portable, Lite), you can toggle **Show TagShelf in File Explorer right-click menu** anytime in **Settings** (no administrator privileges required).

### Where are my tags and ratings stored?
- Directly inside your files, or in standard `.xmp` sidecars — whichever you choose. Never held hostage to the app.
- Unlike most photo managers that trap your organization inside a proprietary database (where leaving the app means losing all the work you put in), TagShelf writes every tag and star rating straight into the file itself using the Windows Property System (`System.Keywords` / `System.Rating`) and standard embedded XMP metadata (`.png`, `.webp`, `.heic`, `.avif`, `.mp4`, `.mov`).
- **XMP sidecar support:** TagShelf also reads existing `.xmp` sidecar files (`filename.ext.xmp` and `filename.xmp`, with `filename.ext.xmp` taking precedence if both exist) using **sidecar-first, field-level precedence** — fields defined in the sidecar override embedded values, while other fields (like camera info or dimensions) are inherited from the media file.
- You can choose how TagShelf writes changes in **Settings → Files & Metadata → Metadata storage**:
  - **Embedded in file (Default):** Writes directly to media files without creating new `.xmp` files. If a file already has an `.xmp` sidecar, TagShelf also updates that sidecar with your changes so the old sidecar doesn't override them on the next scan.
  - **XMP sidecar (.xmp):** Leaves original media files untouched — writes only to companion `.xmp` files (ideal for preserving checksums, large videos on a NAS, or read-only archives).
  - **Embedded + Sidecar:** Writes to both the media file and a companion `.xmp` sidecar.
- Unmanaged XMP fields and namespaces from other apps (Lightroom, digiKam, Immich, Darktable) are preserved intact, and paired sidecars automatically stay with their media files when renaming or moving to the Recycle Bin.
- **If you ever stop using TagShelf, uninstall it, switch computers, or move your files elsewhere, you keep 100% of your tags and ratings.**
- TagShelf's local SQLite database is purely a fast, disposable search index and settings store — deleting it and rescanning restores your entire tagged library directly from your files and sidecars.

---

## Tagging & ratings

### How do I tag or rate a single file?
- Click any photo or video to view it in the right-hand **Details pane**.
- Click the **pencil icon** next to **Tags** (or right-click the file → **Tags…**) to open the tag picker, where you can check/uncheck existing tags or type a new tag and press `Enter` or **+ Add**.
- Click the **×** on any tag chip in the Details pane to remove that tag.
- Click the star control under **Rating** (or right-click → **Set rating**) to assign `1★–5★`, or click **Clear** to remove the rating.
- Rapid tag and rating edits in the Details pane and Lightbox are automatically batched to avoid redundant disk writes and are saved seamlessly before navigating away or closing the app.

### How do I batch-edit multiple files at once?
- Select multiple files using:
  - `Click + Drag` on empty space in the center grid to draw a marquee selection box (works in all layouts and auto-scrolls near the top/bottom edges; hold `Shift` to add or `Ctrl` to toggle)
  - `Ctrl+Click` to add or remove individual files
  - `Shift+Click` to select a range
  - `Ctrl+A` to select all currently visible files in the active view
- Click any empty space in the center grid to clear your selection.
- The Details pane lists all selected filenames and their total count/size.- Hover any filename in **Selected files** to peek at that file's thumbnail, star rating, and tags without losing your multi-selection. Click a filename and press `F2` (or click its inline rename icon) to start a batch rename beginning from that file.
- Any tags or ratings you edit in the Details pane or context menu apply to every selected file.
- In the tag picker, tags present on *some* (but not all) selected files appear in an indeterminate state — leave them unchanged to preserve existing tags, check them to apply to all, or uncheck them to remove from all.

### Why did TagShelf ask for confirmation before applying an edit?
- When a batch edit targets **50 or more files**, TagShelf shows a confirmation prompt (defaulting to **Cancel**) to prevent accidental mass writes on disk.
- If any selected files are OneDrive online-only, the prompt also notes how many files will be downloaded to write metadata.

### How do I rename or delete a tag across my whole library?
- In the left **Tags** panel, hover over a tag and click the **•••** button (to the left of the count chip), or right-click the tag:
  - **Add to active filter (AND):** Combines this tag with your current tag filter.
  - **Rename tag globally…:** Renames the tag inside every file that has it.
  - **Delete tag from all files:** Removes the tag from every file in your library.

### Can I undo deletes or tag/rating changes?
- Yes — press `Ctrl+Z` (or click **Undo** at the bottom of the **Details pane**) to revert the last tag/rating edit or restore files moved to the Recycle Bin.
- Press `Ctrl+Y` (or `Ctrl+Shift+Z`, or click **Redo**) to re-apply it.

### Will editing tags change my file's Date Modified?
- By default, **Preserve original Date Modified** is turned on in **Settings → Files & Metadata**, so TagShelf restores each file's original modified timestamp right after writing metadata.

---

## Browsing, filtering, grouping & sorting

### How do sidebar filters work?
- **All Media:** Shows every indexed photo and video across all library folders you've added to the app.
- **Untagged:** Shows files that currently have no tags — useful for working through unorganized media.
- **File issues:** Appears automatically when TagShelf detects files with metadata or container issues (fragmented MP4s, files with wrong extension, or malformed multi-root JPEG XMP packets).
- **Tags:** Click a tag to filter by it. Hold `Ctrl` and click additional tags, folders, or ratings (or use a tag's **•••** menu → **Add to active filter (AND)**) to combine filters. Hold `Alt` and click a tag (or use **•••** → **Hide files with this tag**) to exclude files with that tag. Click **×** on any chip (or **Clear**) to remove it.
- **Folders:** Browse your library's folder hierarchy. By default, clicking a folder shows only direct files inside it (like Windows Explorer); enable **Include subfolders when browsing folders** in **Settings → Startup & Browsing** to include nested subfolders. Hold `Ctrl` and click additional folders to view files from multiple folders at once (OR-combined), or hold `Alt` and click a folder to exclude it and all of its subfolders from the current view. Right-click any folder for **Paste**, **Open in Explorer**, **Add to filter**, **Hide files in this folder**, or (on root folders) **Remove from library…**.
- **Ratings:** Filter by `5★` down to `1★`, or **Unrated**.

### How do search, type, grouping, and sorting work?
- **Search box:** Filters the current view live by filename or tag name.
- **Type dropdown:** Narrow to **All types**, **Photos**, or **Videos**.
- **Grouping dropdown:** Group the grid by **Dimension** (`> 4K`, `4K / UHD`, `HD – QHD`, `≤ 720p`), **Format** (`JPG`, `PNG`, `MP4`, etc.), **Orientation** (`Landscape`, `Portrait`, `Square`), **Path**, **Ratings**, or **Tag**. Click any group header to collapse or expand it, or click the **Expand / Collapse All** button in the toolbar to toggle every group at once. 
- When 2 or more groups are visible, a floating **Section Indicator Dot Rail** appears on the right edge — click any dot to jump directly to its corresponding group.
- **Sort dropdown & direction button:** Sort ascending or descending by **Name**, **Created**, **Modified**, **Dimension**, **Duration** (available when **Videos** is selected), or **Size**.
- **Top-right sort chips:** When sorting by a non-name field, thumbnails display the sort value at the top-right. In **Card view**, if your primary or secondary card label already displays that exact same field, the redundant top-right chip is hidden automatically.

### How do copy, cut, paste, and drag-and-drop file operations work?
- **Copy, Cut & Paste (`Ctrl+C`, `Ctrl+X`, `Ctrl+V`):** Copy or cut selected files from the grid (or right-click context menu) and paste them into any folder in TagShelf (right-click a folder → **Paste**, right-click empty space in the center grid → **Paste**, or press `Ctrl+V` while viewing a single folder) — or paste them directly into Windows File Explorer, and vice versa. Right-clicking empty space in the center grid also gives quick access to **Select all**, **Refresh**, and **Open folder in Explorer**.
- **Drag & Drop to folders or Explorer:** Drag one or more thumbnails onto any folder in the **Folders** sidebar to move (same drive) or copy (different drive) — hold `Ctrl` to force Copy or `Shift` to force Move. You can also drag files out of TagShelf into Windows File Explorer or other apps, or drop files from Explorer onto a sidebar folder or the center grid (when viewing a folder).

### What keyboard/mouse shortcuts are available?

| Shortcut | Action |
|---|---|
| `F1` | Open Help |
| `Arrow keys` *(grid)* | Move selection across thumbnails |
| `Ctrl+A` | Select all visible items in the current view |
| `Click + Drag` *(empty space)* | Marquee-select thumbnails (`Shift` = add, `Ctrl` = toggle; auto-scrolls at edges) |
| `Ctrl+Click` *(media)* | Toggle individual files in selection |
| `Shift+Click` *(media)* | Select a continuous range of files |
| `Click empty space` | Deselect all files |
| `Right-click empty space` | Open quick menu (**Paste**, **Select all**, **Refresh**, **Open folder in Explorer**) |
| `Ctrl+Click` *(sidebar filter)* | Combine filters (tags, multiple folders, untagged, rating) |
| `Alt+Click` *(sidebar tag or folder)* | Exclude files with that tag or inside that folder (and its subfolders) |
| `Ctrl+Scroll` *(grid)* | Increase or decrease thumbnail size (grid density) |
| `Drag & Drop` *(media ↔ tag)* | Drag files onto a sidebar tag (or a tag onto files) to add it |
| `Drag & Drop` *(media → folder / Explorer)* | Move/copy files to a sidebar folder (`Ctrl` = Copy, `Shift` = Move) or drag out to File Explorer |
| `Ctrl+C` / `Ctrl+X` / `Ctrl+V` | Copy, cut, and paste files (interoperates with Windows File Explorer) |
| `T` | Edit tags (selected files in grid, or current file in Lightbox) |
| `0` – `5` | Clear rating (`0`) or set `1★`–`5★` (selection or Lightbox) |
| `F2` | Rename file(s) (batch rename starts from hovered/focused file on multi-select; current file in Lightbox) |
| `i` | Open Windows Properties (selection in grid; current file in Lightbox) |
| `Delete` | Move selected file(s) (or current Lightbox file) to Recycle Bin |
| `Double-click` / `Enter` | Open selected media in Lightbox (or default app) |
| `Space` *(Lightbox video)* | Play / pause video (or replay when finished) |
| `Left` / `Right` / `Scroll` *(Lightbox)* | Previous / Next item |
| `Ctrl+Scroll` *(Lightbox)* | Zoom in / out (photos and videos) |
| `Click + Drag` *(Lightbox, zoomed)* | Pan zoomed photo or video |
| `Esc` | Close Lightbox, overlay drawer, or Appearance panel |
| `Ctrl+Z` | Undo tag/rating edits or deletions |
| `Ctrl+Y` / `Ctrl+Shift+Z` | Redo tag/rating edits or deletions |
| `F12` | Toggle draggable live diagnostic overlay (CPU, RAM, GPU VRAM, thumbnails) |

---

## Appearance & layouts

### Quickly change theme & layout
Click the **palette icon** in the top-right title bar (next to Settings) to open the floating **Appearance & Layout** panel. The background stays undimmed and the panel stays open while you adjust options so you can preview every change live. Click anywhere outside (or press `Esc`) to close it.

### Themes, window backdrops & side panels
- **App theme:** Switch between **System**, **Light**, and **Dark**.
- **Window backdrop:** Choose **Mica**, **Mica Alt**, or **Acrylic**.
- **Side Panels:** Toggle the **Library** and **Details** panels on or off directly from the **Panels** section (synced with each panel's pin/close buttons and edge pull tabs).

### Adaptive layout & sidebars
- **Wide windows (`≥ 1280px`):** Both the **Library** and **Details pane** stay pinned side-by-side by default, and either can be unpinned from its header.
- **Medium (`900px–1279px`) & Compact (`< 900px`) windows:** Unpinned sidebars automatically become slide-over drawers (at Medium width, you can pin one sidebar at a time). Click the top-edge pull tab (`>` on the left edge or `<` on the right edge) anytime to open a hidden sidebar, and click outside or press `Esc` to dismiss an overlay drawer.
- **Responsive toolbar:** On narrower windows, the center toolbar automatically wraps into a clean 2-row layout so search, filtering, grouping, and sorting stay within reach.

### Layout styles
Switch styles from the **Appearance & Layout** panel or by clicking the layout-switcher icon next to the thumbnail size slider in the toolbar:
- **Card view:** Rounded cards with customizable primary and secondary metadata labels below each thumbnail.
- **Tile view:** Clean square photo/video tiles without a text footer.
- **Justified view:** Edge-to-edge horizontal rows that preserve each item's natural aspect ratio.
- **Masonry view:** Waterfall columns that preserve each item's natural aspect ratio.

### Scaling, card labels & hover labels
- **Thumbnail scaling** *(Card & Tile views)*: Choose **Fit entire photo** (no cropping) or **Crop to fill** (fills the frame cleanly).
- **Card primary & secondary labels** *(Card view)*: Choose any two distinct fields from `(Empty)`, `Name`, `Created`, `Modified`, `Dimension`, `Folder`, `Format`, `Size`, and `Tags`. Choosing a field already used by the other slot automatically swaps them. Setting both to `(Empty)` hides the footer bar.
- **Label on hover** *(Tile, Justified & Masonry views)*: Displays the chosen metadata as a compact chip at the bottom-left when hovering a thumbnail (stacked automatically above the star rating chip if the file is rated).
- **Thumbnail size & grid density:** Drag the toolbar slider or hold `Ctrl` + scroll your mouse wheel over the grid to make thumbnails larger or smaller so more or fewer items fit on screen at once.

---

## Built-in viewer (Lightbox)

### How do I open and navigate media in the Lightbox?
- **Open:** Double-click a thumbnail, press `Enter`, or click **View** in the Details pane or context menu.
- **Multi-select viewing:** If you have multiple files selected and click **View** (or press `Enter`), the lightbox scopes navigation to just your selected items (shown as `1 / N selected`).
- **Navigate:** Use `Left` / `Right` arrow keys, the on-screen arrows, or scroll your mouse wheel.
- **Video playback:** Press `Space` to play/pause (or replay after a video ends), and click the speed badge (`0.25×–2×`) on the transport bar to change playback speed (your chosen speed persists across videos and app launches).
- **Quick actions:** Press `T` to edit tags, `0`–`5` to set/clear rating, `F2` to rename, `I` for Windows Properties, or `Delete` to recycle the current file.
- **Close:** Press `Esc` or click **×**.

### How do I zoom and pan inside the Lightbox?
- Switch between **Fit** and **100%** (1:1 pixels) using the toolbar toggle. When zoomed to another level, the `100%` button displays your current zoom percentage — click it to reset back to `100%`.
- Use `Ctrl+Scroll` or the `+`/`-` buttons to zoom in and out on both photos and videos.
- Click and drag anywhere on the media to pan when zoomed in.

### How can I customize Lightbox behavior?
- Open **Settings → Media Viewer** to configure:
  - **Double-click behavior:** Open in the built-in Lightbox or your default Windows app.
  - **Viewer toolbar style:** Choose **Unified pill** (single floating pill combining zoom, tags, and rating) or **Split pills** (zoom controls separated from fast tags and rating controls).
  - **Viewer toolbar position:** Dock the floating controls to any of 5 screen positions (available in both styles). Video playback controls and the top-left HUD automatically reposition when needed to prevent overlapping.
  - **Fit mode upscaling:** Choose whether **Fit** mode upscales small images to fill the window.

---

## Utilities: Compare Folders & Find Photo

### How do I compare folders?
- Click **Compare Folders** in the sidebar. Add one or more **Source** and **Destination** folders, then click **Compare**. Use **Swap** to reverse the comparison or **History** to reload a recent folder pair.
- **Comparison direction:** TagShelf starts with files in **Destination** and looks for matching filenames in **Source**. Files found only in Source aren't listed. Use **Swap** to check the other direction.
- Results are organized into tabs:
  - **Differences:** Files with different embedded tags or ratings. Compare them side by side and copy individual files or sync all in either direction.
  - **Multiple Matches:** Review cases where a destination filename matches multiple source files.
  - **Missing in Source:** Destination files not found in Source. Copy, move, rename, or recycle them. Use **Find** to search additional folders for visual matches.
  - **Found Elsewhere:** Visually matched missing photos, grouped by whether their tags and ratings differ.
  - **Same:** Matching files with identical tags and ratings.
- **OneDrive online-only files** are skipped without downloading. Comparison metadata is cached locally to speed up repeat runs.

### How do I find visually matching photos? (Find Photo)
- Click **Find Photo** in the sidebar. Add one or more target photos with **Add photos…**, choose search folders with **Add folder…**, then click **Find**.
- TagShelf uses perceptual image hashing to find matches — even if photos were renamed, moved, or resized. Results are cached locally for faster repeat searches.
- Results show similarity, ratings, dimensions, file size, path, and embedded tags. Click a thumbnail to open the file, or use **Show in Explorer** and **Properties**.
- OneDrive online-only files are skipped without downloading, with a warning showing how many were skipped.

---

## Settings & session state

### How does session restore work on startup?
- Enable **Remember last session on startup** in **Settings → Startup & Browsing** to restore your last active/excluded folders, tags, rating filter, grouping, and sort order when reopening TagShelf (falls back cleanly to **All Media** if a saved folder or tag no longer exists).
- TagShelf also registers with **Windows Application Restart** — if Windows' *"Automatically save my restartable apps and restart them when I sign back in"* setting is enabled, Windows automatically reopens TagShelf after an OS restart and resumes your last session.
- Turn **Remember last session on startup** off to always start fresh on **All Media**.

### How do I control subfolder browsing?
- Toggle **Include subfolders when browsing folders** in **Settings → Startup & Browsing** to choose whether clicking a folder in the sidebar shows only direct files or includes nested subfolders.

### How do I configure tagging, viewer, and file behavior?
- **Files & Metadata:** Choose **Metadata storage** (`Embedded in file`, `XMP sidecar (.xmp)`, or `Embedded + Sidecar`), toggle **Preserve original Date Modified** (keeps original file timestamps intact when writing tags/ratings), and toggle **Watch folders for external file changes** (auto-syncs changes made outside TagShelf, including external `.xmp` sidecar edits).
- **Media Viewer:** Configure double-click action, **Viewer toolbar style** (`Unified pill` vs. `Split pills`), **Viewer toolbar position** (5 positions), and Fit mode scaling for small images.
- **Troubleshooting & Diagnostics:** Enable **Verbose diagnostic logging**, open the logs folder, export privacy-scrubbed diagnostic logs, or report a bug on GitHub. You can also press `F12` anytime to toggle a draggable live performance overlay showing CPU %, RAM, Managed Heap/GC, GPU VRAM, and thumbnail cache stats (with a manual **GC** button).

### Are my sidebar and pane sizes saved automatically?
- Yes — drag the vertical splitters between panes, resize the Tags/Folders panels (or toggle **Fit** / **Fixed** sizing), and collapse or expand sidebar sections. All layout adjustments are saved automatically across sessions.

---

## Fix common issues

### Newly added or externally edited files aren't showing up
- On startup, TagShelf automatically checks only the folders that changed since your last session on local Windows drives (and scans normally on network or removable drives).
- Click the **Rescan** (`↻`) button at the right end of the toolbar anytime to force a full scan and refresh thumbnails.
- Make sure **Watch folders for external file changes** is enabled in **Settings → Files & Metadata** for automatic live syncing.

### A file has a warning badge (⚠️) or appears under "File issues"
- TagShelf detects three common issues that prevent Windows Explorer or WIC from reading/writing tags cleanly:
  - **Fragmented MP4 (DASH/fMP4):** Windows Explorer cannot read or edit tags on fragmented MP4s. If `ffmpeg.exe` and `ffprobe.exe` are on your `PATH`, TagShelf can losslessly remux them to standard MP4s (`-c copy -movflags +faststart`), verify the repaired output before replacing the original, and preserve existing XMP tags and ratings.
  - **Wrong extension (WebM/Matroska saved as `.mp4`/`.m4v`/`.mov`, etc.):** TagShelf inspects the container and renames the file to the matching extension (`.webm` or `.mkv`).
  - **Malformed multi-root JPEG XMP:** TagShelf automatically merges and repairs the XMP packet when saving tags, or you can repair it directly.
- Click the warning badge on a tile (or right-click selected flagged files → **Fix file issue…**) to repair them.
- To check an existing library for issues without a full rescan, open **Settings → Library** and click **Scan for file issues**.

### A file has a cloud icon in the top-left corner
- That badge indicates a **OneDrive online-only** placeholder file.
- TagShelf indexes it without forcing a download during scans. Writing tags or ratings to an online-only file will cause Windows/OneDrive to download the file so metadata can be embedded.

### Tags written to PNG / WebP / HEIC don't appear in Windows File Explorer
- Windows File Explorer only displays embedded tags natively for formats whose Windows Property Handler supports `System.Keywords` (such as `.jpg`, `.tiff`, and `.mp4`).
- For formats like `.png`, `.webp`, `.heic`, and `.avif`, TagShelf writes standard embedded XMP (`dc:subject` / `xmp:Rating`) directly into the file so your tags stay portable across XMP-aware apps and tools.

### Clicking a file in a large selection or empty space
- Click any empty area in the center grid to deselect all files.
- To open selected files in their default Windows apps from the Details pane, click **Default App** (TagShelf prompts before opening more than 5 files at once and caps bulk external launch at 15 files).
