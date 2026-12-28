using Nanook.NKit.Formats.FolderFiles;
using System;
using System.Collections.Generic;
using System.IO;

namespace Nanook.NKit.Nintendo.Switch
{
    internal interface ISwitchPackage : IImageHeader, IFileSystemInfo
    {
        bool IntegrityChecked { get; }
    }

    internal sealed class Image : IImage, IDisposable
    {
        private readonly IImageContext _context;
        private readonly IAsIso _iso;
        private readonly BufferStream _stream;
        private readonly ISwitchPackage _package;
        private XciVerifier _cardVerifier;
        private NspVerifier _verifier;
        private long _position;

        public Image(IImageContext context, IAsIso iso, BufferStream stream)
        {
            _context = context;
            _iso = iso;
            _stream = stream;
            bool card = context.SourceFile.IsSwitchCard || iso.Format == ContainerType.Xci;
            _package = card ? new StandardXci(stream, context.SourceFile.Name) : new StandardNsp(stream);
            context.Header = _package;
            context.ImageInfo = new FolderFilesImageInfo
            {
                SystemType = SystemType,
                Type = Type,
                ContainerType = context.SourceFile.ImageType switch
                {
                    SourceImageType.Xcz => ContainerType.Xcz,
                    SourceImageType.Nsz => ContainerType.Nsz,
                    _ => card ? ContainerType.Xci : ContainerType.Nsp
                },
                MediaType = card ? MediaType.XCI : MediaType.NSP,
                ImageSize = Size, ReadLength = Size, FixSize = Size, SourceSize = iso.RealSize,
                IsFullImage = true, Multiplier = 1,
                SectionLog = context.Log,
                StepImageInfo = new StepsImageInfo
                {
                    Size = Size, Checksums = iso.Checksums?.Clone() ?? new Checksums(),
                    CustomChecksums = iso.CustomChecksums()
                }
            };
        }

        public SystemType SystemType => SystemType.Switch;
        public ImageType Type => ImageType.Switch;
        public long Size => _package.Size;
        public long CurrentAreaEndImageOffset => Size;
        public int SectionSize => _package.AreaInfo.SectionSize;
        public IBuffer CreateBuffer() => new Buffer(SectionSize, false);
        public IBufferPreProcessor GetPreProcessor() => new WiiGc.BufferPreProcess(_context);
        public ISectionProcessor CreateSectionProcessor() => new SectionProcessor(_context.ImageInfo, _verifier, _cardVerifier);
        public ISectionProcessor PatchSection(ScanSection section) => null;

        public void Setup()
        {
            _context.Scan = new Scan(SystemType, _context.SourceFile.Name);
            if (_package is StandardXci card)
            {
                _cardVerifier = new XciVerifier(card);
                _context.Log?.Info(() => "Standard XCI checks include the card signature, initial area, HFS0 hashes, NCA IDs and padding.");
                return;
            }
            string keys = (_context.Settings as SettingsDataProvider)?.KeysPath;
            _verifier = new NspVerifier((StandardNsp)_package, keys);
            _context.Log?.Info(() => string.IsNullOrEmpty(keys)
                ? "Standard NSP checks: PFS0 layout, NCA content IDs and ticket/certificate. Signed headers and CNMT require Switch keys."
                : "Standard NSP checks include signed NCA headers and CNMT content verification.");
        }

        public AreaType Read(IBuffer buffer, out IFileSystemInfo fsInfo)
        {
            fsInfo = _package;
            buffer.ReInitialise(_package.AreaInfo, true);
            int length = (int)Math.Min(Size - _position, SectionSize);
            // Replay the parsed header without rewinding a forward-only archive stream.
            int headerBytes = (int)Math.Min(length, Math.Max(0L, _package.Data.LongLength - _position));
            if (headerBytes > 0)
                Array.Copy(_package.Data, _position, buffer.Decrypted, 0, headerBytes);
            StandardNsp.ReadFully(_stream, buffer.Decrypted, headerBytes, length - headerBytes);
            buffer.Update(_position, _position, length, 0, false, false);
            _position += length;
            _stream.ReleaseTo(_position);
            (_iso as IReleasable)?.ReleaseTo(_position);
            return length == 0 ? AreaType.None : AreaType.FileSystem;
        }

        public void SetScanProperties()
        {
            Scan scan = _context.Scan;
            if (!_package.IntegrityChecked || scan.Size != Size)
                throw new InvalidDataException("Incomplete Switch image verification.");
            scan.Properties["System"] = SystemType.ToString();
            scan.Properties["Media"] = (_package is StandardXci ? MediaType.XCI : MediaType.NSP).ToString();
            scan.Properties["Type"] = _package is StandardXci ? "HFS0" : "PFS0";
            scan.Properties["Size"] = (ulong)scan.Size;
            scan.Properties["CRC"] = scan.Crc;
        }

        public void Dispose()
        {
            _verifier?.Dispose();
            _cardVerifier?.Dispose();
        }

        private sealed class SectionProcessor : SectionProcessorBase, ISectionProcessor
        {
            private readonly NspVerifier _verifier;

            private readonly XciVerifier _cardVerifier;

            public SectionProcessor(IImageInfo info, NspVerifier verifier, XciVerifier cardVerifier)
            {
                ImageInfo = info;
                _verifier = verifier;
                _cardVerifier = cardVerifier;
            }

            public IEnumerable<NonCreatableData> NonCreatableItems => Array.Empty<NonCreatableData>();
            public void Write(int fsOffset, Stream fromStream, int size) => Buffer.WriteFsFromStream(fsOffset, fromStream, size);
            public void WriteBytes(int fsOffset, byte[] bytes, int offset, int size) => Array.Copy(bytes, offset, Decrypted, fsOffset, size);
            public void Read(int fsOffset, int size, Stream toStream) => toStream.Write(Decrypted, fsOffset, size);
            public byte[] ReadBytes(int fsOffset, int size) => Buffer.ReadFsBytes(fsOffset, size);

            public void Process()
            {
                CreateSectionItems(0);
                ParallelChecksumAndCleanse();
                XxHashParallel();
            }

            // Only the ordered stage can finish a hash that spans multiple sections.
            public override void PostProcess()
            {
                XxHashLinear();
                if (_cardVerifier != null)
                {
                    int skip = (int)Math.Clamp(StandardXci.HeaderSize - ImageOffset, 0, Size);
                    _cardVerifier.Append(Decrypted, skip, (int)Size - skip);
                    return;
                }
                foreach (ISectionItem item in Items)
                    if (item.File != null && !item.FsFile.IsSystemFile)
                        _verifier.Append(item.FsFile, item.File.OffsetInItem, Decrypted, (int)item.File.FsOffset, (int)item.File.FsSize);
            }
        }
    }
}
