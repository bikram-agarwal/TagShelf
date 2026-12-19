## v1.3.0: Explorer integration, Marquee selection & Smarter multi-select

### ✨ New Features

- **Windows File Explorer integration & Temporary View:** Right-click any folder in **Windows File Explorer** and choose **Open in TagShelf**, or right-click photos/videos and choose **Edit with TagShelf**.
  - Files outside your library open in a lightweight temporary window for tagging, rating, and renaming, with one-click **Add to Library**. 
  - Windows 11's top-level context menu is supported in the Store release; GitHub builds offer optional legacy integration in **Settings**.
- **Marquee selection:** Drag across empty gallery space to select multiple thumbnails. Supports auto-scroll, `Shift+Drag` to add, and `Ctrl+Drag` to toggle selection.
- **Multi-folder filtering:** `Ctrl+Click` folders to combine them in one view, or `Alt+Click` to exclude folders and their subfolders.
- **Multi-select Details pane:** View selected filenames with hover previews of thumbnails, ratings, and tags. Start batch renaming from any selected file.
- **Context menus:** Right-click empty gallery space for common actions, or sidebar folders to open, filter, hide, or remove library roots.

### 🛠 Improved Features
- **Sidebar highlights:** Consistent hover, active, and excluded styling across all sidebar sections.
- **Smarter batch rename:** `F2` now starts from the selected file under the cursor or focused in the Details pane.
- **Session persistence:** Selected and excluded folders are now restored alongside tag and rating filters.

---

## v1.2.0: Microsoft Store polish & Shared Data Folder

### ✨ New Features
- **Custom & shared Data folder:** Pick any folder under **Settings → Files & Metadata → Data folder** to store TagShelf's database and cache — move your cache off `C:` or share one library between the Microsoft Store and GitHub builds. Includes a startup safeguard so older versions never overwrite data from a newer format.
- **Windows Jump List quick actions (Microsoft Store):** Launch **Compare Folders**, **Photo Finder**, or **Settings** directly from Start Menu Search or the taskbar right-click menu.
- **In-app Microsoft Store updates:** Check for and install Microsoft Store updates directly from **Settings → About** using Windows' native Store API.

### 🛠 Improved Features
- **Smoother navigation:** Switching between Settings tabs now uses a direction-aware slide transition, and **Changelog** / **Bug report** opens smoothly in-place.

### 🐛 Bug Fixes
- **Microsoft Store taskbar icon** no longer displays a solid square backplate behind the rounded app icon.

---

## v1.1.0: Faster sync and Sidecar

### ✨ New Features
- **XMP sidecar support:** Read existing `.xmp` sidecar files for metadata. Choose how tags and ratings are saved: **Embedded in file** (default), **XMP sidecar (.xmp)**, or **Both**. Paired sidecars automatically stay with their media files on rename and recycle, and external sidecar changes are picked up live and on startup.

### 🛠 Improved Features
- **Much faster startup sync:** TagShelf now detects and rescans only the folders that actually changed while the app was closed — instead of walking your entire library on every launch — and even catches external metadata edits that keep the original modified date and file size.

---

## v1.0.0: Launch of **TagShelf**

Initial public release of **TagShelf** — a tag-first local media organizer for Windows 11.

### Highlights
- **Writes directly to your files:** Tags and star ratings are embedded directly into each file, so they show up natively in Windows File Explorer and stay with your files forever.
- **Fast batch editing & drag-and-drop tagging:** Select multiple photos or videos to add/remove tags, set ratings, or batch-rename files.
- **Advanced filters & tag cleanup:** Spotted a typo or want to standardize inconsistent tags? Combine tags, folder and ratings with include/exclude filters, rename a tag globally across every file in one operation, or remove a stray tag from your entire library.

See the [README](README.md) and [User Guide](docs/HELP.md) for the full feature overview and setup instructions.
