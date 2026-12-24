using Nanook.NKit;
using System;
using System.Collections.Generic;
using System.Text;
using Xunit;


namespace NKit.Tests.Engine.ImageReading
{
    /// <summary>
    /// Unit tests for <see cref="SidecarZip"/> and the <see cref="NKitHeader"/> IndexFile
    /// round-trip when storing CUE/GDI sidecar bundles inside NKit CHD files.
    ///
    /// All tests run fully in-memory — no disc images or temp files are needed.
    /// Fast-gate: Area=Engine, no Area=Full trait.
    /// </summary>
    [Trait("Area", "Engine")]
    [Trait("Group", "Chd")]
    public class SidecarZipTests
    {
        // ── SidecarZip.Build / Read round-trip ───────────────────────────────────

        [Fact]
        public void Build_SingleCueEntry_RoundTripPreservesContent()
        {
            byte[] cueBytes = Encoding.UTF8.GetBytes(
                "FILE \"game.bin\" BINARY\r\n  TRACK 01 MODE1/2352\r\n    INDEX 01 00:00:00\r\n");
            List<SidecarEntry> entries = new List<SidecarEntry>
            {
                new SidecarEntry("game.cue", cueBytes)
            };

            byte[] zip = SidecarZip.Build(entries);
            List<SidecarEntry> result = SidecarZip.Read(zip);

            Assert.Single(result);
            Assert.Equal("game.cue", result[0].Path);
            Assert.Equal(cueBytes, result[0].Data);
        }

        [Fact]
        public void Build_SingleGdiEntry_RoundTripPreservesContent()
        {
            byte[] gdiBytes = Encoding.UTF8.GetBytes(
                "3\r\n1 0 4 2352 track01.bin 0\r\n2 150 0 2352 track02.raw 0\r\n3 45000 4 2352 track03.bin 0\r\n");
            List<SidecarEntry> entries = new List<SidecarEntry>
            {
                new SidecarEntry("disc.gdi", gdiBytes)
            };

            byte[] zip = SidecarZip.Build(entries);
            List<SidecarEntry> result = SidecarZip.Read(zip);

            Assert.Single(result);
            Assert.Equal("disc.gdi", result[0].Path);
            Assert.Equal(gdiBytes, result[0].Data);
        }

        [Fact]
        public void Build_MultipleEntries_AllPreservedInOrder()
        {
            byte[] cueBytes = Encoding.UTF8.GetBytes("FILE \"game.bin\" BINARY\r\n  TRACK 01 MODE1/2352\r\n");
            byte[] sbiBytes = new byte[] { 0x53, 0x42, 0x49, 0x00, 0x01, 0x00 }; // SBI magic
            byte[] m3uBytes = Encoding.UTF8.GetBytes("game.cue\r\n");

            List<SidecarEntry> entries = new List<SidecarEntry>
            {
                new SidecarEntry("game.cue", cueBytes),
                new SidecarEntry("game.sbi", sbiBytes),
                new SidecarEntry("playlist.m3u", m3uBytes)
            };

            byte[] zip = SidecarZip.Build(entries);
            List<SidecarEntry> result = SidecarZip.Read(zip);

            Assert.Equal(3, result.Count);
            Assert.Equal("game.cue",     result[0].Path);
            Assert.Equal("game.sbi",     result[1].Path);
            Assert.Equal("playlist.m3u", result[2].Path);
            Assert.Equal(cueBytes, result[0].Data);
            Assert.Equal(sbiBytes, result[1].Data);
            Assert.Equal(m3uBytes, result[2].Data);
        }

        [Fact]
        public void Build_FolderStructure_PathsPreserved()
        {
            byte[] dataA = Encoding.UTF8.GetBytes("TRACK 01 MODE1/2352");
            byte[] dataB = Encoding.UTF8.GetBytes("notes");

            List<SidecarEntry> entries = new List<SidecarEntry>
            {
                new SidecarEntry("disc/game.cue", dataA),
                new SidecarEntry("disc/meta/notes.txt", dataB)
            };

            byte[] zip = SidecarZip.Build(entries);
            List<SidecarEntry> result = SidecarZip.Read(zip);

            Assert.Equal(2, result.Count);
            Assert.Equal("disc/game.cue",       result[0].Path);
            Assert.Equal("disc/meta/notes.txt",  result[1].Path);
            Assert.Equal(dataA, result[0].Data);
            Assert.Equal(dataB, result[1].Data);
        }

