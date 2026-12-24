using Nanook.NKit;
using Nanook.NKit.Container;
using System;
using System.IO;
using Xunit;

namespace NKit.Tests.Containers
{
    /// <summary>
    /// Tests for <see cref="CdiAsIso"/>: extension gate, footer validation,
    /// and (when real test files are present) full open + read of baldies.cdi.
    /// </summary>
    [Trait("Area", "Engine")]
    [Trait("Group", "CdContainers")]
    public class CdiAsIsoTests
    {
        // Path to the real test file (Atari Jaguar CD, 2 sessions).
        private const string _CdiFile =
            @"E:\nkitbad\Atari Jaguar CD__cdi-format\Atari Jaguar CD\baldies\baldies.cdi";

        // ── Detection ────────────────────────────────────────────────────────────

        [Fact]
        public void Create_CdiExtension_ReturnsInstance()
        {
            byte[] id = new byte[1024 * 1024];
            Assert.NotNull(CdiAsIso.Create(id, "game.cdi"));
            Assert.NotNull(CdiAsIso.Create(id, "game.CDI"));
        }

        [Fact]
        public void Create_NonCdiExtension_ReturnsNull()
        {
            byte[] id = new byte[1024 * 1024];
            Assert.Null(CdiAsIso.Create(id, "game.iso"));
            Assert.Null(CdiAsIso.Create(id, "game.img"));
            Assert.Null(CdiAsIso.Create(id, "game.ccd"));
            Assert.Null(CdiAsIso.Create(id, null));
        }

        // ── Footer validation (synthetic) ─────────────────────────────────────────

        [Fact]
        public void Construct_InvalidFooterSize_Throws()
        {
            // A file of 100 bytes with footerSize=200 (> fileSize) should fail.
            byte[] data = new byte[100];
            data[96] = 200; data[97] = 0; data[98] = 0; data[99] = 0; // LE uint32 = 200
            using (MemoryStream ms = new MemoryStream(data))
            {
                IAsIso iso = CdiAsIso.Create(new byte[1024 * 1024], "game.cdi");
                Assert.Throws<HandledException>(() => iso.Construct(ms, true));
            }
        }

        // ── Real-file integration (skipped when test file absent) ─────────────────

        [Fact]
        public void RealFile_Baldies_DetectsAndOpens()
        {
            if (!File.Exists(_CdiFile))
                return;

            byte[] header = new byte[1024 * 1024];
            using (FileStream fs = File.OpenRead(_CdiFile))
                fs.Read(header, 0, header.Length);

            IAsIso iso = CdiAsIso.Create(header, _CdiFile);
            Assert.NotNull(iso);

            using (FileStream fs = File.OpenRead(_CdiFile))
                iso.Construct(fs, true);

            Assert.Equal(ContainerType.Cdi, iso.Format);
            Assert.True(iso.Size > 0, "CDI logical size should be > 0");
            Assert.True(iso.Size < (long)360000 * 2048, "CDI size should be < 80-min disc capacity");

            string summary = iso.FormatSummary;
            Assert.Contains("2", summary); // 2 sessions
        }

        [Fact]
        public void RealFile_Baldies_WorksThroughBufferStream()
        {
            // Mimics the production path: SourceFile.OpenFileStream() wraps the source in a
            // BufferStream before passing it to Construct().  Verifies that Seek(-4, SeekOrigin.End)
            // and Length both work through BufferStream, not just through raw FileStream.
            if (!File.Exists(_CdiFile))
                return;

            FileStream fs = File.OpenRead(_CdiFile);
            try
            {
                // Wrap in BufferStream exactly as SourceFile.OpenFileStream() does for local files.
                BufferStream bs = new BufferStream(fs);

                IAsIso iso = CdiAsIso.Create(new byte[1024 * 1024], _CdiFile);
                iso.Construct(bs, true);

                Assert.Equal(ContainerType.Cdi, iso.Format);
                Assert.True(iso.Size > 0);

                // Read first logical sector through the BufferStream-backed container.
                byte[] buf = new byte[2048];
                iso.Position = 0;
                int read = iso.Read(buf, 0, 2048);
                Assert.Equal(2048, read);
            }
            finally
            {
                try { fs.Dispose(); } catch { }
            }
        }

        [Fact]
        public void RealFile_Baldies_ReadFirstSector()
        {
            if (!File.Exists(_CdiFile))
                return;

            // Keep the stream open across both Construct and Read; CdiAsIso holds a reference.
            FileStream fs = File.OpenRead(_CdiFile);
            try
            {
                IAsIso iso = CdiAsIso.Create(new byte[1024 * 1024], _CdiFile);
                iso.Construct(fs, true);

                byte[] buf = new byte[2048];
                iso.Position = 0;
                int read = iso.Read(buf, 0, 2048);

                // We just verify the read succeeds without throwing.
                Assert.Equal(2048, read);
            }
            finally
            {
                try { fs.Dispose(); } catch { }
            }
        }

        [Fact]
        public void RealFile_Baldies_FooterSize()
        {
            if (!File.Exists(_CdiFile))
                return;

            // Independently verify the footer size embedded in the last 4 bytes.
            byte[] last4 = new byte[4];
            using (FileStream fs = File.OpenRead(_CdiFile))
            {
                fs.Seek(-4, SeekOrigin.End);
                fs.Read(last4, 0, 4);
            }
            uint footerSize = (uint)(last4[0] | (last4[1] << 8) | (last4[2] << 16) | (last4[3] << 24));

            // Handover document confirms footer = 3,197 bytes.
            Assert.Equal(3197u, footerSize);
        }
    }
}