#if NET8_0_OR_GREATER
using LibHac.Fs;
using LibHac.Tools.FsSystem.NcaUtils;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using ZstdSharp;
using ZstdSharp.Unsafe;
using static Nanook.NKit.Nintendo.Switch.StandardNsz;

namespace Nanook.NKit.Nintendo.Switch
{
    internal static class StandardNcz
    {
        internal const int HeaderSize = 0x4000;
        private const int ChunkSize = 0x8000;
        private const int MaxSections = 65536;
        private static ReadOnlySpan<byte> Marker => [0x4e, 0x53, 0x46, 0x57, 1, 5, 7, 19];

        internal readonly record struct Section(long Offset, long Size, byte[] Key, ulong Counter);

        internal static void Write(Nca nca, Stream source, Stream output, CancellationToken cancel)
        {
            using var plain = nca.OpenDecryptedNca();
            var sections = new List<Section>();
            for (int i = 0; i < 4; i++)
            {
                if (!nca.Header.IsSectionEnabled(i))
                    continue;
                long start = nca.Header.GetSectionStartOffset(i);
                long end = nca.Header.GetSectionEndOffset(i);
                if (end <= HeaderSize)
                    continue;
                var header = nca.GetFsHeader(i);
                if (header.EncryptionType == NcaEncryptionType.None)
                    AddRange(sections, start, end, null, 0);
                else if (header.EncryptionType is NcaEncryptionType.AesCtr or NcaEncryptionType.AesCtrEx)
                {
                    byte[] key = nca.Header.HasRightsId ? nca.GetDecryptedTitleKey() : nca.GetDecryptedKey(2);
                    if (header.EncryptionType == NcaEncryptionType.AesCtrEx)
                        AddPatchRanges(sections, plain, start, end, key, header, cancel);
                    else
                        AddRange(sections, start, end, key, header.Counter);
                }
                else
                    throw Invalid("unsupported NCZ section type");
            }
            sections.Sort((a, b) => a.Offset.CompareTo(b.Offset));
            byte[] buffer = new byte[ChunkSize];
            source.ReadExactly(buffer, 0, HeaderSize);
            output.Write(buffer, 0, HeaderSize);
            WriteSections(output, sections, nca.Header.NcaSize);
            using var encoder = Encoder(output);
            for (long offset = HeaderSize; offset < nca.Header.NcaSize;)
            {
                cancel.ThrowIfCancellationRequested();
                int count = (int)Math.Min(buffer.Length, nca.Header.NcaSize - offset);
                plain.Read(offset, buffer.AsSpan(0, count)).ThrowIfFailure();
                encoder.Write(buffer, 0, count);
                offset += count;
            }
        }

        private static void AddRange(List<Section> sections, long start, long end, byte[] key, ulong counter)
        {
            start = Math.Max(start, HeaderSize);
            if (start >= end || sections.Count >= MaxSections)
                throw Invalid("invalid NCZ range");
            sections.Add(new Section(start, end - start, key, counter));
        }

        // Patch NCAs can change the CTR generation within a section. LibHac
        // supplies the decoded bucket tree. Its own metadata uses the parent IV.
        private static void AddPatchRanges(List<Section> sections, IStorage plain, long start, long end, byte[] key,
            NcaFsHeader header, CancellationToken cancel)
        {
            var patch = header.GetPatchInfo();
            int entries = BinaryPrimitives.ReadInt32LittleEndian(patch.EncryptionTreeHeader[8..]);
            if (entries == 0)
            {
                AddRange(sections, start, end, key, header.Counter);
                return;
            }
            if (entries < 0 || entries > MaxSections || patch.EncryptionTreeOffset < 0 ||
                patch.EncryptionTreeOffset > end - start || patch.EncryptionTreeSize > end - start - patch.EncryptionTreeOffset)
                throw Invalid("invalid patch encryption tree");
            const int nodeSize = 0x4000;
            long node = LibHac.FsSystem.BucketTree.QueryNodeStorageSize(nodeSize, 16, entries);
            byte[] block = new byte[nodeSize];
            long cursor = 0;
            while (entries > 0)
            {
                cancel.ThrowIfCancellationRequested();
                if (node > patch.EncryptionTreeSize - nodeSize)
                    throw Invalid("truncated patch encryption tree");
                plain.Read(start + patch.EncryptionTreeOffset + node, block).ThrowIfFailure();
                int count = BinaryPrimitives.ReadInt32LittleEndian(block.AsSpan(4));
                long limit = BinaryPrimitives.ReadInt64LittleEndian(block.AsSpan(8));
                if (count < 1 || count > entries || count >= nodeSize / 16 || limit > patch.EncryptionTreeOffset)
                    throw Invalid("invalid patch bucket");
                for (int i = 1; i <= count; i++)
                {
                    var entry = block.AsSpan(i * 16);
                    long offset = BinaryPrimitives.ReadInt64LittleEndian(entry);
                    long next = i == count ? limit : BinaryPrimitives.ReadInt64LittleEndian(entry[16..]);
                    if (offset != cursor || next <= offset || next > limit || entry[8] != 0)
                        throw Invalid("unsupported patch range");
                    ulong counter = (header.Counter & 0xffffffff00000000UL) | BinaryPrimitives.ReadUInt32LittleEndian(entry[12..]);
                    if (start + next > HeaderSize)
                        AddRange(sections, start + offset, start + next, key, counter);
                    cursor = next;
                }
                node += nodeSize;
                entries -= count;
            }
            AddRange(sections, start + cursor, end, key, header.Counter);
        }

