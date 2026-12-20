# Contributing to TagShelf

Thanks for your interest in TagShelf. Before opening an issue or pull request, please read the guidelines and governance expectations below so we're on the same page from the start.

For user documentation, setup details, shortcuts, and troubleshooting, see the [User Guide](/docs/HELP.md).

---

## Ways to contribute

### Reporting bugs
1. Search existing issues first to make sure the problem hasn't already been reported.
2. Confirm you are on the latest TagShelf release and check the [User Guide](/docs/HELP.md) for expected behavior.
3. Open a new issue using the **Bug Report** template and fill in every required field (including device and Windows OS version).
4. **Attach TagShelf diagnostic logs:** Open TagShelf → **Settings → Troubleshooting & Diagnostics → Report a Bug…** → click **Save Diagnostic Log…**, then attach that `.txt` file to the issue. If TagShelf crashes before opening, grab the log from `%LocalAppData%\TagShelf\diagnostics` (or `<PortableFolder>\Data\diagnostics`). Bug reports without logs will be closed without further notice.

### Requesting features
- Search existing issues first, then open a new issue using the **Feature Request** template.
- For large features or architectural changes, open an issue first to align on the design before investing significant implementation effort.

---

## Target branch & pull requests

TagShelf keeps `main` plus **at most one active feature branch** at a time:

- If a feature branch other than `main` exists, **branch off it and target it** in your PR.
- Target `main` **only** when it is the only branch in the repository.

General PR guidelines:
- Fork the repository and create a focused branch for each change (avoid bundling unrelated changes into one PR).
- Fill out the [PR template](/.github/pull_request_template.md) clearly explaining **what changed**, **why**, and **how you tested it**.
- Include screenshots or screen recordings for UI changes when helpful.

---

## Development setup

### Prerequisites
- **OS:** Windows 11 (`x64`)
- **.NET SDK:** `.NET 11` (targeting `net11.0-windows10.0.26100.0`, C# latest with nullable reference types enabled via [`Directory.Build.props`](/Directory.Build.props))
- **UI stack:** WinUI 3 / Windows App SDK

### Solution layout
- [`src/TagShelf.App/`](/src/TagShelf.App/) — WinUI 3 desktop application
- [`src/TagShelf.Core/`](/src/TagShelf.Core/) — Core indexing, metadata (Windows Property System / XMP), SQLite cache, compare, and visual finder logic
- [`src/TagShelf.Launcher/`](/src/TagShelf.Launcher/) — App launcher helper
- [`src/TagShelf.ShellExtension/`](/src/TagShelf.ShellExtension/) — Windows File Explorer context-menu shell extension
- [`tests/TagShelf.Core.Tests/`](/tests/TagShelf.Core.Tests/) — Core unit tests
- [`tests/TagShelf.Ui.Smoke/`](/tests/TagShelf.Ui.Smoke/) — UI smoke tests

### Building & running locally

```powershell
# Run core unit tests
dotnet test .\tests\TagShelf.Core.Tests\TagShelf.Core.Tests.csproj -p:Platform=x64 -c Debug

# Build the app
dotnet build .\src\TagShelf.App\TagShelf.App.csproj -p:Platform=x64 -c Debug

# Build, register side-by-side local MSIX, and launch
.\run.ps1

# Build release packages (msix, setup, portable, lite, or all)
.\scripts\build-release.ps1 -Target all
```

---

## Code conventions

- **Metadata & file safety first:** TagShelf writes directly to user media files and `.xmp` sidecars. Keep file I/O defensive, preserve Date Modified when configured, preserve Undo/Redo semantics, and never accidentally trigger OneDrive cloud-only placeholder downloads during scans.
- **No proprietary database lock-in:** Keep the local SQLite database strictly a rebuildable cache — user tags and ratings must always round-trip from the files themselves (or `.xmp` sidecars).
- **Respect Windows 11 / WinUI 3 idioms:** Follow native WinUI 3 styling, themes (`System / Light / Dark`), backdrops (`Mica / Mica Alt / Acrylic`), and responsive 3-pane layout behavior.
- **Keep diffs clean and focused:** Format only the code you touch — avoid reformatting unrelated files or blocks.
- **Keep distribution modes working:** TagShelf ships as MSIX (Microsoft Store), Setup installer (`%LocalAppData%\TagShelf`), Portable zip (`.\Data\`), and Lite zip (`.\Data\`). Avoid assumptions that only work in one packaging mode.

---

## Before submitting a PR

Run these checks locally and make sure everything passes:

```powershell
# Core unit tests
dotnet test .\tests\TagShelf.Core.Tests\TagShelf.Core.Tests.csproj -p:Platform=x64 -c Debug

# Build the desktop app (x64)
dotnet build .\src\TagShelf.App\TagShelf.App.csproj -p:Platform=x64 -c Debug
```

- Add or update unit tests in [`tests/TagShelf.Core.Tests/`](/tests/TagShelf.Core.Tests/) for bug fixes and new behavior where practical.
- If you changed packaging, shell integration, or startup paths, verify with `.\run.ps1` (MSIX) and/or `.\scripts\build-release.ps1 -Target lite`.

---

## Project governance & maintainer authority

TagShelf is a personally maintained project. Contributions are welcome and appreciated, but the project's direction, development, and final decisions remain under the maintainer's authority.

By participating in this repository, including opening issues or submitting pull requests, you acknowledge and agree to the following:

- **Maintainer authority:** The maintainer retains sole and final decision-making authority over the project's direction, features, design, UX, architecture, implementation, and maintenance. Contributions do not grant ownership, co-maintainer status, or special decision-making privileges.
- **Contributor recognition:** Contributors whose pull requests are accepted and merged will be generally credited by their GitHub username in the relevant release notes or changelog. Recognition for feature suggestions, discussions, reviews, and unmerged PRs is at the maintainer's discretion, except where attribution is required by applicable license terms.
- **Independent implementations:** Proposing a feature or submitting a PR does not grant exclusive rights over the underlying idea, functionality, or design direction. The maintainer may decline a proposed implementation and independently develop the same or similar functionality using a different approach. This does not constitute acceptance of the rejected PR or automatically entitle the proposer to implementation credit, compensation, or approval rights. Any use of contributor-authored code remains subject to applicable copyright and licensing obligations.
- **Voluntary contributions:** Contributions are voluntary and unpaid. Submitting an issue, pull request, or other contribution does not create an entitlement to compensation or reimbursement.
- **Contribution acceptance:** Submitting a PR, addressing review feedback, or implementing requested changes does not guarantee acceptance. The maintainer may decline or close contributions based on project direction, scope, design, implementation, maintenance costs, or other priorities.
- **Ongoing maintenance of merged contributions:** Review approval and acceptance do not constitute permanent design or architectural commitments. The maintainer may subsequently modify, refactor, redesign, replace, or remove any merged contribution without requiring the original contributor's approval. Contributors cannot demand the removal or reversal of merged contributions due to later disagreements, subject to applicable licensing obligations.
- **Constructive collaboration:** Technical discussions, alternative proposals, and respectful disagreements are welcome. Contributors are expected to respect final maintainer decisions. Hostile behavior, personal accusations, and repeated demands to revisit settled decisions are not acceptable.
- **Discuss significant changes first:** Before investing significant effort in new features, redesigns, or architectural changes, contributors are encouraged to open an issue and discuss the proposal. Prior discussion does not guarantee acceptance or prevent future changes.
