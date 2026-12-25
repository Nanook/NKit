using Nanook.NKit;
using Xunit;

namespace NKit.Tests.Common
{
    /// <summary>
    /// Regression tests for Scan.Size computation via RecalculateAreaCrcs().
    ///
    /// Bug: Scan.Size was computed as the sum of area sizes only, ignoring the
    /// ImageOffset of the first area. For CUE images where the first section
    /// does not start at offset 0 (e.g. a pure audio disc where INDEX 1 of
    /// track 1 is at frame 33, leaving 77,616 bytes of pre-gap at the start of
    /// the .img file that are not in any declared area), Scan.Size came up short
    /// by exactly that pre-gap amount. This caused image.Size in the DataStore to
    /// be too small, truncating the reconstructed stream so the last N bytes of
    /// the final track were gap-filled with zeros instead of the real audio data.
    ///
    /// Fix: Scan.Size now starts from Areas[0].ImageOffset so the full extent is
    /// covered regardless of where the first area begins.
    /// </summary>
    [Trait("Area", "Unit")]
    public class ScanSizeRegressionTests
    {
        /// <summary>
        /// Standard disc: first area at offset 0 (the common case).
        /// Scan.Size should equal the sum of all area sizes (no change from old behaviour).
        /// </summary>
        [Fact]
        public void ScanSize_FirstAreaAtOffset0_EqualsSumOfAreaSizes()
        {
            Scan scan = new Scan(SystemType.Default, "test");
            addArea(scan, imageOffset: 0L,        size: 100_000L);
            addArea(scan, imageOffset: 100_000L,  size:  50_000L);
            addArea(scan, imageOffset: 150_000L,  size:  30_000L);
            scan.RecalculateAreaCrcs();

            Assert.Equal(180_000L, scan.Size);
        }

        /// <summary>
        /// Disc with pre-gap before first area (e.g. a pure audio CUE where
        /// INDEX 1 of track 1 is at frame 33 = 77,616 bytes into the .img).
        /// Scan.Size must include the leading gap so image.Size in the DataStore
        /// covers the full .img extent — otherwise the last N bytes of the final
        /// track fall past the stream end and get zero-filled on verify.
        ///
        /// Regression for: "rock paintings (usa) (dw0124)" DataStore verify failure.
        /// srcCrc=9A55AF04 vs outCrc=92E71057 — last 77,616 bytes of track 15 were
        /// gap-filled with zeros because DataStoreAsIso.Length = scanSize (428,887,200)
        /// instead of the full .img size (428,964,816).
        /// </summary>
        [Fact]
        public void ScanSize_FirstAreaAtNonZeroOffset_IncludesLeadingGap()
        {
            const long preGapBytes = 33L * 0x930; // 33 frames × 2352 = 77,616 bytes (rock paintings)
            const long track1Size  = 50_000_000L;
            const long track2Size  = 30_000_000L;
            const long track3Size  =  2_705_200L;

            Scan scan = new Scan(SystemType.Default, "test");
            addArea(scan, imageOffset: preGapBytes,                              size: track1Size);
            addArea(scan, imageOffset: preGapBytes + track1Size,                 size: track2Size);
            addArea(scan, imageOffset: preGapBytes + track1Size + track2Size,    size: track3Size);
            scan.RecalculateAreaCrcs();

            long expected = preGapBytes + track1Size + track2Size + track3Size;
            Assert.Equal(expected, scan.Size);
        }

        /// <summary>
        /// Single-area image with leading gap. Scan.Size includes the gap.
        /// </summary>
        [Fact]
        public void ScanSize_SingleAreaWithLeadingGap_IncludesGap()
        {
            const long gapBytes  = 77_616L;
            const long areaSize  = 428_887_200L;

            Scan scan = new Scan(SystemType.Default, "test");
            addArea(scan, imageOffset: gapBytes, size: areaSize);
            scan.RecalculateAreaCrcs();

            Assert.Equal(gapBytes + areaSize, scan.Size);
        }

        // ── Helpers ────────────────────────────────────────────────────────────────

        /// <summary>
        /// Appends a minimal ScanArea (using internal constructor) to scan.Areas.
        /// </summary>
        private static void addArea(Scan scan, long imageOffset, long size)
        {
            ScanArea area = new ScanArea(scan)
            {
                ImageOffset = imageOffset,
                Size = size,
            };
            scan.Areas.Add(area);
        }
    }
}
