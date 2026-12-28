using Nanook.NKit;
using Nanook.NKit.Nintendo.Switch;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Xunit;

namespace NKit.Tests.Processing
{
    public sealed class StandardNspTests : IDisposable
    {
        private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("nkit-nsp-");

        public void Dispose() => _temp.Delete(true);

        // Independent, deterministic PFS0 fixture. Synthetic payloads exercise the
        // keyless path without distributing console data, certificates or keys.
        private static byte[] Package(int count = 2, int firstSize = 0x1000, bool ticket = false)
        {
            var random = new Random(42);
            int ncaCount = count;
            if (ticket)
                count += 2;
            var contents = new byte[count][];
            var names = new byte[count][];
            for (int i = 0; i < ncaCount; i++)
            {
                contents[i] = new byte[i == 0 ? firstSize : 0x1000];
                random.NextBytes(contents[i]);
                string id = Convert.ToHexString(SHA256.HashData(contents[i]), 0, 16).ToLowerInvariant();
                names[i] = Encoding.ASCII.GetBytes(id + (i == ncaCount - 1 ? ".cnmt.nca\0" : ".nca\0"));
            }

            if (ticket)
            {
                string rightsId = new string('0', 32);
                names[^2] = Encoding.ASCII.GetBytes(rightsId + ".tik\0");
                names[^1] = Encoding.ASCII.GetBytes(rightsId + ".cert\0");
                contents[^2] = new byte[0x2c0];
                contents[^1] = new byte[0x700];
            }

            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            int stringSize = names.Sum(n => n.Length);
            int padding = 32 - (16 + 24 * count + stringSize) % 32;
            writer.Write("PFS0"u8);
            writer.Write(count);
            writer.Write(stringSize + padding);
            writer.Write(0);
            long offset = 0;
            int name = 0;
            for (int i = 0; i < count; i++)
            {
                writer.Write(offset);
                writer.Write(contents[i].LongLength);
                writer.Write(name);
                writer.Write(0);
                offset += contents[i].Length;
                name += names[i].Length;
            }
            foreach (byte[] bytes in names)
                writer.Write(bytes);
            writer.Write(new byte[padding]);
            foreach (byte[] bytes in contents)
                writer.Write(bytes);
            return stream.ToArray();
        }

        private NKitTaskResults Run(TaskType task, string input, string output = null, string keys = null, string format = null, Verify verify = Verify.Y)
        {
            var presets = new SystemPresetSettings { Task = task, V = verify, Arc = true, Out = output, Keys = keys, Convert = format };
            presets.In.Add(input);
            var settings = new AppSettings(presets);
            using Log log = settings.GetLog((_, _) => { });
            SourceFile source = SourceFiles.Scan(settings.In, settings.R, settings.Arc, true, log, null).Single();
            return new NKitProcessor(settings, source, (_, _) => { }).Process(CancellationToken.None);
        }

        private string Save(byte[] bytes)
        {
            string path = Path.Combine(_temp.FullName, "Example [BASE].nsp");
            File.WriteAllBytes(path, bytes);
            return path;
        }

        [Theory]
        [InlineData(2, 160)]
        [InlineData(7, 480)] // the unpadded header is already aligned
        public void ParsesHeaderAndVerifiesAllMembers(int count, int headerSize)
        {
            byte[] data = Package(count);
            using var stream = new MemoryStream(data);
            var package = new StandardNsp(stream);
            Assert.Equal(headerSize, stream.Position);
            Assert.Equal(headerSize, package.Data.Length);
            Assert.Equal(count + 1, package.FileSystem.Files.Count);
            Assert.True(package.FileSystem.Files[0].IsSystemFile);
            Assert.Equal(headerSize, package.FileSystem.Files[1].FsOffset);
            var result = Run(TaskType.Verify, Save(data));
            Assert.Equal(VerifyResult.VerifySuccess, result.VerifyResult);
            Assert.Equal(SystemType.Switch, result.System);
            Assert.Equal(ContainerType.Nsp, result.ContainerType);
            var verified = Assert.IsType<StandardNsp>(Assert.Single(result.Scan.Areas).FsInfo);
            Assert.True(verified.IntegrityChecked);
            Assert.False(verified.ManifestChecked);
        }

