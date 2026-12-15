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
