## NKit v3.2.5

### Fixed

- **CUE+BIN ISO9660 - path table in later section** - Discs where the path table spans multiple BIN sections (e.g. PalmOS) reported `FFFFFFFFFFFFFFFF` directory sizes, causing all files to be misread. NKit now pre-registers the root directory before the path table section is encountered so the FST cursor is seeded correctly
- **CUE+BIN ISO9660 - multi-area raw sector framing** - Multi-area CUE+BIN images (e.g. CDTV discs combining a data track with audio tracks) stored and reconstructed data from the wrong disc offset. The BufferStream cursor is now explicitly reset at each area boundary, so every section reads from the correct physical position regardless of how much look-ahead the previous section consumed
- **NKDS - duplicate image verify** - When an image was detected as a duplicate and rolled back (already in the DataStore), the verify step reported VerifyFailed even though the CRC was correct. The verify step is now correctly wired for the duplicate-rollback path; `ImageAlreadyExists` behaviour in the UI is unchanged
- **Exit code 0 for missing input** - `nkit <task> --in nonexistent.iso` and `nkds add nonexistent.zip` both returned exit 0 when no matching files were found; both now return exit 1

All binaries are self-contained AOT-compiled native executables. No .NET runtime required.

For documentation and setup instructions, see the [Wiki](https://github.com/Nanook/NKit/wiki).
For recent changes and known issues, see [Current Status](https://github.com/Nanook/NKit/wiki/Current-Status).