        [Theory]
        [InlineData(0, 0)]      // magic
        [InlineData(7, 127)]    // oversized file count
        [InlineData(8, 0)]      // missing string table
        [InlineData(12, 1)]     // reserved field
        [InlineData(16, 1)]     // gap at start
        [InlineData(31, 255)]   // negative size
        [InlineData(36, 1)]     // reserved entry field
        [InlineData(41, 0)]     // overlapping entries
        [InlineData(56, 1)]     // wrong string offset
        [InlineData(64, 47)]    // path separator
        [InlineData(96, 65)]    // loose file
        [InlineData(134, 120)]  // missing CNMT
        [InlineData(159, 1)]    // nonzero padding
        public void RejectsNonCanonicalHeader(int offset, byte value)
        {
            byte[] data = Package();
            data[offset] = value;
            Assert.Throws<InvalidDataException>(() => new StandardNsp(new MemoryStream(data)));
        }

        [Fact]
        public void RejectsDuplicateIdTruncationAndTrailingBytes()
        {
            byte[] data = Package();
            Assert.Throws<InvalidDataException>(() => new StandardNsp(new MemoryStream(data[..^1])));
            Assert.Throws<InvalidDataException>(() => new StandardNsp(new MemoryStream([.. data, 0])));
            Array.Copy(data, 64, data, 101, 32);
            Assert.Throws<InvalidDataException>(() => new StandardNsp(new MemoryStream(data)));
        }

        [Fact]
        public void TicketAndCertificateRequireMatchingRightsAndTheCommonChain()
        {
            byte[] data = Package(ticket: true);
            Assert.Contains("common certificate SHA-256 mismatch", Run(TaskType.Verify, Save(data)).ErrorMsg);

            data[^0x720] = 1; // rights ID inside the ticket
            Assert.Contains("ticket rights ID", Run(TaskType.Verify, Save(data)).ErrorMsg);

            int certificateName = 16 + 4 * 24 + 37 + 42 + 37;
            data[certificateName] = (byte)'1';
            Assert.Throws<InvalidDataException>(() => new StandardNsp(new MemoryStream(data)));
        }

        [Theory]
        [InlineData(TaskType.Convert)]
        [InlineData(TaskType.Expand)]
        [InlineData(TaskType.Scan)]
        public void StandaloneReadVerifiesPackageWithoutExternalHashes(TaskType task)
        {
            byte[] data = Package();
            string output = Path.Combine(_temp.FullName, "out");
            var result = Run(task, Save(data), output);
            Assert.Equal(VerifyResult.VerifySuccess, result.VerifyResult);
            if (task != TaskType.Scan)
                Assert.Equal(data, File.ReadAllBytes(Directory.GetFiles(output, "*.nsp").Single()));
        }

        [Fact]
        public void ArchivedNspPreservesHeaderAndPayloadAcrossSections()
        {
            byte[] data = Package(3, 0x203000);
            string path = Path.Combine(_temp.FullName, "Title.zip");
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            using (var entry = zip.CreateEntry("Title.nsp").Open())
                entry.Write(data);
            string output = Path.Combine(_temp.FullName, "out");
            var result = Run(TaskType.Convert, path, output, format: "nsp");
            Assert.Equal(VerifyResult.VerifySuccess, result.VerifyResult);
            Assert.Equal(data, File.ReadAllBytes(Assert.Single(Directory.GetFiles(output, "*.nsp"))));
        }

        [Fact]
        public void CdnExportWritesEveryMemberAndHidesThePfs0Header()
        {
            byte[] data = Package(3, 0x203000);
            string output = Path.Combine(_temp.FullName, "cdn");
            var result = Run(TaskType.Convert, Save(data), output, format: "cdn");
            Assert.Equal(VerifyResult.VerifySuccess, result.VerifyResult);
            string folder = Assert.Single(Directory.GetDirectories(output));
            Assert.Equal("Example [BASE]", Path.GetFileName(folder));
            var files = new StandardNsp(new MemoryStream(data)).FileSystem.Files.Skip(1).ToArray();
            Assert.Equal(files.Length, Directory.GetFiles(folder).Length);
            foreach (var file in files)
                Assert.Equal(data.AsSpan((int)file.FsOffset, (int)file.FsSize).ToArray(), File.ReadAllBytes(Path.Combine(folder, file.Name)));
            Assert.Contains("requires prod.keys", Run(TaskType.Verify, folder).ErrorMsg);
            Assert.Contains("keys file not found", Run(TaskType.Verify, folder, keys: _temp.FullName).ErrorMsg);
        }