        [Fact]
        public void Build_EmptyEntryList_ProducesValidEmptyZip()
        {
            byte[] zip = SidecarZip.Build(new List<SidecarEntry>());
            // An empty ZIP has no local file headers so IsZip() (which checks PK\x03\x04) returns
            // false — that is by design.  Verify only that Read() succeeds and returns no entries.
            List<SidecarEntry> result = SidecarZip.Read(zip);
            Assert.Empty(result);
        }

        [Fact]
        public void Build_SameInputTwice_ProducesDeterministicOutput()
        {
            byte[] cueBytes = Encoding.UTF8.GetBytes("FILE \"a.bin\" BINARY\r\n  TRACK 01 MODE1/2352\r\n");
            List<SidecarEntry> entries = new List<SidecarEntry> { new SidecarEntry("a.cue", cueBytes) };

            byte[] zip1 = SidecarZip.Build(entries);
            byte[] zip2 = SidecarZip.Build(entries);

            Assert.Equal(zip1, zip2);
        }

        [Fact]
        public void Build_LargeTextEntry_RoundTripPreservesAllBytes()
        {
            // A large CUE-like blob — exercises compression path rather than Store fallback
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < 500; i++)
                sb.AppendLine($"FILE \"track{i:D3}.bin\" BINARY");
            byte[] bigBytes = Encoding.UTF8.GetBytes(sb.ToString());

            byte[] zip = SidecarZip.Build(new List<SidecarEntry> { new SidecarEntry("big.cue", bigBytes) });
            List<SidecarEntry> result = SidecarZip.Read(zip);

            Assert.Single(result);
            Assert.Equal(bigBytes, result[0].Data);
        }

        // ── SidecarZip.IsZip ─────────────────────────────────────────────────────

        [Fact]
        public void IsZip_ValidZipBytes_ReturnsTrue()
        {
            byte[] zip = SidecarZip.Build(new List<SidecarEntry> { new SidecarEntry("x.cue", new byte[] { 1 }) });
            Assert.True(SidecarZip.IsZip(zip));
        }

        [Fact]
        public void IsZip_NullOrShortBytes_ReturnsFalse()
        {
            Assert.False(SidecarZip.IsZip(null));
            Assert.False(SidecarZip.IsZip(Array.Empty<byte>()));
            Assert.False(SidecarZip.IsZip(new byte[] { 0x50, 0x4B }));
        }

        [Fact]
        public void IsZip_PlainTextBytes_ReturnsFalse()
        {
            Assert.False(SidecarZip.IsZip(Encoding.UTF8.GetBytes("FILE \"a.bin\" BINARY\r\n")));
        }

        // ── SidecarZip.FindPrimaryIndex ───────────────────────────────────────────

        [Fact]
        public void FindPrimaryIndex_CueEntry_ReturnsCueEntry()
        {
            List<SidecarEntry> entries = new List<SidecarEntry>
            {
                new SidecarEntry("game.cue", new byte[] { 1 }),
                new SidecarEntry("notes.txt", new byte[] { 2 })
            };
            SidecarEntry primary = SidecarZip.FindPrimaryIndex(entries);
            Assert.NotNull(primary);
            Assert.Equal("game.cue", primary.Path);
        }

        [Fact]
        public void FindPrimaryIndex_GdiEntry_ReturnsGdiEntry()
        {
            List<SidecarEntry> entries = new List<SidecarEntry>
            {
                new SidecarEntry("disc.gdi", new byte[] { 1 }),
                new SidecarEntry("readme.txt", new byte[] { 2 })
            };
            SidecarEntry primary = SidecarZip.FindPrimaryIndex(entries);
            Assert.NotNull(primary);
            Assert.Equal("disc.gdi", primary.Path);
        }

        [Fact]
        public void FindPrimaryIndex_TocEntry_ReturnsTocEntry()
        {
            List<SidecarEntry> entries = new List<SidecarEntry>
            {
                new SidecarEntry("disc.toc", new byte[] { 1 })
            };
            Assert.Equal("disc.toc", SidecarZip.FindPrimaryIndex(entries)?.Path);
        }

