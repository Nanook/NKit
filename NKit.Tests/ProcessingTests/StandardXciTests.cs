using Nanook.NKit;
using Nanook.NKit.Nintendo.Switch;
using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Xunit;

namespace NKit.Tests.Processing
{
    public sealed class StandardXciTests : IDisposable
    {
        private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("nkit-xci-");
        public void Dispose() => _temp.Delete(true);

        [Theory]
        [InlineData(0xfa, 1)]
        [InlineData(0xf8, 2)]
        [InlineData(0xf0, 4)]
        [InlineData(0xe0, 8)]
        [InlineData(0xe1, 16)]
        [InlineData(0xe2, 32)]
        public void PhysicalCapacityExcludesThePrefix(byte code, int capacityUnits)
        {
            Assert.Equal(0x3b800000L * capacityUnits, StandardXci.Capacity(code));
            Assert.Throws<InvalidDataException>(() => StandardXci.Capacity(0));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("Cards/")]
        public void DiscoverSplitAsOneForwardOnlyImage(string folder)
        {
            byte[] initial = new byte[512];
            initial[0] = 15;
            byte[] body = new byte[0x11000];
            body[0] = 47;
            body[^1] = 59;
            string path;
            if (folder == null)
            {
                path = Path.Combine(_temp.FullName, "Example.xci");
                File.WriteAllBytes(path, body);
                File.WriteAllBytes(Path.Combine(_temp.FullName, "Example (Initial Area).bin"), initial);
            }
            else
            {
                path = Path.Combine(_temp.FullName, "Archive.zip");
                using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
                using (var file = zip.CreateEntry(folder + "Example.xci").Open())
                    file.Write(body);
                using (var file = zip.CreateEntry(folder + "Example (Initial Area).bin").Open())
                    file.Write(initial);
            }

            var source = Assert.Single(SourceFiles.Scan([path], false, true, true, null, null));
            Assert.Equal(SourceImageType.Xci, source.ImageType);
            Assert.Equal(SystemType.Switch, source.SystemType);
            Assert.False(source.IsSplitImage);
            Assert.Equal(2, source.ImageFiles.Length);
            Assert.False(source.Delete());
            using var input = source.OpenFileStream();
            Assert.Equal(body.Length + 4096, input.Length);
            byte[] actual = new byte[input.Length];
            input.ReadExactly(actual);
            Assert.Equal(initial, actual[..512]);
            Assert.Equal(new byte[3584], actual[512..4096]);
            Assert.Equal(body, actual[4096..]);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(511)]
        [InlineData(513)]
        [InlineData(4096)]
        public void RejectsWrongCompanionSize(int size)
        {
            string path = Path.Combine(_temp.FullName, "Example.xci");
            File.WriteAllBytes(path, new byte[0x11000]);
            File.WriteAllBytes(Path.Combine(_temp.FullName, "Example (Initial Area).bin"), new byte[size]);
            var source = Assert.Single(SourceFiles.Scan([path], false, true, true, null, null));
            Assert.Throws<InvalidDataException>(() => source.OpenFileStream());
        }

        [Fact]
        public void CannotBorrowInitialDataFromAnotherFolderOrTitle()
        {
            var dir = _temp.CreateSubdirectory("Body");
            byte[] body = new byte[0x11000];
            "HEAD"u8.CopyTo(body.AsSpan(0x100));
            File.WriteAllBytes(Path.Combine(dir.FullName, "Example.xci"), body);
            File.WriteAllBytes(Path.Combine(dir.FullName, "Other (Initial Area).bin"), new byte[512]);
            File.WriteAllBytes(Path.Combine(_temp.FullName, "Example (Initial Area).bin"), new byte[512]);
            var source = Assert.Single(SourceFiles.Scan([_temp.FullName], true, true, true, null, null));
            Assert.Single(source.ImageFiles);
            using var stream = source.OpenFileStream();
            Assert.Contains("missing matching", Assert.Throws<InvalidDataException>(() => new StandardXci(stream, "Example")).Message);
        }

        private static byte[] Table()
        {
            byte[] table = new byte[512];
            using var writer = new BinaryWriter(new MemoryStream(table));
            writer.Write("HFS0"u8);
            writer.Write(2);
            writer.Write(512 - 16 - 128);
            writer.Write(0);
            for (int i = 0; i < 2; i++)
            {
                writer.Write(i * 512L);
                writer.Write(512L);
                writer.Write(i * 7);
                writer.Write(512);
                writer.Write(0L);
                writer.Write(new byte[32]);
            }
            writer.Write(Encoding.ASCII.GetBytes("update\0secure\0"));
            return table;
        }

        [Fact]
        public void HfsOffsetsAreRelativeToTheEndOfTheTable()
        {
            var entries = XciVerifier.ParseTable(Table(), 0x10200, 0x10600);
            Assert.Equal("update", entries[0].Name);
            Assert.Equal(0x10400, entries[1].Offset);
            Assert.Equal("secure", entries[1].Name);
            Assert.Throws<InvalidDataException>(() => XciVerifier.ParseTable(Table(), 0x10200, 0x105ff));
        }

