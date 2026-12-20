> Before submitting, please read [CONTRIBUTING.md](https://github.com/bikram-agarwal/TagShelf/blob/main/docs/CONTRIBUTING.md).

## Target branch

This repository keeps `main` plus at most one active feature branch at a time.

- If a feature branch other than `main` exists, target it.
- Target `main` only when it is the only branch.

## What this changes

<!-- Describe what changed and why it is needed. Link any related issue(s). -->

## Testing

<!-- How did you verify it? (unit tests, local MSIX / Lite run, screenshots/recordings for UI changes) -->

## Checklist

- [ ] I have read and agree to [CONTRIBUTING.md](https://github.com/bikram-agarwal/TagShelf/blob/main/docs/CONTRIBUTING.md) (including the project governance section).
- [ ] Only touched code was formatted (no unrelated reformatting).
- [ ] `dotnet test .\tests\TagShelf.Core.Tests\TagShelf.Core.Tests.csproj -p:Platform=x64 -c Debug` passes locally.
- [ ] `dotnet build .\src\TagShelf.App\TagShelf.App.csproj -p:Platform=x64 -c Debug` builds cleanly.
- [ ] File and metadata writes remain non-destructive (no unintended data loss or OneDrive cloud-placeholder downloads).
