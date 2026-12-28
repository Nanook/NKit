#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

namespace Nanook.NKit.Nintendo.Switch
{
    // Private staging allows a complete round trip before the first output byte.
    internal sealed class SwitchArchive : IDisposable
    {
        private readonly string _keys;
        private readonly string _root;
        private readonly ILogScope _log;
        private readonly CancellationToken _cancel;
        private readonly bool _card;
        private string Format => _card ? "XCZ" : "NSZ";
        private string Package => Path.Combine(_root, _card ? "source.xci" : "source.nsp");
        private string Archive => Path.Combine(_root, _card ? "source.xcz" : "source.nsz");

        internal SwitchArchive(string keys, string temp, ILogScope log, CancellationToken cancel, bool card)
        {
            _card = card;
            if (string.IsNullOrWhiteSpace(keys))
                throw Invalid($"Standard {Format} requires prod.keys in keys/switch or an explicit --switch:keys path");
            _keys = Path.GetFullPath(Directory.Exists(keys) ? Path.Combine(keys, "prod.keys") : keys);
            if (!File.Exists(_keys))
                throw Invalid("prod.keys file not found");
            _log = log;
            _cancel = cancel;
            _root = Path.GetFullPath(Path.Combine(string.IsNullOrEmpty(temp) ? Path.GetTempPath() : temp,
                $".nkit-{Format.ToLowerInvariant()}-" + Guid.NewGuid().ToString("N")));
            if (OperatingSystem.IsWindows())
                Directory.CreateDirectory(_root);
            else
                Directory.CreateDirectory(_root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        internal FileStream Stage() => new FileStream(Package, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072);

        internal (string Path, byte[] Hash) Encode(ISwitchPackage package, byte[] sourceHash)
        {
            if (_card ? package is not StandardXci { IntegrityChecked: true }
                      : package is not StandardNsp { ManifestChecked: true, IntegrityChecked: true })
                throw Invalid(_card ? "a verified Standard XCI is required"
                    : "a complete Standard NSP with verified NCA headers and CNMT is required");

            using (var input = File.OpenRead(Package))
            {
                VerifyCopy(input, package.Size, sourceHash, "staged image", _cancel);
                _log?.Info(() => $"Encoding Standard {Format} v1 (solid Zstandard 1.5.7, level 19, zero workers).");
                using var output = File.Create(Archive);
                Compress(input, package, output, sourceHash);
            }
            File.Delete(Package);

            using var archive = File.OpenRead(Archive);
            byte[] archiveHash = Digest(archive, _cancel);
            using (var restored = File.Create(Package))
            {
                archive.Position = 0;
                if (_card)
                {
                    if (!XczCodec.Expand(archive, restored, _cancel).AsSpan().SequenceEqual(sourceHash))
                        throw Invalid("reconstructed FullXCI differs from the source");
                }
                else
                {
                    NszCodec.Expand(archive, restored, _keys, _cancel);
                    restored.Position = 0;
                    VerifyCopy(restored, package.Size, sourceHash, "reconstructed NSP", _cancel);
                }
                VerifyFrames(archive, restored, package, sourceHash);
            }
            _log?.Info(() => $"Standard {Format} v1 verified. Reconstructed image SHA-256 matches the source.");
            return (Archive, archiveHash);
        }

        internal Stream Open(SourceFile source)
        {
            using (var original = source.OpenFileStream(_log))
            using (var file = File.Create(Archive))
                Copy(original, file);
            using (var archive = File.OpenRead(Archive))
            using (var restored = File.Create(Package))
            {
                // Even the reproducibility pass must only encode verified inputs.
                if (_card)
                {
                    byte[] digest = XczCodec.Expand(archive, restored, _cancel);
                    restored.Position = 0;
                    var card = new StandardXci(restored, source.Name);
                    using var verifier = new XciVerifier(card);
                    byte[] buffer = new byte[131072];
                    int count;
                    while ((count = restored.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        _cancel.ThrowIfCancellationRequested();
                        verifier.Append(buffer, 0, count);
                    }
                    VerifyFrames(archive, restored, card, digest);
                }
                else
                {
                    NszCodec.Expand(archive, restored, _keys, _cancel);
                    restored.Position = 0;
                    var package = new StandardNsp(restored);
                    using var verifier = new NspVerifier(package, _keys);
                    byte[] buffer = new byte[131072];
                    foreach (IFsFile file in package.FileSystem.Files)
                    {
                        if (file.IsSystemFile)
                            continue;
                        for (long offset = 0; offset < file.FsSize;)
                        {
                            _cancel.ThrowIfCancellationRequested();
                            int count = (int)Math.Min(buffer.Length, file.FsSize - offset);
                            restored.ReadExactly(buffer, 0, count);
                            verifier.Append(file, offset, buffer, 0, count);
                            offset += count;
                        }
                    }
                    VerifyFrames(archive, restored, package, null);
                }
            }
            File.Delete(Archive);
            return new BufferStream(File.OpenRead(Package), _log);
        }

        private void Compress(Stream input, ISwitchPackage package, Stream output, byte[] digest)
        {
            if (package is StandardXci card)
                XczCodec.Compress(input, card, output, digest, _keys, _cancel);
            else
                NszCodec.Compress(input, (StandardNsp)package, output, _keys, _cancel);
        }

        private void VerifyFrames(Stream archive, Stream restored, ISwitchPackage package, byte[] digest)
        {
            _log?.Info(() => $"Checking Standard {Format} v1 frames and content hashes.");
            using var comparison = new ComparisonStream(archive);
            Compress(restored, package, comparison, digest);
        }

        // Recreate the whole archive, comparing each write with the original on
        // disk. This also covers section records and filesystem offsets without storing
        // a second compressed copy.
        private sealed class ComparisonStream(Stream original) : Stream
        {
            private readonly byte[] _buffer = new byte[131072];
            public override bool CanRead => false;
            public override bool CanSeek => true;
            public override bool CanWrite => true;
            public override long Length => original.Length;
            public override long Position { get => original.Position; set => original.Position = value; }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => original.Seek(offset, origin);
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
            public override void Write(ReadOnlySpan<byte> buffer)
            {
                while (!buffer.IsEmpty)
                {
                    int count = Math.Min(_buffer.Length, buffer.Length);
                    original.ReadExactly(_buffer, 0, count);
                    if (!buffer[..count].SequenceEqual(_buffer.AsSpan(0, count)))
                        throw Invalid("archive does not match the reproducible v1 encoding");
                    buffer = buffer[count..];
                }
            }
        }

        private static byte[] Digest(Stream input, CancellationToken cancel) =>
            SHA256.HashDataAsync(input, cancel).AsTask().GetAwaiter().GetResult();

        internal static void VerifyCopy(Stream copy, long size, byte[] hash, string description, CancellationToken cancel)
        {
            if (copy.Length != size || !hash.AsSpan().SequenceEqual(Digest(copy, cancel)))
                throw Invalid($"{description} length or SHA-256 differs from the source");
        }

        internal void Copy(Stream from, Stream to)
        {
            byte[] buffer = new byte[131072];
            int count;
            while ((count = from.Read(buffer, 0, buffer.Length)) != 0)
            {
                _cancel.ThrowIfCancellationRequested();
                to.Write(buffer, 0, count);
                (from as BufferStream)?.ReleaseTo(from.Position);
            }
        }

        internal static InvalidDataException Invalid(string reason) => new InvalidDataException($"Switch archive: {reason}.");

        public void Dispose()
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, true);
        }
    }
}
#endif