        internal static CompressionStream Encoder(Stream output)
        {
            var encoder = new CompressionStream(output, 19, leaveOpen: true);
            encoder.SetParameter(ZSTD_cParameter.ZSTD_c_nbWorkers, 0);
            return encoder;
        }

        internal static void WriteSections(Stream output, IReadOnlyList<Section> sections, long size)
        {
            ValidateRanges(sections, size);
            Span<byte> record = stackalloc byte[64];
            output.Write("NCZSECTN"u8);
            BinaryPrimitives.WriteInt64LittleEndian(record, sections.Count);
            output.Write(record[..8]);
            foreach (var section in sections)
            {
                record.Clear();
                BinaryPrimitives.WriteInt64LittleEndian(record, section.Offset);
                BinaryPrimitives.WriteInt64LittleEndian(record[8..], section.Size);
                BinaryPrimitives.WriteInt64LittleEndian(record[16..], section.Key == null ? 1 : 3);
                Marker.CopyTo(record[24..]);
                if (section.Key != null)
                {
                    section.Key.CopyTo(record[32..48]);
                    BinaryPrimitives.WriteUInt64BigEndian(record[48..], section.Counter);
                }
                output.Write(record);
            }
        }

        private static void ValidateRanges(IReadOnlyList<Section> sections, long size)
        {
            if (sections.Count is < 1 or > MaxSections)
                throw Invalid("invalid NCZ section count");
            long offset = HeaderSize;
            foreach (var section in sections)
            {
                if (section.Offset != offset || section.Size <= 0 || section.Size > size - offset || section.Size % 16 != 0)
                    throw Invalid($"expected NCZ offset {offset}, found {section.Offset} with size {section.Size} in {size} bytes");
                offset += section.Size;
            }
            if (offset != size)
                throw Invalid("incomplete NCZ section table");
        }

        internal static void Read(Stream source, Stream output, long size, CancellationToken cancel)
        {
            byte[] buffer = new byte[ChunkSize];
            source.ReadExactly(buffer, 0, HeaderSize);
            output.Write(buffer, 0, HeaderSize);
            Span<byte> record = stackalloc byte[64];
            source.ReadExactly(record[..16]);
            long count = BinaryPrimitives.ReadInt64LittleEndian(record[8..]);
            if (!record[..8].SequenceEqual("NCZSECTN"u8) || count is < 1 or > MaxSections || count > (source.Length - source.Position) / 64)
                throw Invalid("invalid solid NCZ header");
            var sections = new Section[count];
            for (int i = 0; i < count; i++)
            {
                source.ReadExactly(record);
                long type = BinaryPrimitives.ReadInt64LittleEndian(record[16..]);
                if (type is not (1 or 3) || !record[24..32].SequenceEqual(Marker) ||
                    record[(type == 1 ? 32 : 56)..].IndexOfAnyExcept((byte)0) >= 0)
                    throw Invalid("invalid Standard NSZ v1 section");
                sections[i] = new Section(BinaryPrimitives.ReadInt64LittleEndian(record),
                    BinaryPrimitives.ReadInt64LittleEndian(record[8..]), type == 3 ? record[32..48].ToArray() : null,
                    BinaryPrimitives.ReadUInt64BigEndian(record[48..]));
            }
            ValidateRanges(sections, size);

            using var decoder = new DecompressionStream(source, leaveOpen: true);
            decoder.SetParameter(ZSTD_dParameter.ZSTD_d_windowLogMax, 27);
            Span<byte> iv = stackalloc byte[16];
            byte[] encrypted = new byte[ChunkSize];
            foreach (var section in sections)
            {
                BinaryPrimitives.WriteUInt64BigEndian(iv, section.Counter);
                for (long offset = 0; offset < section.Size;)
                {
                    cancel.ThrowIfCancellationRequested();
                    int bytes = (int)Math.Min(buffer.Length, section.Size - offset);
                    decoder.ReadExactly(buffer, 0, bytes);
                    if (section.Key == null)
                        output.Write(buffer, 0, bytes);
                    else
                    {
                        BinaryPrimitives.WriteUInt64BigEndian(iv[8..], (ulong)(section.Offset + offset) / 16);
                        LibHac.Crypto.Aes.EncryptCtr128(buffer.AsSpan(0, bytes), encrypted.AsSpan(0, bytes), section.Key, iv);
                        output.Write(encrypted, 0, bytes);
                    }
                    offset += bytes;
                }
            }
            if (decoder.ReadByte() != -1)
                throw Invalid("trailing data in compressed payload");
        }
    }
}
#endif
