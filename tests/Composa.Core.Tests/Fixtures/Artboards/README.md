# Photoshop artboard fixtures

These files were created and saved in Adobe Photoshop 2026 (27.6.0) for the Composa round-trip tests. All artwork is test content.

- `photoshop-type.psd` has a white card and a transparent banner. Both contain separate raster layers and live Arial text.
- `photoshop-offset.psd` has a custom RGB background, a transparent area and a nonzero Photoshop document origin.

Set `COMPOSA_PSD_ARTBOARD_ROUNDTRIP` to an existing directory when running `PsdArtboardTests` to keep the two exported PSDs for inspection in Photoshop.