        [Fact]
        public void FindPrimaryIndex_CueTakesPriorityOverGdi_WhenCueFirst()
        {
            // First .cue/.gdi in list order wins
            List<SidecarEntry> entries = new List<SidecarEntry>
            {
                new SidecarEntry("game.cue", new byte[] { 1 }),
                new SidecarEntry("disc.gdi", new byte[] { 2 })
            };
            Assert.Equal("game.cue", SidecarZip.FindPrimaryIndex(entries)?.Path);
        }

        [Fact]
        public void FindPrimaryIndex_NoPrimaryExtension_ReturnsNull()
        {
            List<SidecarEntry> entries = new List<SidecarEntry>
            {
                new SidecarEntry("notes.txt", new byte[] { 1 }),
                new SidecarEntry("game.sbi",  new byte[] { 2 })
            };
            Assert.Null(SidecarZip.FindPrimaryIndex(entries));
        }

        [Fact]
        public void FindPrimaryIndex_EmptyList_ReturnsNull()
        {
            Assert.Null(SidecarZip.FindPrimaryIndex(new List<SidecarEntry>()));
            Assert.Null(SidecarZip.FindPrimaryIndex(null));
        }

        [Fact]
        public void FindPrimaryIndex_CaseInsensitive_GdiUppercase()
        {
            List<SidecarEntry> entries = new List<SidecarEntry>
            {
                new SidecarEntry("disc.GDI", new byte[] { 1 })
            };
            Assert.Equal("disc.GDI", SidecarZip.FindPrimaryIndex(entries)?.Path);
        }

        [Fact]
        public void FindPrimaryIndex_PathWithFolder_MatchesByExtension()
        {
            List<SidecarEntry> entries = new List<SidecarEntry>
            {
                new SidecarEntry("sub/folder/disc.gdi", new byte[] { 1 })
            };
            Assert.Equal("sub/folder/disc.gdi", SidecarZip.FindPrimaryIndex(entries)?.Path);
        }

        // ── NKitHeader IndexFile round-trip with sidecar ZIP ─────────────────────

        [Fact]
        public void NKitHeader_IndexFile_SidecarZip_SerialiseDeserialiseRoundTrip()
        {
            // Build a CUE sidecar ZIP
            byte[] cueBytes = Encoding.UTF8.GetBytes(
                "FILE \"disc.bin\" BINARY\r\n  TRACK 01 MODE1/2352\r\n    INDEX 01 00:00:00\r\n");
            byte[] zipBytes = SidecarZip.Build(new List<SidecarEntry>
            {
                new SidecarEntry("disc.cue", cueBytes)
            });

            // Store raw ZIP (uncompressedLen == data.Length → no outer compression, raw fallback)
            NKitHeader hdr = new NKitHeader(
                version: 2,
                hasSize: false,
                hasCrc32: true,
                hasMd5: false,
                hasSha1: false,
                hasXxhash64: false,
                keyType: HeaderKeyType.None,
                keyLen: 0,
                isEncrypted: false,
                hasExtraData: false,
                hasIndexFile: true);

            hdr.Checksums = new Checksums { Crc = 0x12345678 };
            hdr.IndexFileName            = SidecarZip.ZipFileName;   // "sidecar.zip"
            hdr.IndexFileUncompressedLen = zipBytes.Length;
            hdr.IndexFileData            = zipBytes; // raw (uncompressed == stored → no deflate needed)

            // Serialise
            byte[] serialised = hdr.ToArray();

            // Deserialise
            NKitHeader hdr2 = new NKitHeader(serialised, 0);

            Assert.True(hdr2.HasIndexFile);
            Assert.Equal(SidecarZip.ZipFileName, hdr2.IndexFileName);
            Assert.Equal(zipBytes.Length, hdr2.IndexFileUncompressedLen);

            // The ZIP inside the round-tripped header should be readable and contain the entry
            List<SidecarEntry> entries = SidecarZip.Read(hdr2.IndexFileData);
            Assert.Single(entries);
            Assert.Equal("disc.cue", entries[0].Path);
            Assert.Equal(cueBytes, entries[0].Data);
        }