        [Theory]
        [InlineData(2, false)]
        [InlineData(7, false)] // full block of padding
        [InlineData(3, true)]
        public void CdnStreamRecreatesExactStandardHeaderAndPayloads(int count, bool ticket)
        {
            byte[] data = Package(count, 0x203000, ticket);
            var files = new StandardNsp(new MemoryStream(data)).FileSystem.Files.Skip(1);
            var members = files.Select(f => (f.Name, f.FsSize, (Func<Stream>)(() =>
                new MemoryStream(data, (int)f.FsOffset, (int)f.FsSize, false)))).ToList();
            using var stream = SwitchCdn.OpenPackage(members, null);
            Assert.Equal(data.Length, stream.Length);
            var result = new byte[data.Length];
            stream.ReadExactly(result);
            Assert.Equal(data, result);
        }

        [Fact]
        public void CdnFoldersAreGroupedIndependentlyAndNeverDeleted()
        {
            byte[] data = Package(ticket: true);
            var files = new StandardNsp(new MemoryStream(data)).FileSystem.Files.Skip(1);
            foreach (string title in new[] { "One", "Two" })
            {
                string path = _temp.CreateSubdirectory(title).FullName;
                foreach (var file in files)
                    File.WriteAllBytes(Path.Combine(path, file.Name), data.AsSpan((int)file.FsOffset, (int)file.FsSize).ToArray());
                File.WriteAllText(Path.Combine(path, "notes.txt"), "unrelated");
            }
            File.WriteAllText(Path.Combine(_temp.FullName, "standalone.nca"), "ignored");
            var sources = SourceFiles.Scan([_temp.FullName], true, true, false, null, null).OrderBy(f => f.Name).ToArray();
            Assert.Equal(new[] { "One", "Two" }, sources.Select(f => f.Name));
            foreach (var source in sources)
            {
                Assert.Equal(SystemType.Switch, source.SystemType);
                Assert.Equal(SourceImageType.SwitchCdn, source.ImageType);
                Assert.True(source.IsFolderMode);
                Assert.False(source.IsSplitImage);
                Assert.Equal(4, source.ImageFiles.Length);
                Assert.EndsWith(".cnmt.nca", source.ImageFiles[0].FileName);
                Assert.All(source.ImageFiles, part => Assert.Equal(source.Name, new DirectoryInfo(part.Path).Name));
                Assert.False(source.Delete());
                string meta = Path.Combine(source.ImageFiles[0].Path, source.ImageFiles[0].FileName);
                Assert.Equal(4, Assert.Single(SourceFiles.Scan([meta], false, true, true, null, null)).ImageFiles.Length);
            }
            var settings = new AppSettings(null, new[] { "nkit", "-cfg", "n", "-task", "verify", "-system", "wiiu", "-in", _temp.FullName });
            Assert.Equal(SystemType.WiiU, settings.SystemType);
            var skipped = new NKitProcessor(settings, sources[0], (_, _) => { }).Process(CancellationToken.None);
            Assert.True(string.IsNullOrEmpty(skipped.ErrorMsg), skipped.ErrorMsg);
        }

        [Fact]
        public void CdnRejectsMultipleManifestsEvenForDirectFileSelection()
        {
            string meta = Path.Combine(_temp.FullName, new string('1', 32) + ".cnmt.nca");
            File.WriteAllBytes(meta, new byte[4096]);
            File.WriteAllBytes(Path.Combine(_temp.FullName, new string('2', 32) + ".cnmt.nca"), new byte[4096]);
            Assert.Contains("one .cnmt.nca", Run(TaskType.Verify, meta).ErrorMsg);
        }

        [Theory]
        [InlineData("", "Archive")]
        [InlineData("Title/", "Title")]
        public void CdnRecognizesArchiveFoldersAndOpensIndividualMembers(string prefix, string name)
        {
            string path = Path.Combine(_temp.FullName, "Archive.zip");
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                foreach (string ext in new[] { ".nca", ".cnmt.nca" })
                {
                    using var part = zip.CreateEntry(prefix + new string('a', 32) + ext).Open();
                    part.WriteByte((byte)ext.Length);
                }
            }
            var source = Assert.Single(SourceFiles.Scan([path], false, true, true, null, null));
            Assert.Equal(name, source.Name);
            Assert.Equal(2, source.ImageFiles.Length);
            using var meta = source.OpenRawPart(source.ImageFiles[0]);
            Assert.Equal(".cnmt.nca".Length, meta.ReadByte());
        }

