using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Nanook.NKit.Nintendo.Switch
{
    // NSFW Standard NSP v0.3. Keep the actual PFS0 header as a system file so the
    // store can preserve it verbatim while starting a new block stream for each NCA.
    internal sealed class StandardNsp : IImageHeader, IFileSystemInfo
    {
        public const int TicketSize = 0x2c0;
        public const int CertificateSize = 0x700;
        public const int NcaHeaderSize = 0xc00;
        private const int EntrySize = 0x18;

        public byte[] Data { get; }
        public bool IntegrityChecked { get; internal set; }
        public bool ManifestChecked { get; internal set; }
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

        public StandardNsp(Stream stream, bool compressed = false)
        {
            Size = stream.Length;
            byte[] prefix = new byte[16];
            ReadFully(stream, prefix, 0, prefix.Length);
            if (!prefix.AsSpan(0, 4).SequenceEqual("PFS0"u8) || ReadInt(prefix, 12) != 0)
                throw Invalid("expected a PFS0 header");

            int count = ReadInt(prefix, 4);
            int strings = ReadInt(prefix, 8);
            // Bound both tables before allocation, including for a malicious 64-bit input.
            if (count < 2 || count > 65536 || strings < count * 37 || strings > count * 42 + 32)
                throw Invalid("invalid entry count or string table length");
            int names = 16 + count * EntrySize;
            int headerSize = names + strings;
            if (headerSize >= Size || headerSize % 32 != 0)
                throw Invalid("invalid PFS0 header size or alignment");

            Data = new byte[headerSize];
            prefix.CopyTo(Data, 0);
            ReadFully(stream, Data, 16, headerSize - 16);

            FstFolder root = new FstFolder(null, "");
            root.Files.Add(new FstFile(root, "!!pfs0.bin", 0, headerSize, 0, false, false) { IsSystemFile = true });
            HashSet<string> ids = new HashSet<string>(StringComparer.Ordinal);
            int cursor = names;
            long position = headerSize;
            int metaIndex = -1;
            string rightsId = null;
            for (int i = 0; i < count; i++)
            {
                int entry = 16 + i * EntrySize;
                long relativeOffset = BinaryPrimitives.ReadInt64LittleEndian(Data.AsSpan(entry));
                long length = BinaryPrimitives.ReadInt64LittleEndian(Data.AsSpan(entry + 8));
                if (relativeOffset != position - headerSize || length <= 0 || length > Size - position
                    || ReadInt(Data, entry + 16) != cursor - names || ReadInt(Data, entry + 20) != 0)
                    throw Invalid($"invalid offset, length or reserved field in entry {i}");

                int end = Array.IndexOf(Data, (byte)0, cursor);
                if (end - cursor < 36 || end - cursor > 41)
                    throw Invalid($"invalid name in entry {i}");
                string name = Encoding.ASCII.GetString(Data, cursor, end - cursor);
                string id = name.Substring(0, 32);
                foreach (char c in id)
                    if (!(c >= '0' && c <= '9' || c >= 'a' && c <= 'f'))
                        throw Invalid($"invalid content ID in entry {i}");
                cursor = end + 1;

                switch (name.Substring(32))
                {
                    case ".ncz" when compressed && metaIndex == -1:
                        if (!ids.Add(id) || length <= 0x4050)
                            throw Invalid($"duplicate content ID or invalid NCZ size for {name}");
                        break;
                    case ".nca" when metaIndex == -1:
                    case ".cnmt.nca" when metaIndex == -1 && i > 0:
                        if (!ids.Add(id) || length < NcaHeaderSize || length % 0x200 != 0)
                            throw Invalid($"duplicate content ID or invalid NCA size for {name}");
                        if (name.EndsWith(".cnmt.nca", StringComparison.Ordinal))
                            metaIndex = i;
                        break;
                    case ".tik" when metaIndex >= 0 && i == metaIndex + 1 && i == count - 2 && length == TicketSize:
                        rightsId = id;
                        break;
                    case ".cert" when id == rightsId && i == count - 1 && length == CertificateSize:
                        break;
                    default:
                        throw Invalid($"unexpected file, size or order in entry {i}");
                }
                root.Files.Add(new FstFile(root, name, position, length, entry, false, i == count - 1));
                position += length;
            }

            // NSFW advances to the NEXT 0x20 boundary even for an already aligned table.
            if (headerSize - cursor != 32 - cursor % 32 || Array.Exists(Data[cursor..], b => b != 0))
                throw Invalid("incorrect PFS0 string table padding");
            if (metaIndex < 0 || position != Size)
                throw Invalid("missing CNMT NCA or trailing data");

            FileSystem = new Fst(root);
            AreaView = AreaFileSystemView.TryBuild(this);
            AreaInfo.SetProperties("Format", "Files");
            AreaInfo.Properties["Format"] = "PFS0";
            AreaInfo.Properties["Files"] = count;
        }

        internal static void ReadFully(Stream stream, byte[] buffer, int offset, int length)
        {
            while (length > 0)
            {
                int read = stream.Read(buffer, offset, length);
                if (read == 0)
                    throw Invalid("unexpected end of package");
                offset += read;
                length -= read;
            }
        }

        private static int ReadInt(byte[] data, int offset) => BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset));
        internal static InvalidDataException Invalid(string reason) => new InvalidDataException($"Standard NSP: {reason}.");
    }
}
