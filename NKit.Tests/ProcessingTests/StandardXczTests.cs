using Nanook.NKit;
using Nanook.NKit.Nintendo.Switch;
using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using Xunit;

namespace NKit.Tests.Processing
{
    public sealed class StandardXczTests : IDisposable
    {
        private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("nkit-xcz-");
        public void Dispose() => _temp.Delete(true);

        [Fact]
        public void CompressionRefusesUnverifiedInputBeforeWriting()
        {
            using var input = new MemoryStream(new byte[512]);
            using var output = new MemoryStream();
            Assert.Throws<InvalidDataException>(() =>
                XczCodec.Compress(input, null, output, new byte[32], null, CancellationToken.None));
            Assert.Equal(0, output.Length);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ReindexPreservesTheHashedSectorAndOriginalNameLength(bool compress)
        {
            byte[] table = new byte[512];
            "HFS0"u8.CopyTo(table);
            table[4] = 1;
            BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(8), 512 - 80);
            BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(36), 512);
            byte[] hash = SHA256.HashData(new byte[512]);
            hash.CopyTo(table, 48);
            "0123456789abcdef0123456789abcdef.nca"u8.CopyTo(table.AsSpan(80));
            XczCodec.IndexMember(table, 0, 0x200, 0x4321, compress);
            var file = Assert.Single(XciVerifier.ParseTable(table, 0x10000, 0x20000));
            Assert.Equal(0x10200, file.Offset);
            Assert.Equal(0x4321, file.Size);
            Assert.Equal(hash, file.Hash);
            Assert.Equal(512, file.HashSize);
            Assert.Equal("0123456789abcdef0123456789abcdef." + (compress ? "ncz" : "nca"), file.Name);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(7)]
        [InlineData(40)]
        [InlineData(511)]
        public void FooterRequiresExactVersionAndZeroReservedBytes(int position)
        {
            byte[] digest = SHA256.HashData("FullXCI"u8);
            byte[] footer = XczCodec.Footer(digest);
            Assert.Equal(512, footer.Length);
            Assert.Equal("NKITXCZ1"u8.ToArray(), footer[..8]);
            Assert.Equal(digest, footer[8..40]);
            footer[position] ^= 1;
            byte[] image = new byte[0x11000];
            footer.CopyTo(image, image.Length - 512);
            using var input = new MemoryStream(image);
            using var output = new MemoryStream();
            Assert.Contains("footer", Assert.Throws<InvalidDataException>(() =>
                XczCodec.Expand(input, output, CancellationToken.None)).Message);
            Assert.Equal(0, output.Length);
        }

        [Theory]
        [InlineData(Verify.N)]
        [InlineData(Verify.Y)]
        public void AnXczExtensionNeverAllowsRawOrKeylessInput(Verify verify)
        {
            string path = Path.Combine(_temp.FullName, "Card.xcz");
            File.WriteAllBytes(path, new byte[0x11000]);
            string output = _temp.CreateSubdirectory("result").FullName;
            Assert.Contains("requires prod.keys", Run(path, output, "xci", null, verify).ErrorMsg);
            string keys = Path.Combine(_temp.FullName, "prod.keys");
            File.WriteAllText(keys, "");
            Assert.Contains("footer", Run(path, output, "xci", keys, verify).ErrorMsg);
            Assert.Empty(Directory.GetFileSystemEntries(output));
        }

        private static NKitTaskResults Run(string input, string output, string format, string keys, Verify verify = Verify.N)
        {
            var presets = new SystemPresetSettings
            {
                Task = TaskType.Convert, V = verify, Convert = format, Keys = keys, Out = output, Arc = true
            };
            presets.In.Add(input);
            var settings = new AppSettings(presets);
            using var log = settings.GetLog((_, _) => { });
            var source = SourceFiles.Scan(settings.In, settings.R, settings.Arc, true, log, null).Single();
            return new NKitProcessor(settings, source, (_, _) => { }).Process(CancellationToken.None);
        }

        [Fact]
        [Trait("Area", "Full")]
        public void FullAndSplitProduceIdenticalArchivesAndRejectTampering()
        {
            string source = Environment.GetEnvironmentVariable("NKIT_TEST_SPLIT_XCI");
            Assert.SkipWhen(string.IsNullOrEmpty(source), "Set NKIT_TEST_SPLIT_XCI to the XCI of a split pair.");
            string keys = Environment.GetEnvironmentVariable("NKIT_TEST_SWITCH_KEYS");
            Assert.False(string.IsNullOrWhiteSpace(keys), "Set NKIT_TEST_SWITCH_KEYS to prod.keys or its directory.");

            string ConvertFile(string path, string folder, string format)
            {
                string output = _temp.CreateSubdirectory(folder).FullName;
                var result = Run(path, output, format, keys);
                Assert.True(string.IsNullOrEmpty(result.ErrorMsg), result.ErrorMsg);
                return Assert.Single(Directory.GetFiles(output, "*." + format));
            }

            static byte[] Hash(string file)
            {
                using var input = File.OpenRead(file);
                return SHA256.HashData(input);
            }

            string archive = ConvertFile(source, "encoded", "xcz");
            string restored = ConvertFile(archive, "restored", "xci");
            using (var stream = File.OpenRead(restored))
            {
                byte[] prefix = new byte[4096];
                stream.ReadExactly(prefix);
                string initial = Path.Combine(Path.GetDirectoryName(source), Path.GetFileNameWithoutExtension(source) + " (Initial Area).bin");
                Assert.Equal(File.ReadAllBytes(initial), prefix[..512]);
                Assert.Equal(new byte[3584], prefix[512..]);
                Assert.Equal(Hash(source), SHA256.HashData(stream));
            }
            Assert.Equal(Hash(archive), Hash(ConvertFile(restored, "repeated", "xcz")));

            foreach (long offset in new long[] { 0x100, 0xf000, -1536, -1024, -504, -1 })
            {
                string output = _temp.CreateSubdirectory("reject" + offset).FullName;
                void Flip()
                {
                    using var file = File.Open(archive, FileMode.Open);
                    file.Position = offset < 0 ? file.Length + offset : offset;
                    int value = file.ReadByte();
                    file.Position--;
                    file.WriteByte((byte)(value ^ 1));
                }
                Flip();
                Assert.False(string.IsNullOrEmpty(Run(archive, output, "xci", keys).ErrorMsg));
                Assert.Empty(Directory.GetFileSystemEntries(output));
                Flip();
            }
        }
    }
}
