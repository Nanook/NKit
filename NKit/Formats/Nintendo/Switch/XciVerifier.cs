using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using static Nanook.NKit.Nintendo.Switch.StandardXci;

namespace Nanook.NKit.Nintendo.Switch
{
    // Walk the signed HFS0 tree in physical order. HFS0 commonly hashes only
    // the first sector of an NCA, so also hash every byte for its content ID.
    internal sealed class XciVerifier : IDisposable
    {
        private readonly StandardXci _card;
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private readonly IEnumerator<Region> _regions;
        private long _consumed;

        private sealed class Region(long length, byte[] capture = null, byte? fill = null)
        {
            public long Length { get; } = length;
            public byte[] Capture { get; } = capture;
            public byte? Fill { get; } = fill;
        }

        internal sealed class Entry(string name, long offset, long size, int hashSize, byte[] hash)
        {
            public string Name { get; } = name;
            public long Offset { get; } = offset;
            public long Size { get; } = size;
            public int HashSize { get; } = hashSize;
            public byte[] Hash { get; } = hash;
        }

        internal XciVerifier(StandardXci card)
        {
            _card = card;
            _regions = Regions().GetEnumerator();
            if (!_regions.MoveNext())
                throw Invalid("empty partition tree");
        }

        // The header has already been read, checked and cached by StandardXci.
        internal void Append(byte[] buffer, int start, int count)
        {
            while (count > 0)
            {
                if (_card.IntegrityChecked)
                    throw Invalid("trailing data");
                Region region = _regions.Current;
                int take = (int)Math.Min(count, region.Length - _consumed);
                if (region.Fill.HasValue)
                {
                    if (!Filled(buffer.AsSpan(start, take), region.Fill.Value))
                        throw Invalid("modified partition or gamecard padding");
                }
                else if (region.Capture != null)
                    Array.Copy(buffer, start, region.Capture, _consumed, take);
                else
                    _hash.AppendData(buffer, start, take);
                start += take;
                count -= take;
                _consumed += take;
                if (_consumed == region.Length)
                {
                    _consumed = 0;
                    if (!_regions.MoveNext())
                        _card.IntegrityChecked = true;
                }
            }
        }

        internal static List<Entry> ReadRoot(byte[] data, long size, out long validEnd)
        {
            validEnd = PrefixSize + ((long)U32(data, PrefixSize + 0x118) + 1) * Page;
            long secure = PrefixSize + (long)U32(data, PrefixSize + 0x104) * Page;
            var parts = ParseTable(data[(HeaderSize - Page)..], HeaderSize, size);
            string names = string.Join(",", parts.Select(p => p.Name));
            if (names != "update,normal,secure" && names != "update,logo,normal,secure")
                throw Invalid("unexpected root partitions or order");
            Entry last = parts[^1];
            if (last.Offset != secure || validEnd <= secure || validEnd > last.Offset + last.Size)
                throw Invalid("secure partition or valid data boundary disagrees with the signed header");

            return parts;
        }

