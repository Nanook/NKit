using Nanook.NKit;
using Nanook.NKit.Chd;
using Nanook.NKit.Container;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Xunit;


namespace NKit.Tests.Engine.ImageReading
{
    /// <summary>
    /// Integration tests for the full sidecar-ZIP pipeline:
    ///   ConvertIsoChdStep path: NKitHeader + SidecarZip → CHD metadata chain entry
    ///   ChdAsIso path:          metadata chain entry → StoredIndexData / StoredSidecarFiles
    ///
    /// All tests run entirely in-memory — no external disc images, no temp files.
    /// Fast-gate: Area=Engine.
    /// </summary>
    [Trait("Area", "Engine")]
    [Trait("Group", "Chd")]
    public class SidecarZipChdIntegrationTests
    {
        // FourCC for the NKIT metadata entry (same as ConvertIsoChdStep._TagNkit)
        private const uint _NkitTag = 0x4E4B4954u; // "NKIT"

        // ── Helpers ───────────────────────────────────────────────────────────────

        /// <summary>
        /// Builds a minimal in-memory CHD V5 with one COMPRESSION_NONE hunk and
        /// a NKIT metadata chain entry that embeds <paramref name="nkitBytes"/>.
        /// Returns the seekable MemoryStream positioned at offset 0.
        /// </summary>
        private static MemoryStream buildMinimalChd(byte[] nkitBytes, byte[] imageData = null)
        {
            const int hunkSize = 4096;
            imageData = imageData ?? new byte[hunkSize]; // one hunk of zeros

            MemoryStream ms = new MemoryStream();

            ChdWriter writer = new ChdWriter(
                output:      ms,
                imageSize:   imageData.Length,
                hunkBytes:   hunkSize,
                unitBytes:   512,
                codecNames:  new[] { "none" },   // COMPRESSION_NONE — fastest for tests
                level:       0,
                parallelism: 1);

            writer.WriteData(imageData, 0, imageData.Length);

            // Add the NKIT metadata chain entry (flag=0 → not in SHA-1 chain, same as production)
            writer.AddMetadataEntry(_NkitTag, 0, nkitBytes);

            writer.Complete();
            writer.Dispose();

            ms.Seek(0, SeekOrigin.Begin);
            return ms;
        }

        /// <summary>
        /// Builds a NKit V2 header with the given sidecar ZIP as the IndexFile block.
        /// Stores the ZIP raw (no outer compression: compressedLen == uncompressedLen).
        /// </summary>
        private static byte[] buildNkitHeaderWithSidecar(byte[] zipBytes, uint crc = 0xDEADC0DE)
        {
            NKitHeader hdr = new NKitHeader(
                version:      2,
                hasSize:      false,
                hasCrc32:     true,
                hasMd5:       false,
                hasSha1:      false,
                hasXxhash64:  false,
                keyType:      HeaderKeyType.None,
                keyLen:       0,
                isEncrypted:  false,
                hasExtraData: false,
                hasIndexFile: true);

            hdr.Checksums                = new Checksums { Crc = crc };
            hdr.IndexFileName            = SidecarZip.ZipFileName;   // "sidecar.zip"
            hdr.IndexFileUncompressedLen = zipBytes.Length;
            hdr.IndexFileData            = zipBytes; // stored raw; ChdAsIso.decompressIndexBytes handles both cases
            return hdr.ToArray();
        }

        /// <summary>Opens a MemoryStream CHD via ChdAsIso and returns the container.</summary>
        private static ChdAsIso openChd(MemoryStream chdStream)
        {
            byte[] magic = new byte[Math.Min(1024, (int)chdStream.Length)];
            chdStream.Read(magic, 0, magic.Length);
            chdStream.Seek(0, SeekOrigin.Begin);

            IAsIso iso = ChdAsIso.Create(magic, "test.chd", canUseCustomChkSum: false);
            if (iso == null)
                return null;

            iso.Construct(chdStream, allowSeek: true);
            return iso as ChdAsIso;
        }

        // ── Tests ─────────────────────────────────────────────────────────────────

        [Fact]
        public void ChdWithEmbeddedCue_StoredIndexData_MatchesOriginal()
        {
            byte[] cueBytes = Encoding.UTF8.GetBytes(
                "FILE \"disc.bin\" BINARY\r\n  TRACK 01 MODE1/2352\r\n    INDEX 01 00:00:00\r\n");
            byte[] zip     = SidecarZip.Build(new List<SidecarEntry> { new SidecarEntry("disc.cue", cueBytes) });
            byte[] nkit    = buildNkitHeaderWithSidecar(zip);

            using (MemoryStream chdMs = buildMinimalChd(nkit))
            {
                ChdAsIso chd = openChd(chdMs);
                Assert.NotNull(chd);

                Assert.NotNull(chd.StoredIndexData);
                Assert.Equal(cueBytes, chd.StoredIndexData);
                Assert.Equal("disc.cue", chd.StoredIndexFileName);
            }
        }

        [Fact]
        public void ChdWithEmbeddedGdi_StoredIndexData_MatchesOriginal()
        {
            byte[] gdiBytes = Encoding.UTF8.GetBytes(
                "3\r\n1 0 4 2352 track01.bin 0\r\n2 150 0 2352 track02.raw 0\r\n3 45000 4 2352 track03.bin 0\r\n");
            byte[] zip  = SidecarZip.Build(new List<SidecarEntry> { new SidecarEntry("disc.gdi", gdiBytes) });
            byte[] nkit = buildNkitHeaderWithSidecar(zip, crc: 0x11223344);

            using (MemoryStream chdMs = buildMinimalChd(nkit))
            {
                ChdAsIso chd = openChd(chdMs);
                Assert.NotNull(chd);

                Assert.NotNull(chd.StoredIndexData);
                Assert.Equal(gdiBytes, chd.StoredIndexData);
                Assert.Equal("disc.gdi", chd.StoredIndexFileName);
            }
        }

