using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;

namespace Nanook.NKit.Nintendo.Switch
{
    // One canonical FullXCI stream. A split dump supplies exactly the first
    // 512 bytes. Only the unused part of the 4 KiB prefix is synthesized.
    internal sealed class StandardXci : ISwitchPackage
    {
        internal const int InitialSize = 0x200;
        internal const int PrefixSize = 0x1000;
        internal const int RootOffset = 0xf000;
        internal const string InitialSuffix = " (Initial Area).bin";
        internal const string Extension = ".xci";
        internal const int Page = 0x200;
        internal const int HeaderSize = PrefixSize + RootOffset + Page;

        public byte[] Data { get; }
        public bool IntegrityChecked { get; internal set; }
        public AreaInfo AreaInfo { get; } = new AreaInfo(0, AreaType.FileSystem, 0);
        public long ImageOffset => 0;
        public long Size { get; }
        public IFileSystem FileSystem { get; }
        public bool InvalidFileSystem => false;
        public bool AllFoldersParsed => true;
        public PartitionType Type => PartitionType.Game;
        public FidelityFileList FidelityFiles => null;
        public IAreaFileSystemView AreaView { get; }
        public void Complete() { }

        internal static Stream OpenSplit(SourceFile source, ILogScope log)
        {
            var files = source.ImageFiles;
            if (files.Length != 2 || files[1].Size != InitialSize ||
                !files[1].FileName.Equals(files[0].NameOnly + InitialSuffix, StringComparison.OrdinalIgnoreCase))
                throw Invalid("expected one matching 512-byte (Initial Area).bin");
            byte[] prefix = new byte[PrefixSize];
            using (var stream = source.OpenRawPart(files[1]))
                StandardNsp.ReadFully(stream, prefix, 0, InitialSize);
            return new BufferStream(SourceStream.Open(
                i => i == 0 ? new MemoryStream(prefix, false) : source.OpenRawPart(files[0]),
                new long[] { PrefixSize, files[0].Size }, false, log), log);
        }

        internal StandardXci(Stream stream, string name)
        {
            Size = stream.Length;
            Data = new byte[HeaderSize];
            if (Size < HeaderSize)
                throw Invalid("incomplete card header");
            StandardNsp.ReadFully(stream, Data, 0, Data.Length);
            if (Data.AsSpan(0x100, 4).SequenceEqual("HEAD"u8) && !Data.AsSpan(PrefixSize + 0x100, 4).SequenceEqual("HEAD"u8))
                throw Invalid("missing matching 512-byte (Initial Area).bin");
            ValidatePrefix(Data, Size);
            var root = new FstFolder(null, "");
            root.Files.Add(new FstFile(root, name + InitialSuffix, 0, InitialSize, 0, false, false));
            root.Files.Add(new FstFile(root, "!!padding.bin", InitialSize, PrefixSize - InitialSize, 0, false, false) { IsSystemFile = true });
            root.Files.Add(new FstFile(root, name + Extension, PrefixSize, Size - PrefixSize, 0, false, true));
            FileSystem = new Fst(root);
            AreaView = AreaFileSystemView.TryBuild(this);
            AreaInfo.SetProperties("Format", "Files");
            AreaInfo.Properties["Format"] = "XCI";
            AreaInfo.Properties["Files"] = 2;
        }

        internal static void ValidatePrefix(byte[] data, long size)
        {
#if NET8_0_OR_GREATER
            if (data.Length != HeaderSize)
                throw Invalid("incomplete card header");
            ReadOnlySpan<byte> card = data.AsSpan(PrefixSize);
            if (!card.Slice(0x100, 4).SequenceEqual("HEAD"u8))
                throw Invalid("expected HEAD at 0x1100 in a FullXCI");
            if (size != PrefixSize + Capacity(card[0x10d]))
                throw Invalid("trimmed, extended or incorrectly sized gamecard");
            if (card[0x10e] is not (0 or 3) || U32(card, 0x108) != uint.MaxValue ||
                U64(card, 0x130) != RootOffset || U64(card, 0x138) != Page)
                throw Invalid("unsupported gamecard header or root layout");
            if (!data.AsSpan(0, 8).SequenceEqual(card.Slice(0x110, 8)) ||
                !SHA256.HashData(data.AsSpan(0, InitialSize)).AsSpan().SequenceEqual(card.Slice(0x160, 32)))
                throw Invalid("initial area package ID or SHA-256 mismatch");
            if (!Filled(data.AsSpan(8, 8), 0) || !Filled(data.AsSpan(0x3c, PrefixSize - 0x3c), 0))
                throw Invalid("nonzero reserved bytes in the initial area or FullXCI prefix");
            // Retail T1 dumps have no per-card certificate in the archival image.
            if (!Filled(card.Slice(0x7000, 0x8000), 0xff))
                throw Invalid("personalized or nonstandard certificate area");
            if (!Filled(card.Slice(Page, 0x7000 - Page), card[0x10e] == 3 ? (byte)0xff : (byte)0))
                throw Invalid("unsupported secondary header or reserved gamecard data");

            using var raw = new MemoryStream(data, PrefixSize, data.Length - PrefixSize, false);
            var header = new LibHac.Tools.Fs.XciHeader(LibHac.Common.Keys.KeySet.CreateDefaultKeySet(), raw);
            if (header.SignatureValidity != LibHac.Common.Validity.Valid ||
                header.PartitionFsHeaderValidity != LibHac.Common.Validity.Valid)
                throw Invalid("card signature or root HFS0 hash failed");
#else
            throw new NotSupportedException("Standard XCI verification requires .NET 8 or later.");
#endif
        }

        internal static long Capacity(byte code) => 0x3b800000L * (code switch
        {
            0xfa => 1, 0xf8 => 2, 0xf0 => 4, 0xe0 => 8, 0xe1 => 16, 0xe2 => 32,
            _ => throw Invalid("unsupported physical capacity")
        });

        internal static bool Filled(ReadOnlySpan<byte> bytes, byte expected)
        {
#if NET8_0_OR_GREATER
            return bytes.IndexOfAnyExcept(expected) < 0;
#else
            foreach (byte value in bytes)
                if (value != expected)
                    return false;
            return true;
#endif
        }

        internal static uint U32(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes[offset..]);
        internal static long U64(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadInt64LittleEndian(bytes[offset..]);
        internal static InvalidDataException Invalid(string reason) => new InvalidDataException($"Standard XCI: {reason}.");
    }
}