        private IEnumerable<Region> Regions()
        {
            long cursor = HeaderSize;
            var parts = ReadRoot(_card.Data, _card.Size, out long validEnd);
            foreach (var part in parts)
            {
                if (part.Offset > cursor)
                    yield return new Region(part.Offset - cursor, fill: 0);
                if (part.HashSize % Page != 0 || part.HashSize > 4 * 1024 * 1024 || part.Size % Page != 0)
                    throw Invalid("invalid partition header size");
                byte[] table = new byte[part.HashSize];
                yield return new Region(table.Length, table);
                CheckHash(table, part);
                if (part.Name == "logo")
                {
                    // The root authenticates the entire logo filesystem.
                    if (part.HashSize != part.Size || !table.AsSpan(0, 4).SequenceEqual("HFS0"u8))
                        throw Invalid("invalid logo partition");
                    cursor = part.Offset + part.Size;
                    continue;
                }

                cursor = part.Offset + part.HashSize;
                long end = part.Name == "secure" ? validEnd : part.Offset + part.Size;
                var files = ParseTable(table, cursor, end);
                if (part.Name == "secure" && !files.Any(f => f.Name.EndsWith(".cnmt.nca", StringComparison.Ordinal)))
                    throw Invalid("missing secure content metadata");
                var tickets = new Dictionary<string, byte[]>();
                var certificates = new Dictionary<string, byte[]>();
                foreach (var file in files)
                {
                    if (file.Offset != Align(cursor))
                        throw Invalid("unexpected gap between HFS0 files");
                    if (file.Offset > cursor)
                        yield return new Region(file.Offset - cursor, fill: 0);
                    if (file.HashSize != Page || file.Name.Length < 36 || !IsId(file.Name))
                        throw Invalid("invalid HFS0 file name or hash size");
                    string id = file.Name[..32];
                    switch (file.Name[32..])
                    {
                        case ".nca":
                        case ".cnmt.nca":
                            if (file.Size < StandardNsp.NcaHeaderSize || file.Size % Page != 0)
                                throw Invalid("invalid NCA length");
                            byte[] sector = new byte[Page];
                            yield return new Region(Page, sector);
                            CheckHash(sector, file);
                            _hash.AppendData(sector);
                            yield return new Region(file.Size - Page);
                            if (!NspVerifier.MatchesId(_hash.GetHashAndReset(), file.Name))
                                throw Invalid($"NCA content ID mismatch in {part.Name}");
                            break;
                        case ".tik" when file.Size == StandardNsp.TicketSize:
                            byte[] ticket = new byte[StandardNsp.TicketSize];
                            yield return new Region(ticket.Length, ticket);
                            CheckHash(ticket, file);
                            if (!NspVerifier.MatchesId(ticket.AsSpan(0x2a0, 16), id))
                                throw Invalid("ticket rights ID mismatch");
                            tickets.Add(id, ticket);
                            break;
                        case ".cert" when file.Size == StandardNsp.CertificateSize:
                            byte[] cert = new byte[StandardNsp.CertificateSize];
                            yield return new Region(cert.Length, cert);
                            CheckHash(cert, file);
                            certificates.Add(id, cert);
                            break;
                        default:
                            throw Invalid("unexpected HFS0 member");
                    }
                    cursor = file.Offset + file.Size;
                }
                if (tickets.Count != certificates.Count)
                    throw Invalid("unpaired ticket or certificate");
                foreach (var ticket in tickets)
                {
                    if (!certificates.TryGetValue(ticket.Key, out byte[] cert))
                        throw Invalid("mismatched certificate");
                    NspVerifier.CheckTicket(ticket.Value, cert);
                }
                if (part.Name == "secure" && Align(cursor) != validEnd)
                    throw Invalid("secure data does not end at the signed boundary");
                if (cursor < end)
                    yield return new Region(end - cursor, fill: 0);
                cursor = end;
            }
            if (cursor < _card.Size)
                yield return new Region(_card.Size - cursor, fill: 0xff);
        }

        private static bool IsId(string name)
        {
            for (int i = 0; i < 32; i++)
                if (name[i] is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
                    return false;
            return true;
        }

        internal static long Align(long offset) => (offset + Page - 1) & ~(Page - 1L);

        internal static void CheckHash(byte[] bytes, Entry entry)
        {
            using var sha = SHA256.Create();
            if (!sha.ComputeHash(bytes, 0, entry.HashSize).AsSpan().SequenceEqual(entry.Hash))
                throw Invalid($"HFS0 hash mismatch for {entry.Name}");
        }

        internal static List<Entry> ParseTable(byte[] table, long start, long end)
        {
            if (table.Length < Page || table.Length % Page != 0 || !table.AsSpan(0, 4).SequenceEqual("HFS0"u8)
                || U32(table, 12) != 0 || start < 0 || start > end)
                throw Invalid("invalid HFS0 header");
            uint count = U32(table, 4);
            if (count > (table.Length - 16) / 64)
                throw Invalid("too many HFS0 entries");
            int names = 16 + (int)count * 64;
            if (U32(table, 8) != table.Length - names)
                throw Invalid("incorrect HFS0 string table size");
            var entries = new List<Entry>((int)count);
            var unique = new HashSet<string>(StringComparer.Ordinal);
            int next = names;
            long cursor = start;
            for (int i = 0; i < count; i++)
            {
                int pos = 16 + i * 64;
                long offset = U64(table, pos);
                long size = U64(table, pos + 8);
                uint hashed = U32(table, pos + 20);
                if (offset < cursor - start || offset > end - start || offset % Page != 0 ||
                    size <= 0 || size > end - start - offset || hashed == 0 || hashed > size || hashed > int.MaxValue ||
                    U32(table, pos + 16) != next - names || U64(table, pos + 24) != 0)
                    throw Invalid("invalid HFS0 extent or reserved field");
                int stop = Array.IndexOf(table, (byte)0, next);
                if (stop <= next || stop - next > 64)
                    throw Invalid("invalid HFS0 name");
                string name = Encoding.ASCII.GetString(table, next, stop - next);
                if (!unique.Add(name) || name.Any(c => !((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '.')))
                    throw Invalid("duplicate or unsafe HFS0 name");
                next = stop + 1;
                entries.Add(new Entry(name, start + offset, size, (int)hashed, table[(pos + 32)..(pos + 64)]));
                cursor = start + offset + size;
            }
            if (!Filled(table.AsSpan(next), 0))
                throw Invalid("nonzero HFS0 header padding");
            return entries;
        }

        public void Dispose()
        {
            _regions.Dispose();
            _hash.Dispose();
        }
    }
}