        [Fact]
        public void ChdWithEmbeddedCue_StoredSidecarFiles_ContainsAllEntries()
        {
            byte[] cueBytes = Encoding.UTF8.GetBytes("FILE \"disc.bin\" BINARY\r\n");
            byte[] sbiBytes = new byte[] { 0x53, 0x42, 0x49, 0x00, 0x01 };

            byte[] zip = SidecarZip.Build(new List<SidecarEntry>
            {
                new SidecarEntry("disc.cue", cueBytes),
                new SidecarEntry("disc.sbi", sbiBytes)
            });
            byte[] nkit = buildNkitHeaderWithSidecar(zip);

            using (MemoryStream chdMs = buildMinimalChd(nkit))
            {
                ChdAsIso chd = openChd(chdMs);
                Assert.NotNull(chd);

                Assert.NotNull(chd.StoredSidecarFiles);
                Assert.Equal(2, chd.StoredSidecarFiles.Count);

                // Primary index is the .cue
                Assert.Equal("disc.cue", chd.StoredIndexFileName);
                Assert.Equal(cueBytes, chd.StoredIndexData);

                // SBI is also preserved
                SidecarEntry sbi = null;
                foreach (SidecarEntry e in chd.StoredSidecarFiles)
                {
                    if (e.Path == "disc.sbi")
                        sbi = e;
                }
                Assert.NotNull(sbi);
                Assert.Equal(sbiBytes, sbi.Data);
            }
        }

        [Fact]
        public void ChdWithNoNkitEntry_StoredIndexData_IsNull()
        {
            // A CHD with no NKIT metadata entry at all — StoredIndexData stays null.
            byte[] imageData = new byte[4096];
            MemoryStream ms = new MemoryStream();

            ChdWriter writer = new ChdWriter(ms, imageData.Length, 4096, 512,
                new[] { "none" }, 0, 1);
            writer.WriteData(imageData, 0, imageData.Length);
            writer.Complete();
            writer.Dispose();
            ms.Seek(0, SeekOrigin.Begin);

            ChdAsIso chd = openChd(ms);
            Assert.NotNull(chd);
            Assert.Null(chd.StoredIndexData);
            Assert.Null(chd.StoredSidecarFiles);
        }

        [Fact]
        public void ChdWithEmbeddedCue_NKitHeader_ChecksumsPreserved()
        {
            const uint expectedCrc = 0xABCDEF99;
            byte[] cueBytes = Encoding.UTF8.GetBytes("FILE \"a.bin\" BINARY\r\n");
            byte[] zip  = SidecarZip.Build(new List<SidecarEntry> { new SidecarEntry("a.cue", cueBytes) });
            byte[] nkit = buildNkitHeaderWithSidecar(zip, crc: expectedCrc);

            using (MemoryStream chdMs = buildMinimalChd(nkit))
            {
                ChdAsIso chd = openChd(chdMs);
                Assert.NotNull(chd);

                // NKit header checksums should be readable from the metadata chain entry
                Assert.NotNull(chd.NKitHeader);
                Assert.True(chd.NKitHeader.HasCrc32);
                Assert.Equal(expectedCrc, chd.NKitHeader.Checksums.Crc);
            }
        }

        [Fact]
        public void ChdWithEmbeddedCue_LegacySingleFileFormat_BackwardCompat()
        {
            // Legacy: IndexFileName = "disc.cue" (not "sidecar.zip") + raw CUE bytes
            // ChdAsIso should still populate StoredIndexData via the backward-compat path.
            byte[] cueBytes = Encoding.UTF8.GetBytes("FILE \"disc.bin\" BINARY\r\n  TRACK 01 MODE1/2352\r\n");

            NKitHeader hdr = new NKitHeader(
                version: 2, hasSize: false, hasCrc32: true, hasMd5: false,
                hasSha1: false, hasXxhash64: false, keyType: HeaderKeyType.None,
                keyLen: 0, isEncrypted: false, hasExtraData: false, hasIndexFile: true);

            hdr.Checksums                = new Checksums { Crc = 0x12345678 };
            hdr.IndexFileName            = "disc.cue";           // legacy single-file name
            hdr.IndexFileUncompressedLen = cueBytes.Length;
            hdr.IndexFileData            = cueBytes;             // raw, no ZIP wrapping
            byte[] nkit = hdr.ToArray();

            using (MemoryStream chdMs = buildMinimalChd(nkit))
            {
                ChdAsIso chd = openChd(chdMs);
                Assert.NotNull(chd);

                // Legacy path: StoredIndexData = raw CUE, StoredSidecarFiles = 1-entry list
                Assert.NotNull(chd.StoredIndexData);
                Assert.Equal(cueBytes, chd.StoredIndexData);
                Assert.Equal("disc.cue", chd.StoredIndexFileName);

                Assert.NotNull(chd.StoredSidecarFiles);
                Assert.Single(chd.StoredSidecarFiles);
                Assert.Equal("disc.cue", chd.StoredSidecarFiles[0].Path);
                Assert.Equal(cueBytes, chd.StoredSidecarFiles[0].Data);
            }
        }
    }
}
