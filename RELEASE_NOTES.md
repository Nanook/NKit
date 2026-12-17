## NKit v3.2.4

### Fixed
- **UI - startup crash on Windows** - Tray icon asset URI used a hardcoded assembly name that did not match the actual output name; URI is now derived from the assembly at runtime
- **UI - blank window title in taskbar** - The taskbar button for NKit.UI and NKDS.UI showed no title; fixed via a `WindowDrawnDecorations` title style
- **NKDS add hang at ~49%** - `BinaryTransaction.CommitAsync` blocked indefinitely on shard flush; commit path is now fully async with cancellation token threading and a 60-second watchdog on dispose
- **WiiU CDN images - missing extension** - `.cdn` files were stored with no extension, making them unrecognisable in the DataStore after a dedupe round-trip
- **PSP Go / Dreamcast UDF crash** - UDF discs containing a descriptor with `TagId=0` (None) caused a `NullReferenceException` in `FstIsoUdf.processFileSet`
- **WiiU CDN export routing** - Exporting a CDN image failed with "Task: [Convert] not supported for [WiiU:TmdApp] => [cdn]"; `SourceProfile` now maps the `cdn` format token to the existing `ConvertWiiUAppTmdStep`
- **Storage Analysis - negative saved space** - Lossless ISO9660 sets displayed a negative "Saved Space" value due to BlockPadding overhead; replaced with an amber "Block Overhead" label and fixed bar chart proportions
- **UI - Windows Update restart crash** - Closing the main window during an OS-initiated shutdown threw `InvalidOperationException: Application is already shutting down`; `TryShutdown` is now wrapped in a try-catch in the `Closing` handler
- **NKDS UI - Create Set dialog crash on Linux** - `MinHeight = Height` in the `Opened` event threw when `Height` was `NaN` on Linux, aborting the create flow silently
- **NKDS UI - tray icon crash on Linux exit** - Avalonia's `DBusTrayIconImpl` crashes on exit on Linux; tray icon is now Windows-only
- **NKDS UI - Create Set folder path truncated on Linux** - Path was silently truncated at 260 characters (Windows MAX_PATH); limit raised to 4096
- **NKDS UI - hash columns not monospace** - CRC32 and XxHash64 columns now use a monospace font
- **NKDS UI - mount error contrast** - Mount error message was difficult to read; background contrast increased
- **NKDS UI - elapsed timer overflow** - Timer display wrapped at 24 hours during long batch runs

### Changed
- **Avalonia upgraded to 12.2.1** - Both UIs updated; includes X11 software rendering on Linux to prevent post-dialog window freezes

### Performance
- **Forward-only file I/O cache pressure** - `FileOptions.SequentialScan` applied to source image reads, shard writes, and output writes; reduces peak Windows file cache growth during large batch runs

All binaries are self-contained AOT-compiled native executables. No .NET runtime required.

For documentation and setup instructions, see the [Wiki](https://github.com/Nanook/NKit/wiki).
For recent changes and known issues, see [Current Status](https://github.com/Nanook/NKit/wiki/Current-Status).

---

## NKit v3.2.3 ⚠️ Yanked

> Both UIs fail to start on Windows due to a tray icon asset URI bug. Use v3.2.4.

---

## NKit v3.2.2

### Bug Fixes

- **GC NKit ISO read corruption** - Some discs decoded incorrectly when the relocated-DOL path fired against a junk-encoded FST file at the same compact-source position, corrupting the entire decoded layout. `emitRelocatedDol` now checks the FST file list first; `RegisterRelocatedDol` is skipped for NKit-decoded sources
- **Pipeline hang on slow or network-backed storage** - `async Task.Run` pipeline stages blocked thread-pool threads when DataStore held a concurrent lock, stalling until the lock released. All stages now use dedicated `LongRunning` threads with `BlockingCollection<T>` queues, eliminating the deadlock
- **Pipeline hang - GC compaction inlining** - Background GC compaction could inline the pipeline's final continuation on a GC worker thread, preventing `completed.CompleteAdding()` from firing. A `Task.Yield()` before `FinalizeAsync` ensures the notification runs on a real thread-pool thread
- **NKDS add hang before verify** - `BlockWriter.InsertBlockWithCompression` had no `CancellationToken` on its semaphore wait, blocking indefinitely if all compression slots were occupied when cancellation was requested
- **Linux system install - config and persistence** - Config directory writability guard was missing; settings changes were not persisted correctly; CSD title was not updating after save
- **macOS NKDS bundle** - Bundle named `NkdsUi.app` instead of `NKDS.app`; `nkds-ui.yaml` missing from macOS packages; zip folder layer incorrect
- **CHD damaged hunk crash** - NKit no longer crashes on CHD files containing a damaged or unreadable hunk
- **RVZ conversion thread leak** - `CircularSequenceQueue` threads were never disposed, causing ~17 leaked threads per image in batch processing
- **NKDS CD sector typing - Mode 1 areas** - Sectors in Mode 1 tracks with a coincidental `0x02` mode byte were misclassified as Mode 2, causing 8 bytes per sector to return as zeros on export
- **NKDS Wii formatter null dereference** - Latent null dereference in the Other-area item selection predicate; no current input triggered it but scan-file reconstruction would crash
- **NKDS expand - CSO-stored images** - PS2 DVD ISOs stored as CSO could not be exported; routing now also matches `cso`, `cso2`, and `zso`
- **NKDS expand - non-standard CUE+BIN** - Discs with hidden data beyond the last declared CUE track crashed on export with `IndexOutOfRangeException`; extra data is now preserved losslessly
- **NKDS exit codes** - `nkds add` and `nkds export` returned exit 0 on `VerifyFailed`; error detection now matches `nkds verify` behaviour
- **NKDS stats - image count always zero** - `nkds stats`/`nkds sets` always showed `Images: 0` and `Total Size: 0 B`; display-only defect, all image records were intact

All binaries are self-contained AOT-compiled native executables. No .NET runtime required.

For documentation and setup instructions, see the [Wiki](https://github.com/Nanook/NKit/wiki).
For recent changes and known issues, see [Current Status](https://github.com/Nanook/NKit/wiki/Current-Status).