        [Fact]
        public void SwitchUiUsesTheNkitKeysDirectoryAndFileName()
        {
            var settings = global::NKit.Ui.Models.NKitSettings.GetDefaultSettings(SystemType.Switch, TaskType.Convert);
            Assert.EndsWith("keys/switch/prod.keys", settings.Keys.Replace('\\', '/'));
            Assert.Equal("prod.keys", settings.KeysMask);
        }

        [Theory]
        [InlineData("xci")]
        [InlineData("xcz")]
        public void CannotWritePackageAsGamecard(string format)
        {
            string output = _temp.CreateSubdirectory("cards").FullName;
            var result = Run(TaskType.Convert, Save(Package()), output, format: format, verify: Verify.N);
            Assert.Contains("only a verified gamecard", result.ErrorMsg);
            Assert.Empty(Directory.GetFiles(output));
        }

        [Fact]
        public void NszEncoderRefusesUnverifiedInputBeforeWritingAnything()
        {
            using var input = new MemoryStream(Package());
            var package = new StandardNsp(input);
            using var output = new MemoryStream();
            Assert.Throws<InvalidDataException>(() => NszCodec.Compress(input, package, output, null, CancellationToken.None));
            Assert.Equal(0, output.Length);
        }

        [Fact]
        public void SolidNczMatchesTheV1VectorAndRestoresEveryByte()
        {
            byte[] data = new byte[151552];
            for (int i = 0; i < data.Length; i++)
                data[i] = (byte)((i * 13) ^ (i >> 7) ^ (i >> 13));
            using var archive = new MemoryStream();
            archive.Write(data, 0, 0x4000);
            StandardNcz.WriteSections(archive,
                [new(0x4000, 0x5200, null, 0), new(0x9200, data.Length - 0x9200, null, 0)], data.Length);
            using (var encoder = StandardNcz.Encoder(archive))
                for (int i = 0x4000; i < data.Length; i += 0x8000)
                    encoder.Write(data, i, Math.Min(data.Length - i, 0x8000));
            byte[] bytes = archive.ToArray();
            Assert.Equal(31161, bytes.Length);
            Assert.Equal("9EA7902C9064D16E8A9F32A76308988AF058B11075C42B59159E0B5E72F73DB5",
                Convert.ToHexString(SHA256.HashData(bytes)));
            using var restored = new MemoryStream();
            archive.Position = 0;
            StandardNcz.Read(archive, restored, data.Length, CancellationToken.None);
            Assert.Equal(data, restored.ToArray());

            foreach (int index in new[] { 0x4000, 0x4008, 0x4010, 0x4018, 0x4020, 0x4028, 0x4030, 0x4050 })
            {
                byte[] damaged = bytes.ToArray();
                damaged[index] ^= 1;
                Assert.Throws<InvalidDataException>(() =>
                    StandardNcz.Read(new MemoryStream(damaged), Stream.Null, data.Length, CancellationToken.None));
            }
        }

        [Fact]
        public void NszRoundTripChecksTheWholePackageIncludingPaddingAndRightsFiles()
        {
            byte[] source = Package(ticket: true);
            byte[] hash = SHA256.HashData(source);
            var package = new StandardNsp(new MemoryStream(source));
            void Check(byte[] bytes)
            {
                using var stream = new MemoryStream(bytes);
                SwitchArchive.VerifyCopy(stream, source.Length, hash, "reconstructed NSP", CancellationToken.None);
            }

            Check(source);
            Assert.Throws<InvalidDataException>(() => Check(source[..^1]));
            Assert.Throws<InvalidDataException>(() => Check([.. source, 0]));
            foreach (var member in package.FileSystem.Files)
            {
                byte[] damaged = source.ToArray();
                damaged[member.FsOffset + member.FsSize - 1] ^= 1;
                Assert.Throws<InvalidDataException>(() => Check(damaged));
            }
        }

