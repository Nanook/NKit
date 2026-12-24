using Nanook.NKit;
using Xunit;

namespace NKit.Tests.Containers
{
    /// <summary>
    /// Unit tests for <see cref="CdSector"/> helpers.
    /// Verifies payload offsets and sizes for every IndexTrackType variant,
    /// including Mode2Raw XA form detection from the sub-header byte at offset 22.
    /// </summary>
    [Trait("Area", "Engine")]
    [Trait("Group", "CdContainers")]
    public class CdSectorTests
    {
        // ── PayloadOffset ─────────────────────────────────────────────────────────

        [Fact]
        public void PayloadOffset_Mode1Cooked_IsZero()
        {
            Assert.Equal(0, CdSector.PayloadOffset(IndexTrackType.Mode1));
        }

        [Fact]
        public void PayloadOffset_Mode1Raw_Is16()
        {
            // 12 sync + 3 address + 1 mode byte
            Assert.Equal(16, CdSector.PayloadOffset(IndexTrackType.Mode1Raw));
        }

        [Fact]
        public void PayloadOffset_Mode2Form1Cooked_IsZero()
        {
            Assert.Equal(0, CdSector.PayloadOffset(IndexTrackType.Mode2Form1));
        }

        [Fact]
        public void PayloadOffset_Mode2Cooked2336_Is8()
        {
            // 8-byte XA sub-header prefix on cooked 2336-byte sectors
            Assert.Equal(8, CdSector.PayloadOffset(IndexTrackType.Mode2));
            Assert.Equal(8, CdSector.PayloadOffset(IndexTrackType.Mode2FormMix));
        }

        [Fact]
        public void PayloadOffset_Mode2Raw_Is24()
        {
            // 16-byte raw header + 8-byte XA sub-header
            Assert.Equal(24, CdSector.PayloadOffset(IndexTrackType.Mode2Raw));
            Assert.Equal(24, CdSector.PayloadOffset(IndexTrackType.Mode2Form2));
        }

        [Fact]
        public void PayloadOffset_Audio_IsZero()
        {
            // Raw PCM: NKit presents first 2048 bytes from offset 0
            Assert.Equal(0, CdSector.PayloadOffset(IndexTrackType.Audio));
        }

        // ── PayloadSize ───────────────────────────────────────────────────────────

        [Fact]
        public void PayloadSize_Mode1_Is2048()
        {
            Assert.Equal(2048, CdSector.PayloadSize(IndexTrackType.Mode1, null));
        }

        [Fact]
        public void PayloadSize_Mode1Raw_Is2048()
        {
            Assert.Equal(2048, CdSector.PayloadSize(IndexTrackType.Mode1Raw, null));
        }

        [Fact]
        public void PayloadSize_Mode2Form1_Is2048()
        {
            Assert.Equal(2048, CdSector.PayloadSize(IndexTrackType.Mode2Form1, null));
        }

        [Fact]
        public void PayloadSize_Mode2Form2_Is2324()
        {
            Assert.Equal(2324, CdSector.PayloadSize(IndexTrackType.Mode2Form2, null));
        }

        [Fact]
        public void PayloadSize_Audio_Is2352()
        {
            // Audio sectors present the full 2352-byte raw PCM block, matching CUE/CHD behaviour.
            Assert.Equal(2352, CdSector.PayloadSize(IndexTrackType.Audio, null));
        }

        [Fact]
        public void PayloadSize_Mode2Raw_Form1_Is2048()
        {
            // Bit 5 of byte 22 = 0 → Form1
            byte[] raw = new byte[2352];
            raw[22] = 0x00; // form = 0
            Assert.Equal(2048, CdSector.PayloadSize(IndexTrackType.Mode2Raw, raw));
        }

        [Fact]
        public void PayloadSize_Mode2Raw_Form2_Is2324()
        {
            // Bit 5 of byte 22 = 1 → Form2
            byte[] raw = new byte[2352];
            raw[22] = 0x20; // bit 5 set → form = 1
            Assert.Equal(2324, CdSector.PayloadSize(IndexTrackType.Mode2Raw, raw));
        }

        [Fact]
        public void PayloadSize_Mode2Raw_NullRaw_Defaults2048()
        {
            Assert.Equal(2048, CdSector.PayloadSize(IndexTrackType.Mode2Raw, null));
        }

        // ── DetectXaForm ──────────────────────────────────────────────────────────

        [Fact]
        public void DetectXaForm_Form1_ReturnsZero()
        {
            byte[] raw = new byte[2352];
            raw[22] = 0x00;
            Assert.Equal(0, CdSector.DetectXaForm(raw));
        }

        [Fact]
        public void DetectXaForm_Form2_ReturnsOne()
        {
            byte[] raw = new byte[2352];
            raw[22] = 0x20; // bit 5 set
            Assert.Equal(1, CdSector.DetectXaForm(raw));
        }

        [Fact]
        public void DetectXaForm_NullBuffer_ReturnsZero()
        {
            Assert.Equal(0, CdSector.DetectXaForm(null));
        }

        // ── MapToTrackType ────────────────────────────────────────────────────────

        [Fact]
        public void MapToTrackType_2048_Mode1_IsMode1()
        {
            Assert.Equal(IndexTrackType.Mode1, CdSector.MapToTrackType(2048, 1));
        }

        [Fact]
        public void MapToTrackType_2048_Mode2_IsMode2Form1()
        {
            Assert.Equal(IndexTrackType.Mode2Form1, CdSector.MapToTrackType(2048, 2));
        }

        [Fact]
        public void MapToTrackType_2336_IsMode2()
        {
            Assert.Equal(IndexTrackType.Mode2, CdSector.MapToTrackType(2336, 2));
        }

        [Fact]
        public void MapToTrackType_2352_Audio_IsAudio()
        {
            Assert.Equal(IndexTrackType.Audio, CdSector.MapToTrackType(2352, 0));
        }

        [Fact]
        public void MapToTrackType_2352_Mode1_IsMode1Raw()
        {
            Assert.Equal(IndexTrackType.Mode1Raw, CdSector.MapToTrackType(2352, 1));
        }

        [Fact]
        public void MapToTrackType_2352_Mode2_IsMode2Raw()
        {
            Assert.Equal(IndexTrackType.Mode2Raw, CdSector.MapToTrackType(2352, 2));
        }
    }
}