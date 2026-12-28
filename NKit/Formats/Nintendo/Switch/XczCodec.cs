#if NET8_0_OR_GREATER
using LibHac.Common.Keys;
using LibHac.Fs;
using LibHac.Spl;
using LibHac.Tools.Fs;
using LibHac.Tools.FsSystem;
using LibHac.Tools.FsSystem.NcaUtils;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using static Nanook.NKit.Nintendo.Switch.StandardXci;
using static Nanook.NKit.Nintendo.Switch.XciVerifier;

namespace Nanook.NKit.Nintendo.Switch
{
    // Keep HEAD at 0x100 and all non-secure partitions at their original offsets.
    // The compressed HFS0 tables are indexes only. The signed originals, initial
    // area and whole FullXCI digest live after the last partition.
    internal static class XczCodec
    {
        private static InvalidDataException Error(string reason) => new($"Standard XCZ: {reason}.");

        internal static void Compress(Stream input, StandardXci card, Stream output, byte[] digest, string keys, CancellationToken cancel)
        {
            if (card?.IntegrityChecked != true || input.Length != card.Size || digest?.Length != 32)
                throw Error("compression requires a verified Standard XCI");

            var parts = ReadRoot(card.Data, card.Size, out long validEnd);
            Entry secure = parts[^1];
            byte[] original = ReadTable(input, secure.Offset, secure.HashSize);
            CheckHash(original, secure);
            var files = ParseTable(original, secure.Offset + original.Length, validEnd);
            var keySet = ExternalKeyReader.ReadKeyFile(keys);
            foreach (var file in files)
            {
                if (!file.Name.EndsWith(".tik", StringComparison.Ordinal))
                    continue;
                byte[] ticket = ReadAt(input, file.Offset, StandardNsp.TicketSize);
                keySet.ExternalKeySet.Add(new RightsId(ticket.AsSpan(0x2a0, 16)), new AccessKey(ticket.AsSpan(0x180, 16))).ThrowIfFailure();
            }

            // Validate eligibility and section keys before writing the first frame.
            using var storage = new StreamStorage(input, true);
            var eligible = new HashSet<long>();
            foreach (var file in files)
            {
                cancel.ThrowIfCancellationRequested();
                if (!file.Name.EndsWith(".nca", StringComparison.Ordinal))
                    continue;
                using var part = new SubStorage(storage, file.Offset, file.Size);
                var nca = new Nca(keySet, part);
                if (NszCodec.IsEligible(nca, file.Size, false))
                    eligible.Add(file.Offset);
                bool ticketVerified = NszCodec.ValidateSections(nca, cancel);
                if (nca.Header.HasRightsId && !ticketVerified)
                    throw Error("no encrypted section could verify the ticket");
            }
            if (eligible.Count == 0)
                throw Error("at least one eligible secure NCA is required");

            long start = secure.Offset - PrefixSize;
            byte[] buffer = new byte[131072];
            input.Position = PrefixSize;
            output.Position = 0;
            Copy(input, output, RootOffset, buffer, cancel);
            input.Position = HeaderSize;
            output.Position = RootOffset + Page;
            Copy(input, output, secure.Offset - HeaderSize, buffer, cancel);
            output.Position = start + original.Length;
            byte[] packed = (byte[])original.Clone();
            for (int i = 0; i < files.Count; i++)
            {
                Entry file = files[i];
                long offset = output.Position;
                bool compress = eligible.Contains(file.Offset);
                if (compress)
                {
                    using var part = new SubStorage(storage, file.Offset, file.Size);
                    using var stream = part.AsStream(FileAccess.Read, true);
                    StandardNcz.Write(new Nca(keySet, part), stream, output, cancel);
                }
                else
                {
                    input.Position = file.Offset;
                    Copy(input, output, file.Size, buffer, cancel);
                }
                IndexMember(packed, i, offset - start - packed.Length, output.Position - offset, compress);
                Fill(output, Align(output.Position) - output.Position, 0, buffer, cancel);
            }

            long end = output.Position;
            output.Write(original);
            output.Write(card.Data, 0, InitialSize);
            output.Write(card.Data, HeaderSize - Page, Page);
            output.Write(Footer(digest));
            if (output.Length != output.Position)
                throw Error("unexpected archive length");

            output.Position = start;
            output.Write(packed);
            output.Position = RootOffset;
            output.Write(PackedRoot(card.Data, parts.Count, end - start, packed));
        }