        [Theory]
        [InlineData(0)]   // magic
        [InlineData(4)]   // entry count
        [InlineData(8)]   // string table length
        [InlineData(12)]  // reserved
        [InlineData(16)]  // alignment
        [InlineData(31)]  // invalid extent
        [InlineData(32)]  // string offset
        [InlineData(36)]  // hash longer than the file
        [InlineData(40)]  // reserved
        [InlineData(81)]  // overlap
        [InlineData(144)] // unsafe name
        [InlineData(511)] // nonzero padding
        public void RejectsInvalidHfsTable(int offset)
        {
            byte[] table = Table();
            if (offset == 144)
                table[offset] = (byte)'/';
            else
                table[offset] ^= (byte)(offset == 81 ? 2 : 1);
            Assert.Throws<InvalidDataException>(() => XciVerifier.ParseTable(table, 0x10200, 0x10600));
        }

        // All synthetic headers must fail, even with correct hashes and geometry.
        [Theory]
        [InlineData(0x1100, "HEAD")]
        [InlineData(0x110e, "unsupported")]
        [InlineData(0x1010, "signature")]
        [InlineData(0x1160, "SHA-256")]
        [InlineData(0x1110, "package ID")]
        [InlineData(0x200, "reserved")]
        [InlineData(0x1200, "reserved")]
        [InlineData(0x8000, "certificate")]
        [InlineData(-1, "trimmed")]
        [InlineData(-2, "signature")]
        public void RejectsModifiedOrUnsignedCard(int change, string reason)
        {
            byte[] header = new byte[0x10200];
            "HEAD"u8.CopyTo(header.AsSpan(0x1100));
            header.AsSpan(0x1108, 4).Fill(0xff);
            header[0x110d] = 0xf0;
            BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(0x1130), 0xf000);
            BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(0x1138), 512);
            Table().CopyTo(header, 0x10000);
            SHA256.HashData(header.AsSpan(0x10000)).CopyTo(header, 0x1140);
            SHA256.HashData(header.AsSpan(0, 512)).CopyTo(header, 0x1160);
            header.AsSpan(0x8000, 0x8000).Fill(0xff);
            if (change >= 0)
                header[change] ^= 1;
            long size = 0xee001000L - (change == -1 ? 512 : 0);
            Assert.Contains(reason, Assert.Throws<InvalidDataException>(() => StandardXci.ValidatePrefix(header, size)).Message);
        }

        private static NKitTaskResults Run(TaskType task, string input, string output, string format = null)
        {
            var presets = new SystemPresetSettings { Task = task, V = Verify.N, Arc = true, Out = output, Convert = format };
            presets.In.Add(input);
            var settings = new AppSettings(presets);
            using var log = settings.GetLog((_, _) => { });
            var source = SourceFiles.Scan(settings.In, settings.R, settings.Arc, true, log, null).Single();
            return new NKitProcessor(settings, source, (_, _) => { }).Process(CancellationToken.None);
        }

        [Fact]
        [Trait("Area", "Full")]
        public void RealSplitRoundTripAndMandatoryVerification()
        {
            string source = Environment.GetEnvironmentVariable("NKIT_TEST_SPLIT_XCI");
            Assert.SkipWhen(string.IsNullOrEmpty(source), "Set NKIT_TEST_SPLIT_XCI to the XCI of a split pair.");
            string initial = Path.Combine(Path.GetDirectoryName(source), Path.GetFileNameWithoutExtension(source) + " (Initial Area).bin");
            string output = Path.Combine(_temp.FullName, "full");
            var converted = Run(TaskType.Convert, source, output);
            Assert.True(string.IsNullOrEmpty(converted.ErrorMsg), converted.ErrorMsg);
            string full = Assert.Single(Directory.GetFiles(output, "*.xci"));
            using (var stream = File.OpenRead(full))
            {
                byte[] prefix = new byte[4096];
                stream.ReadExactly(prefix);
                Assert.Equal(File.ReadAllBytes(initial), prefix[..512]);
                Assert.Equal(new byte[3584], prefix[512..]);
                using var body = File.OpenRead(source);
                Assert.Equal(SHA256.HashData(body), SHA256.HashData(stream));
            }

            foreach (string format in new[] { "nsp", "nsz", "cdn" })
            {
                string refused = _temp.CreateSubdirectory(format).FullName;
                Assert.Contains("gamecards can only", Run(TaskType.Convert, full, refused, format).ErrorMsg);
                Assert.Empty(Directory.GetFiles(refused, "*", SearchOption.AllDirectories));
            }

            string split = Path.Combine(_temp.FullName, "split");
            var extracted = Run(TaskType.Extract, full, split);
            Assert.True(string.IsNullOrEmpty(extracted.ErrorMsg), extracted.ErrorMsg);
            foreach (string file in new[] { source, initial })
            {
                string restored = Assert.Single(Directory.GetFiles(split, Path.GetFileName(file), SearchOption.AllDirectories));
                using var before = File.OpenRead(file);
                using var after = File.OpenRead(restored);
                Assert.Equal(SHA256.HashData(before), SHA256.HashData(after));
            }

            using (var change = File.OpenWrite(full))
            {
                change.Position = change.Length - 1;
                change.WriteByte(0);
            }
            string broken = _temp.CreateSubdirectory("rejected").FullName;
            Assert.Contains("padding", Run(TaskType.Convert, full, broken, "xci").ErrorMsg);
            Assert.Empty(Directory.GetFiles(broken, "*", SearchOption.AllDirectories));
        }
    }
}