        [Fact]
        [Trait("Area", "Full")]
        public void StandardNszRoundTripsFromNspAndCdnWithIdenticalArchives()
        {
            string source = Environment.GetEnvironmentVariable("NKIT_TEST_STANDARD_NSP");
            Assert.SkipWhen(string.IsNullOrEmpty(source), "Set NKIT_TEST_STANDARD_NSP to a clean compressible package.");
            string keys = Environment.GetEnvironmentVariable("NKIT_TEST_SWITCH_KEYS");
            Assert.False(string.IsNullOrWhiteSpace(keys), "Set NKIT_TEST_SWITCH_KEYS to prod.keys or its directory.");
            static byte[] Hash(string file)
            {
                using var stream = File.OpenRead(file);
                return SHA256.HashData(stream);
            }
            string ConvertToNsz(string input, string folder)
            {
                string path = Path.Combine(_temp.FullName, folder);
                var result = Run(TaskType.Convert, input, path, keys, "nsz", Verify.N);
                Assert.True(result.VerifyResult == VerifyResult.VerifySuccess, result.ErrorMsg);
                Assert.Empty(Directory.GetDirectories(path, ".nkit-nsz-*"));
                return Assert.Single(Directory.GetFiles(path, "*.nsz"));
            }

            byte[] original = Hash(source);
            string archive = ConvertToNsz(source, "from-nsp");
            string restored = Path.Combine(_temp.FullName, "restored");
            var expanded = Run(TaskType.Expand, archive, restored, keys);
            Assert.True(expanded.VerifyResult == VerifyResult.VerifySuccess, expanded.ErrorMsg);
            Assert.Equal(original, Hash(Assert.Single(Directory.GetFiles(restored, "*.nsp"))));

            string cdn = Path.Combine(_temp.FullName, "cdn");
            var exported = Run(TaskType.Convert, source, cdn, keys, "cdn");
            Assert.True(exported.VerifyResult == VerifyResult.VerifySuccess, exported.ErrorMsg);
            string folder = Assert.Single(Directory.GetDirectories(cdn));
            Assert.Equal(Hash(archive), Hash(ConvertToNsz(folder, "from-cdn")));
            Assert.Equal(original, Hash(source));

            using (var damaged = new FileStream(archive, FileMode.Open, FileAccess.ReadWrite))
            {
                var header = new StandardNsp(damaged, compressed: true);
                var ncz = header.FileSystem.Files.First(f => f.Name.EndsWith(".ncz", StringComparison.Ordinal));
                damaged.Position = ncz.FsOffset + 0x4028;
                damaged.WriteByte(0); // damage one profile marker
            }
            string broken = _temp.CreateSubdirectory("damaged").FullName;
            var rejectedArchive = Run(TaskType.Expand, archive, broken, keys, verify: Verify.N);
            Assert.Contains("invalid Standard NCZ section", rejectedArchive.ErrorMsg);
            Assert.Empty(Directory.GetFileSystemEntries(broken));

            File.WriteAllText(Path.Combine(folder, "extra.txt"), "must not be dropped");
            string rejected = Path.Combine(_temp.FullName, "rejected");
            var failed = Run(TaskType.Convert, folder, rejected, keys, "nsz", Verify.N);
            Assert.Contains("exact CDN set", failed.ErrorMsg);
            Assert.Empty(Directory.GetFileSystemEntries(rejected));
        }

        [Theory]
        [InlineData(Verify.Y)]
        [InlineData(Verify.N)]
        public void StandardNszNeverUsesKeylessVerificationOrLooseNsp(Verify verify)
        {
            string output = Path.Combine(_temp.FullName, "out");
            byte[] data = Package();
            var keyless = Run(TaskType.Convert, Save(data), output, format: "nsz", verify: verify);
            Assert.Contains("requires prod.keys", keyless.ErrorMsg);
            data[159] = 1;
            var loose = Run(TaskType.Convert, Save(data), output, format: "nsz", verify: verify);
            Assert.Contains("padding", loose.ErrorMsg);
            Assert.Empty(Directory.GetFileSystemEntries(output));
        }

