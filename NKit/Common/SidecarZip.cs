using SharpCompress.Archives;
using SharpCompress.Archives.Zip;
using SharpCompress.Common;
using SharpCompress.Writers.Zip;
using System;
using System.Collections.Generic;
using System.IO;

namespace Nanook.NKit
{
    /// <summary>
    /// Builds and reads in-memory ZIP archives for NKit sidecar files
    /// (CUE, GDI, SBI, M3U, etc.). Supports arbitrary folder structure.
    ///
    /// All operations are fully in-memory — no temp files are created.
    /// ZIP creation uses <c>GrindCore.SharpCompress</c> (<see cref="WriterFactory"/>
    /// / <see cref="ZipWriterOptions"/>); ZIP reading uses
    /// <see cref="ZipArchive.OpenArchive(Stream, SharpCompress.Readers.ReaderOptions)"/>.
    ///
    /// Outer compression of the resulting ZIP bytes for storage in the NKit
    /// header slot is the caller's responsibility (use GrindCore DeflateBlock,
    /// the same path as other NKit compressed blobs in <c>ChdAsIso</c>).
    ///
    /// When the NKit header carries a sidecar archive its <c>IndexFileName</c>
    /// is set to <see cref="ZipFileName"/> ("sidecar.zip").  Readers detect
    /// this sentinel and call <see cref="Read"/> after decompressing the blob.
    /// Files created before this change carry the raw index filename (e.g.
    /// "game.cue"); the backward-compat read path skips the ZIP step.
    /// </summary>
    internal static class SidecarZip
    {
        /// <summary>
        /// Value stored in the NKit header <c>IndexFileName</c> field to signal
        /// that the data is a ZIP bundle rather than a single raw index file.
        /// </summary>
        internal const string ZipFileName = "sidecar.zip";

        // Deterministic timestamp written into every ZIP entry so that identical
        // inputs produce identical output bytes.
        private static readonly DateTime _EntryTimestamp = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        // ── Build ─────────────────────────────────────────────────────────────────

        /// <summary>
        /// Creates an in-memory ZIP archive from <paramref name="entries"/> using
        /// GrindCore.SharpCompress with Deflate compression.
        /// Entry timestamps are fixed (2000-01-01 UTC) for deterministic output.
        /// </summary>
        /// <param name="entries">Files to include; paths are relative within the ZIP.</param>
        /// <returns>Raw ZIP bytes ready for outer compression and NKit header storage.</returns>
        internal static byte[] Build(IEnumerable<SidecarEntry> entries)
        {
            using (MemoryStream ms = new MemoryStream())
            {
                // ZipArchive.CreateArchive() → AddEntry (sync) → SaveTo (sync) is the reliable
                // path.  The streaming async IAsyncWriter / IWriter approach in SharpCompress 0.50.x
                // does not flush the central directory when disposed synchronously.
                using (IWritableArchive<ZipWriterOptions> archive = ZipArchive.CreateArchive())
                {
                    foreach (SidecarEntry e in entries)
                    {
                        if (e == null || string.IsNullOrEmpty(e.Path) || e.Data == null)
                            continue;

                        // closeStream=true: the per-entry MemoryStream is disposed after AddEntry
                        archive.AddEntry(
                            e.Path,
                            new MemoryStream(e.Data, writable: false),
                            closeStream: true,
                            size: e.Data.Length,
                            modified: _EntryTimestamp);
                    }

                    archive.SaveTo(ms, new ZipWriterOptions(CompressionType.Deflate));
                }

                return ms.ToArray();
            }
        }

        // ── Read ──────────────────────────────────────────────────────────────────

        /// <summary>
        /// Extracts all entries from an in-memory ZIP archive using GrindCore.SharpCompress.
        /// Returns an empty list when <paramref name="zipBytes"/> is null, too small,
        /// or cannot be parsed as a valid ZIP.
        /// </summary>
        /// <param name="zipBytes">Raw (uncompressed) ZIP bytes.</param>
        internal static List<SidecarEntry> Read(byte[] zipBytes)
        {
            List<SidecarEntry> result = new List<SidecarEntry>();
            if (!IsZip(zipBytes))
                return result;

            try
            {
                using (MemoryStream ms = new MemoryStream(zipBytes, writable: false))
                using (IWritableArchive<ZipWriterOptions> archive = ZipArchive.OpenArchive(ms, null))
                {
                    foreach (IArchiveEntry entry in archive.Entries)
                    {
                        // Skip directory entries (key ends with separator, or size is 0 and no data)
                        if (entry.IsDirectory || string.IsNullOrEmpty(entry.Key))
                            continue;

                        byte[] data;
                        using (Stream s = entry.OpenEntryStream())
                        using (MemoryStream buf = new MemoryStream())
                        {
                            s.CopyTo(buf);
                            data = buf.ToArray();
                        }
                        result.Add(new SidecarEntry(entry.Key, data));
                    }
                }
            }
            catch { }

            return result;
        }

        // ── Helpers ───────────────────────────────────────────────────────────────

        /// <summary>
        /// Returns <c>true</c> when <paramref name="data"/> starts with the ZIP
        /// local-file-header magic bytes (PK\x03\x04).
        /// </summary>
        internal static bool IsZip(byte[] data)
        {
            return data != null && data.Length >= 4
                && data[0] == 0x50 && data[1] == 0x4B
                && data[2] == 0x03 && data[3] == 0x04;
        }

        /// <summary>
        /// Finds the primary index entry (the first .cue, .gdi, or .toc file) within
        /// the list of extracted <paramref name="entries"/>, or <c>null</c> if none.
        /// </summary>
        internal static SidecarEntry FindPrimaryIndex(IList<SidecarEntry> entries)
        {
            if (entries == null || entries.Count == 0)
                return null;

            foreach (SidecarEntry e in entries)
            {
                string lower = e.Path.ToLowerInvariant();
                if (lower.EndsWith(".cue") || lower.EndsWith(".gdi") || lower.EndsWith(".toc"))
                    return e;
            }
            return null;
        }
    }

    // ── Entry ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// A single file entry in a sidecar ZIP archive.
    /// <see cref="Path"/> is a forward-slash-separated path relative to the ZIP root,
    /// e.g. "disc.gdi" or "sub/notes.txt".
    /// </summary>
    internal sealed class SidecarEntry
    {
        internal string Path { get; }
        internal byte[] Data { get; }

        internal SidecarEntry(string path, byte[] data)
        {
            this.Path = path;
            this.Data = data ?? Array.Empty<byte>();
        }
    }
}