        [Fact]
        public void NKitHeader_IndexFile_GdiSidecarZip_SerialiseDeserialiseRoundTrip()
        {
            byte[] gdiBytes = Encoding.UTF8.GetBytes(
                "3\r\n1 0 4 2352 track01.bin 0\r\n2 150 0 2352 track02.raw 0\r\n3 45000 4 2352 track03.bin 0\r\n");
            byte[] zipBytes = SidecarZip.Build(new List<SidecarEntry>
            {
                new SidecarEntry("disc.gdi", gdiBytes)
            });

            NKitHeader hdr = new NKitHeader(
                version: 2,
                hasSize: false,
                hasCrc32: true,
                hasMd5: false,
                hasSha1: false,
                hasXxhash64: false,
                keyType: HeaderKeyType.None,
                keyLen: 0,
                isEncrypted: false,
                hasExtraData: false,
                hasIndexFile: true);

            hdr.Checksums                = new Checksums { Crc = 0xDEADBEEF };
            hdr.IndexFileName            = SidecarZip.ZipFileName;
            hdr.IndexFileUncompressedLen = zipBytes.Length;
            hdr.IndexFileData            = zipBytes;

            byte[] serialised = hdr.ToArray();
            NKitHeader hdr2   = new NKitHeader(serialised, 0);

            List<SidecarEntry> entries = SidecarZip.Read(hdr2.IndexFileData);
            Assert.Single(entries);

            SidecarEntry primary = SidecarZip.FindPrimaryIndex(entries);
            Assert.NotNull(primary);
            Assert.Equal("disc.gdi", primary.Path);
            Assert.Equal(gdiBytes, primary.Data);
        }

        [Fact]
        public void NKitHeader_IndexFile_MultiFileSidecarZip_AllEntriesPreserved()
        {
            byte[] cueBytes = Encoding.UTF8.GetBytes("FILE \"disc.bin\" BINARY\r\n");
            byte[] sbiBytes = new byte[] { 0x53, 0x42, 0x49, 0x00 };

            byte[] zipBytes = SidecarZip.Build(new List<SidecarEntry>
            {
                new SidecarEntry("disc.cue", cueBytes),
                new SidecarEntry("disc.sbi", sbiBytes)
            });

            NKitHeader hdr = new NKitHeader(
                version: 2,
                hasSize: false,
                hasCrc32: true,
                hasMd5: false,
                hasSha1: false,
                hasXxhash64: false,
                keyType: HeaderKeyType.None,
                keyLen: 0,
                isEncrypted: false,
                hasExtraData: false,
                hasIndexFile: true);

            hdr.Checksums                = new Checksums { Crc = 0xABCDEF01 };
            hdr.IndexFileName            = SidecarZip.ZipFileName;
            hdr.IndexFileUncompressedLen = zipBytes.Length;
            hdr.IndexFileData            = zipBytes;

            byte[] serialised = hdr.ToArray();
            NKitHeader hdr2   = new NKitHeader(serialised, 0);

            List<SidecarEntry> entries = SidecarZip.Read(hdr2.IndexFileData);
            Assert.Equal(2, entries.Count);

            SidecarEntry primary = SidecarZip.FindPrimaryIndex(entries);
            Assert.Equal("disc.cue", primary?.Path);
            Assert.Equal(cueBytes, primary?.Data);
        }

        // ── Backward compatibility: legacy single-file format ────────────────────

        [Fact]
        public void IsZip_LegacyRawCueBytes_ReturnsFalse()
        {
            // Old-format IndexFileData was raw Deflate-compressed CUE/GDI bytes,
            // not a ZIP. After decompression they start with ASCII "FILE" not PK magic.
            byte[] rawCue = Encoding.UTF8.GetBytes("FILE \"disc.bin\" BINARY\r\n  TRACK 01 MODE1/2352\r\n");
            Assert.False(SidecarZip.IsZip(rawCue));
        }

        [Fact]
        public void SidecarZipFileName_IsExpectedSentinel()
        {
            Assert.Equal("sidecar.zip", SidecarZip.ZipFileName);
        }
    }
}
