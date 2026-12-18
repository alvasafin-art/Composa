# Releasing Composa

Cutting a release is drafting it on GitHub. The version is derived from the tag by MinVer, so no version number is edited in a file, and the workflow builds and attaches every artifact.

## Steps

1. Move the `## [Unreleased]` entries in `CHANGELOG.md` under a new `## [x.y.z]` heading with today's date, and leave a fresh empty `## [Unreleased]` above it. Add a matching `<release>` entry at the top of the `<releases>` block in `packaging/composa.metainfo.xml`, which is the version history Linux software centres show. Commit both on a branch and merge it.
2. On GitHub, go to Releases and draft a new release. Create a new tag in the form `vX.Y.Z` (for example `v0.2.0`) targeting `main`, and paste in the changelog section for this version. **Save it as a draft; do not publish yet.**
3. Run the **Release** workflow manually, giving it that tag as `draft_tag`. It builds every artifact and attaches them to the draft.
4. Check the draft against `sha256sums.txt`. For x86-64 and arm64, expect an AppImage, a `.deb`, an `.rpm` and a tarball for Linux, plus one Studio installer and one Studio portable ZIP for Windows. Verify the Windows update assets listed below. The build tests startup from the final Windows x64 portable archive.
5. Publish the draft. GitHub creates the tag at that moment, so nothing is ever pushed from a terminal. A tag containing `-` (for example `v0.3.0-beta.1`) is marked as a pre-release.

Publishing first and letting the workflow fill the release in afterwards also works, and is one step shorter. The reason the draft comes first is the few minutes in between: a published release with no downloads on it is worse than no release, because the update check points people at whatever the latest release is.

GitHub replaces `~` in asset filenames with `.`. The release workflow normalizes download filenames before calculating checksums, so Debian packages retain the correct `~` version internally while `sha256sums.txt` names the actual downloadable files. Verify checksum filenames against the draft's asset list, not just the build directory.

### Why the draft needs its tag passed in

GitHub does not create a git tag until a release is published, so while it is still a draft there is no tag for MinVer to read and the artifacts would come out as `0.0.0-alpha.0.N`. Passing `draft_tag` sets MinVer's own version override for that build, so the artifacts carry the version the release is about to have. Publishing the draft then creates that same tag on the same commit, and the two agree.

## Versioning

The Windows Studio updater uses Velopack 1.2.161. Build from the staged Windows publish tree with
`scripts/package/studio-update.ps1 -Tree <tree> -Output <empty-folder> -Version <version> -Rid win-x64 -PreviousPackage <previous-full.nupkg>`.
The first release for an architecture omits PreviousPackage. Subsequent releases must supply the previous published full package for that channel. Attach the setup, portable zip, full and delta packages, and `releases.<rid>.json` to the same release. Keep published packages immutable. Packaging records installed file hashes and package metadata in the portable ZIP and the release feed. If the package cache is missing, the client verifies the installed files and builds its baseline locally. After an upgrade, the feed for the currently installed version supplies the recipe when the portable ZIP's recipe is older.

Link the Studio `Setup.exe` and `Portable.zip` downloads by architecture in the release notes. The intermediate Windows ZIP is used as the input to Velopack. The feed and packages are read by the updater and the next release build.

Composa follows [Semantic Versioning](https://semver.org/spec/v2.0.0.html): breaking is major, a feature is minor, a fix is patch. Pre-release suffixes sort alphabetically, so use `-alpha`, `-beta` and then `-preview` as the last stage before a stable release.

MinVer derives the version from the nearest tag. A commit that is not tagged builds as a pre-release of the next patch, so a development build reports something like `0.2.1-alpha.0.7` and is never mistaken for a release.

## Verifying a build locally

```bash
scripts/publish.sh
```

That produces a self-contained build under `dist/`. The package scripts stage the matching native MediaPipe library and license. For a development build with native object selection, run `bash scripts/models/fetch-mediapipe.sh <rid>` before building, using `win-x64`, `win-arm64`, `linux-x64`, or `linux-arm64`. To confirm what version a build thinks it is, open About in the Help menu.

## If the release workflow fails

The release stays published with whatever artifacts it managed to attach, which is worse than no release at all, because the update check will start pointing people at it. Either delete the release and its tag and start again, or fix the workflow and re-run the failed jobs so the missing artifacts are attached.