        [Fact]
        public void NszInputRequiresKeysEvenWhenItContainsAnUncompressedPfs0()
        {
            string input = Path.Combine(_temp.FullName, "Test.nsz");
            File.WriteAllBytes(input, Package());
            Assert.Contains("requires prod.keys", Run(TaskType.Verify, input, verify: Verify.N).ErrorMsg);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void NszGateChecksOriginalCdnMembershipBeforeCompression(bool archived)
        {
            var package = new StandardNsp(new MemoryStream(Package(ticket: true)));
            string folder = _temp.CreateSubdirectory("Source").FullName;
            string archive = Path.Combine(_temp.FullName, "Source.zip");
            foreach (var member in package.FileSystem.Files.Where(f => !f.IsSystemFile))
                File.WriteAllBytes(Path.Combine(folder, member.Name), []);
            void Check()
            {
                if (archived)
                {
                    File.Delete(archive);
                    ZipFile.CreateFromDirectory(folder, archive);
                }
                var source = Assert.Single(SourceFiles.Scan([archived ? archive : folder], false, true, true, null, null));
                SwitchCdn.RequireCanonicalMembers(source, package);
            }
            Check();
            foreach (string extra in new[] { "notes.txt", new string('1', 32) + ".nca" })
            {
                string path = Path.Combine(folder, extra);
                File.WriteAllBytes(path, []);
                Assert.Throws<InvalidDataException>(Check);
                File.Delete(path);
            }
            File.Delete(Assert.Single(Directory.GetFiles(folder, "*.cert")));
            Assert.Throws<InvalidDataException>(Check);
            File.WriteAllBytes(Path.Combine(folder, "common.cert"), []);
            Assert.Throws<InvalidDataException>(Check);
        }

        [Fact]
        public void LegacyConfigDoesNotInheritAnotherSystemsKeysOrFormat()
        {
            string path = Path.Combine(_temp.FullName, "old.yaml");
            File.WriteAllText(path, "sys:\n  wiiu:\n    format: wux\n    keys: missing.zip\n");
            var settings = new AppSettings(path, new[] { "nkit", "-task", "convert", "-in", Save(Package()) });
            Assert.Equal("nsp", settings[SystemType.Switch].Convert);
            Assert.Equal("wux", settings[SystemType.WiiU].Convert);
        }

        [Fact]
        public void DoesNotDowngradeToKeylessWhenKeysAreRequested()
        {
            var result = Run(TaskType.Verify, Save(Package()), keys: _temp.FullName);
            Assert.Contains("Switch keys file not found", result.ErrorMsg);
        }

        [Fact]
        public void DamagedLastMemberCannotEnterStore()
        {
            byte[] data = Package(firstSize: 0x203000);
            data[^1] ^= 1;
            var result = Run(TaskType.Dedupe, Save(data), Path.Combine(_temp.FullName, "broken.nkds"));
            Assert.Contains("content ID mismatch", result.ErrorMsg);
            using var store = new NKitDataStore.DataStore(_temp.FullName);
            Assert.Empty(store.ListImagesInSet("broken"));
        }

        [Fact]
        public void DedupeSupportsMemberStreamsRandomReadsAndExactExpansion()
        {
            byte[] data = Package(firstSize: 0x203000);
            string set = Path.Combine(_temp.FullName, "test.nkds");
            var added = Run(TaskType.Dedupe, Save(data), set);
            Assert.Equal(VerifyResult.VerifySuccess, added.VerifyResult);
            using (var store = new NKitDataStore.DataStore(_temp.FullName))
            {
                var image = Assert.Single(store.ListImagesInSet("test"));
                Assert.Equal("Switch", image.System);
                Assert.Equal(NKitDataStore.ImageFormat.Nsp, image.Format);
                using var reader = store.OpenImageReader(new NKitDataStore.GlobalImageKey(image.SetName, image.Id));
                using var member = reader.OpenStream(160);
                Assert.Equal(0x203000, member.Length);
                using var stream = new NKitDataStore.ImageBuilder(reader);
                byte[] bytes = new byte[256];
                foreach (int offset in new[] { data.Length - 4200, 0, 0x1ffff0, 153 })
                {
                    stream.Position = offset;
                    stream.ReadExactly(bytes);
                    Assert.Equal(data[offset..(offset + bytes.Length)], bytes);
                }
            }

            using (var vfs = new Nanook.NKit.Vfs.VfsModel(_temp.FullName, '/', "test"))
            {
                var mounted = Assert.IsAssignableFrom<IFsFile>(vfs.GetScanFsItem("/Switch/Images/Example [BASE].nsp", '/'));
                Assert.Equal(data.Length, mounted.FsSize);
                var members = vfs.GetScanFsItems("/Switch/Filesystems/Example [BASE]", "*", '/').Select(f => f.Name).ToArray();
                var package = new StandardNsp(new MemoryStream(data));
                Assert.Equal(package.FileSystem.Files.Skip(1).Select(f => f.Name).Order(), members.Order());
            }

            string output = Path.Combine(_temp.FullName, "export");
            var exported = Run(TaskType.Expand, set + "//*.nsp", output);
            Assert.Equal(VerifyResult.VerifySuccess, exported.VerifyResult);
            Assert.Equal(data, File.ReadAllBytes(Directory.GetFiles(output, "*.nsp").Single()));
            string cdn = Path.Combine(_temp.FullName, "cdn");
            var converted = Run(TaskType.Convert, set + "//*.nsp", cdn, format: "cdn");
            Assert.Equal(VerifyResult.VerifySuccess, converted.VerifyResult);
            Assert.Equal(2, Directory.GetFiles(cdn, "*.nca", SearchOption.AllDirectories).Length);
        }
    }
}