        // Authenticate the original tables before trusting any decompression
        // length. Independently validate the recovered image before exposing it.
        internal static byte[] Expand(Stream input, Stream output, CancellationToken cancel)
        {
            long recovery = input.Length - 3 * Page;
            if (recovery < RootOffset + Page || recovery % Page != 0)
                throw Error("missing or misaligned recovery data");
            byte[] footer = ReadAt(input, input.Length - Page, Page);
            byte[] digest = footer[8..40];
            if (!footer.AsSpan().SequenceEqual(Footer(digest)))
                throw Error("missing or invalid v1 footer");

            byte[] data = new byte[HeaderSize];
            input.Position = recovery;
            input.ReadExactly(data, 0, InitialSize);
            input.ReadExactly(data, HeaderSize - Page, Page);
            input.Position = 0;
            input.ReadExactly(data, PrefixSize, RootOffset);
            long size = PrefixSize + Capacity(data[PrefixSize + 0x10d]);
            ValidatePrefix(data, size);
            var parts = ReadRoot(data, size, out long validEnd);
            Entry secure = parts[^1];
            long start = secure.Offset - PrefixSize;
            long end = recovery - secure.HashSize;
            if (end < start + secure.HashSize)
                throw Error("truncated secure partition");

            byte[] original = ReadTable(input, end, secure.HashSize);
            CheckHash(original, secure);
            var files = ParseTable(original, secure.Offset + original.Length, validEnd);
            byte[] packed = ReadTable(input, start, secure.HashSize);
            var members = ParseTable(packed, start + packed.Length, end);
            if (members.Count != files.Count ||
                !ReadAt(input, RootOffset, Page).AsSpan().SequenceEqual(PackedRoot(data, parts.Count, end - start, packed)))
                throw Error("incorrect compressed root or member count");

            byte[] expected = (byte[])original.Clone();
            long cursor = start + packed.Length;
            bool hasFrame = false;
            for (int i = 0; i < files.Count; i++)
            {
                cancel.ThrowIfCancellationRequested();
                Entry member = members[i];
                bool compressed = member.Name.EndsWith(".ncz", StringComparison.Ordinal);
                if (compressed)
                {
                    if (!files[i].Name.EndsWith(".nca", StringComparison.Ordinal) || files[i].Size <= StandardNcz.HeaderSize ||
                        member.Size <= StandardNcz.HeaderSize)
                        throw Error("invalid NCZ member");
                    hasFrame = true;
                }
                if (member.Offset != cursor || (!compressed && member.Size != files[i].Size))
                    throw Error("invalid compressed member layout");
                IndexMember(expected, i, cursor - start - packed.Length, member.Size, compressed);
                long memberEnd = cursor + member.Size;
                cursor = Align(memberEnd);
                if (cursor > memberEnd && !Filled(ReadAt(input, memberEnd, (int)(cursor - memberEnd)), 0))
                    throw Error("nonzero secure member padding");
            }
            if (!hasFrame || cursor != end || !expected.AsSpan().SequenceEqual(packed))
                throw Error("incorrect secure HFS0 index");

            byte[] buffer = new byte[131072];
            output.Write(data);
            input.Position = RootOffset + Page;
            Copy(input, output, secure.Offset - HeaderSize, buffer, cancel);
            output.Write(original);
            using var storage = new StreamStorage(input, true);
            for (int i = 0; i < files.Count; i++)
            {
                Entry member = members[i];
                Entry file = files[i];
                Fill(output, file.Offset - output.Position, 0, buffer, cancel);
                if (member.Name.EndsWith(".ncz", StringComparison.Ordinal))
                {
                    using var part = new SubStorage(storage, member.Offset, member.Size);
                    using var stream = part.AsStream(FileAccess.Read, true);
                    StandardNcz.Read(stream, output, file.Size, cancel);
                }
                else
                {
                    input.Position = member.Offset;
                    Copy(input, output, file.Size, buffer, cancel);
                }
            }
            Fill(output, validEnd - output.Position, 0, buffer, cancel);
            Fill(output, size - output.Position, 0xff, buffer, cancel);
            output.Position = 0;
            SwitchArchive.VerifyCopy(output, size, digest, "restored FullXCI", cancel);
            return digest;
        }

        internal static byte[] Footer(byte[] digest)
        {
            byte[] footer = new byte[Page];
            "NKITXCZ1"u8.CopyTo(footer);
            digest.CopyTo(footer, 8);
            return footer;
        }

        private static byte[] PackedRoot(byte[] data, int count, long length, byte[] packed)
        {
            byte[] root = data[(HeaderSize - Page)..];
            int pos = 16 + (count - 1) * 64;
            BinaryPrimitives.WriteInt64LittleEndian(root.AsSpan(pos + 8), length);
            SHA256.HashData(packed, root.AsSpan(pos + 32, 32));
            return root;
        }

        // The first page of an NCZ is unchanged, so its HFS0 hash is unchanged.
        internal static void IndexMember(byte[] table, int index, long offset, long size, bool compressed)
        {
            int pos = 16 + index * 64;
            BinaryPrimitives.WriteInt64LittleEndian(table.AsSpan(pos), offset);
            BinaryPrimitives.WriteInt64LittleEndian(table.AsSpan(pos + 8), size);
            if (compressed)
            {
                int name = table.Length - (int)U32(table, 8) + (int)U32(table, pos + 16);
                table[Array.IndexOf(table, (byte)0, name) - 1] = (byte)'z';
            }
        }

        private static byte[] ReadTable(Stream input, long offset, int length)
        {
            if (length % Page != 0 || length > 4 * 1024 * 1024)
                throw Error("invalid secure header size");
            return ReadAt(input, offset, length);
        }

        private static byte[] ReadAt(Stream input, long offset, int length)
        {
            input.Position = offset;
            byte[] data = new byte[length];
            input.ReadExactly(data);
            return data;
        }

        private static void Copy(Stream input, Stream output, long length, byte[] buffer, CancellationToken cancel)
        {
            while (length > 0)
            {
                cancel.ThrowIfCancellationRequested();
                int count = (int)Math.Min(length, buffer.Length);
                input.ReadExactly(buffer, 0, count);
                output.Write(buffer, 0, count);
                length -= count;
            }
        }

        private static void Fill(Stream output, long length, byte value, byte[] buffer, CancellationToken cancel)
        {
            if (length < 0)
                throw Error("overlapping card data");
            buffer.AsSpan(0, (int)Math.Min(length, buffer.Length)).Fill(value);
            while (length > 0)
            {
                cancel.ThrowIfCancellationRequested();
                int count = (int)Math.Min(length, buffer.Length);
                output.Write(buffer, 0, count);
                length -= count;
            }
        }
    }
}
#endif
