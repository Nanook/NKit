using Nanook.GrindCore;
using Nanook.NKit.Steps.Shared;
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;

namespace Nanook.NKit.Chd
{
    /// <summary>
    /// Writes a CHD V5 file to a seekable stream using GrindCore for per-hunk compression,
    /// following the same parallel pipeline pattern as <c>ConvertIsoCsoZsoStep</c>.
    ///
    /// Config string syntax: chd[:codecs[:level[:hunksize[:parallelism]]]]
    /// Codec names match chdman FourCC names (comma-separated, up to 4).
    /// E.g. "chd", "chd:lzma,zlib", "chd:lzma,zlib:9:4kb:8"
    ///
    /// Level is NKit-normalised (0–9) and mapped per codec:
    ///   lzma → GrindCore LZMA level 1–9 (0→1 … 9→9)
    ///   zlib → GrindCore Deflate level 0–9 (direct)
    ///   zstd → ZStd level 1–19 (0→1, 9→19)
    ///   huff / flac / cdXX → not yet supported by GrindCore; slot uses Copy (never wins)
    ///
    /// Each <see cref="HunkBuffer"/> slot carries its own <see cref="CompressionBlock"/>
    /// instances so worker threads never share state.
    /// </summary>
    internal sealed class ChdWriter : IDisposable
    {
        // ── CHD V5 format constants ───────────────────────────────────────────────────
        private static readonly byte[] _MagicBytes = new byte[]
            { 0x4D, 0x43, 0x6F, 0x6D, 0x70, 0x72, 0x48, 0x44 }; // "MComprHD"
        private const uint _HeaderSize   = 124;
        private const uint _Version      = 5;
        private const uint _DefaultHunk  = 4096; // chdman createraw default
        private const uint _DefaultUnit  = 512;

        // NKit header is embedded immediately after the CHD V5 header (at offset 0x7C),
        // in a fixed-size zero-padded slot.  The first hunk starts at 0x7C + NkitSlotSize.
        // chdman and MAME are unaffected because they use mapoffset and per-hunk absolute
        // file offsets; they never assume hunk data starts at exactly 0x7C.
        internal const int NkitSlotSize = 512;

        // FourCC values stored in the header's compressor[0..3] fields
        internal const uint FourCcLzma = 0x6C7A6D61; // "lzma"
        internal const uint FourCcZlib = 0x7A6C6962; // "zlib"
        internal const uint FourCcZstd = 0x7A737464; // "zstd"
        internal const uint FourCcHuff = 0x68756666; // "huff" — read-supported but no GrindCore encoder
        internal const uint FourCcFlac = 0x666C6163; // "flac" — read-supported but no GrindCore encoder
        internal const uint FourCcNone = 0x00000000;

        // ── Codec / FourCC / algorithm helpers ────────────────────────────────────────

        /// <summary>
        /// Maps a codec name and NKit 0–9 level to a GrindCore algorithm + CompressionOptions.
        /// Returns <c>CompressionAlgorithm.Copy</c> for unsupported codecs (huff, flac, cdXX)
        /// so those slots never win the compression election.
        /// </summary>
        private static void resolveCodec(
            string codecName, int nkitLevel, int hunkBytes,
            out uint fourCC,
            out CompressionAlgorithm algo,
            out CompressionOptions opts)
        {
            switch (codecName.ToLowerInvariant())
            {
                case "lzma":
                    fourCC = FourCcLzma;
                    algo   = CompressionAlgorithm.Lzma;
                    // 0–9 → GrindCore LZMA level 1–9
                    int lzmaLvl = Math.Max(1, nkitLevel);
                    opts = new CompressionOptions { BlockSize = hunkBytes, Type = (CompressionType)lzmaLvl };
                    break;

                case "zlib":
                    fourCC = FourCcZlib;
                    algo   = CompressionAlgorithm.Deflate;
                    // 0–9 → zlib level 0–9 (direct)
                    opts = new CompressionOptions { BlockSize = hunkBytes, Type = (CompressionType)nkitLevel };
                    break;

                case "zstd":
                    fourCC = FourCcZstd;
                    algo   = CompressionAlgorithm.ZStd;
                    // 0–9 → ZStd 1–19 (linear interpolation: 0→1, 9→19)
                    int zstdLvl = 1 + (nkitLevel * 2);
                    opts = new CompressionOptions { BlockSize = hunkBytes, Type = (CompressionType)zstdLvl };
                    break;

                default:
                    // huff, flac, cdlz, cdzl, cdfl, none, or unknown
                    // Use FourCC 0 → header slot unused; CopyBlock always loses the < hunkBytes test
                    fourCC = FourCcNone;
                    algo   = CompressionAlgorithm.Copy;
                    opts   = new CompressionOptions { BlockSize = hunkBytes };
                    break;
            }
        }

        // ── Per-slot buffer ───────────────────────────────────────────────────────────

        private sealed class HunkBuffer
        {
            internal byte[]             Raw;
            internal byte[][]           Compressed;      // one slot per codec
            internal int[]              CompressedLen;
            internal ushort             Crc16;
            internal int                BestCodecIdx;    // -1 → COMPRESSION_NONE
            internal int                BestLen;
            internal int                RealDataLen;
            internal CompressionBlock[] Compressors;     // per-slot; thread-safe
            internal uint               RawCrc32;        // CRC32 of Raw[0..hunkBytes]; dedup key
        }

        // ── Per-hunk map state ─────────────────────────────────────────────────────────

        private struct HunkEntry
        {
            internal long               FileOffset;
            internal int                StoredSize;
            internal ushort             Crc16;
            internal ChdCompressionType CompType;
            internal int                SelfIndex;  // referenced hunk index (COMPRESSION_SELF only)
        }

        // ── Metadata entry ─────────────────────────────────────────────────────────────

        private struct MetaEntry
        {
            internal uint   Tag;
            internal byte   Flags;    // 0x01 = CHD_MDFLAGS_CHECKSUM → data hashed into sha1
            internal byte[] Data;     // null-terminated ASCII (or binary)
        }

        // ── Instance fields ───────────────────────────────────────────────────────────

        private readonly Stream    _output;
        private readonly long      _imageSize;
        private readonly int       _hunkBytes;
        private readonly uint      _unitBytes;
        private readonly uint[]    _codecFourCCs; // 4 slots; slot matches COMPRESSION_TYPE_N
        private readonly int       _level;
        private readonly int       _parallelism;

        private readonly byte[]               _accumBuf;
        private int                           _accumPos;
        private long                          _firstHunkOffset;
        private long                          _totalBytesWritten; // tracks actual data passed to WriteData

        private readonly List<HunkEntry>      _entries = new List<HunkEntry>();
        // Dedup: maps CRC32 of raw hunk bytes to the first occurrence's index in _entries.
        // On a CRC32 hit the CRC16 is also checked to avoid the 1-in-4B false-positive rate.
        private readonly Dictionary<uint, int> _crc32ToHunkIndex = new Dictionary<uint, int>();
        private readonly IncrementalHash      _sha1;
        private readonly CircularSequenceQueue<HunkBuffer> _queue;
        private readonly List<MetaEntry>      _pendingMeta = new List<MetaEntry>();

        private bool _completed;
        private bool _disposed;

        // ── Construction ──────────────────────────────────────────────────────────────

        internal ChdWriter(
            Stream    output,
            long      imageSize,
            uint      hunkBytes    = _DefaultHunk,
            uint      unitBytes    = _DefaultUnit,
            string[]  codecNames   = null,  // chdman-style FourCC names (lzma, zlib, zstd, …)
            int       level        = 5,     // NKit 0–9
            int       parallelism  = 4)
        {
            this._output      = output;
            this._imageSize   = imageSize;
            this._hunkBytes   = (int)hunkBytes;
            this._unitBytes   = unitBytes;
            this._level       = level;
            this._parallelism = Math.Max(1, parallelism);
            this._sha1        = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            this._accumBuf    = new byte[this._hunkBytes];

            if (codecNames == null || codecNames.Length == 0)
                codecNames = new string[] { "lzma", "zlib" };

            // Build the 4-slot FourCC array for the header (pad with 0)
            this._codecFourCCs = new uint[4];
            for (int i = 0; i < 4; i++)
            {
                if (i < codecNames.Length)
                {
                    resolveCodec(codecNames[i], level, this._hunkBytes,
                        out this._codecFourCCs[i], out _, out _);
                }
                // else stays 0 (CHD_CODEC_NONE)
            }

            // Pool: parallelism + 2 (matches CSO/ZSO sizing)
            int slotCount = this._parallelism + 2;
            HunkBuffer[] pool = new HunkBuffer[slotCount];
            for (int i = 0; i < slotCount; i++)
                pool[i] = this.createSlot(codecNames);

            this._queue = new CircularSequenceQueue<HunkBuffer>(
                pool,
                b => this.hunkCompress(b),
                b => this.hunkWrite(b));

            this.writePlaceholderHeader();
            // Reserve the NKit header slot immediately after the CHD V5 header.
            // The slot is zero-padded; PatchNkitHeader() fills it before the stream is piped.
            this._output.Write(new byte[NkitSlotSize], 0, NkitSlotSize);
            this._firstHunkOffset = this._output.Position; // = 0x7C + NkitSlotSize
        }

        // ── Public API ────────────────────────────────────────────────────────────────

        internal void WriteData(byte[] data, int offset, int size)
        {
            this._totalBytesWritten += size;
            while (size > 0)
            {
                int take = Math.Min(size, this._hunkBytes - this._accumPos);
                Array.Copy(data, offset, this._accumBuf, this._accumPos, take);
                this._accumPos += take;
                offset         += take;
                size           -= take;

                if (this._accumPos == this._hunkBytes)
                    this.submitHunk(false);
            }
        }

        internal void Complete()
        {
            if (this._completed)
                return;
            this._completed = true;

            if (this._accumPos > 0)
            {
                Array.Clear(this._accumBuf, this._accumPos, this._hunkBytes - this._accumPos);
                this.submitHunk(true);
            }

            this._queue.Complete();

            byte[] rawSha1  = this._sha1.GetHashAndReset();
            long   mapOffset = this._output.Position;
            this.writeMap();



            // Write queued metadata entries (CHT2 tracks, NKIT header, etc.)
            long   metaOffset   = 0;
            byte[] combinedSha1 = rawSha1; // sha1 == rawsha1 when there are no CHECKSUM-flagged entries
            if (this._pendingMeta.Count > 0)
            {
                metaOffset   = this._output.Position;
                combinedSha1 = this.writeMetadataChain(rawSha1);
            }

            this.patchHeader(mapOffset, metaOffset, rawSha1, combinedSha1);
        }

        /// <summary>
        /// Queues a metadata entry to be written after the compressed map.
        /// Entries are written in the order they are added.
        /// </summary>
        /// <param name="tag">4-byte FourCC tag (big-endian uint).</param>
        /// <param name="flags">0x01 = CHD_MDFLAGS_CHECKSUM — entry data participates in the combined sha1.</param>
        /// <param name="data">Entry payload (null-terminated ASCII for text entries, or binary).</param>
        internal void AddMetadataEntry(uint tag, byte flags, byte[] data)
        {
            MetaEntry e;
            e.Tag   = tag;
            e.Flags = flags;
            e.Data  = data ?? Array.Empty<byte>();
            this._pendingMeta.Add(e);
        }

        public void Dispose()
        {
            if (this._disposed)
                return;
            this._disposed = true;
            try { this._queue?.Dispose(); } catch { }
            try { this._sha1?.Dispose();  } catch { }
        }

        // ── Slot creation ─────────────────────────────────────────────────────────────

        private HunkBuffer createSlot(string[] codecNames)
        {
            HunkBuffer b = new HunkBuffer();
            b.Raw            = new byte[this._hunkBytes];
            b.Compressed     = new byte[4][];
            b.CompressedLen  = new int[4];
            b.Compressors    = new CompressionBlock[4];

            for (int i = 0; i < 4; i++)
            {
                CompressionAlgorithm algo;
                CompressionOptions   opts;
                uint                 fourCC;

                if (i < codecNames.Length)
                    resolveCodec(codecNames[i], this._level, this._hunkBytes, out fourCC, out algo, out opts);
                else
                {
                    fourCC = FourCcNone;
                    algo   = CompressionAlgorithm.Copy;
                    opts   = new CompressionOptions { BlockSize = this._hunkBytes };
                }

                b.Compressors[i] = CompressionBlockFactory.Create(algo, opts);

                // Allocate the output buffer using RequiredCompressOutputSize so the native
                // compressor never overflows it on incompressible blocks.  For 1 MB ZStd the
                // bound is ~1,056,896 bytes — 8 KB larger than hunkBytes itself.
                int compBound = b.Compressors[i].RequiredCompressOutputSize;
                b.Compressed[i] = new byte[compBound > this._hunkBytes ? compBound : this._hunkBytes];
            }

            return b;
        }

        // ── Producer ──────────────────────────────────────────────────────────────────

        private void submitHunk(bool isLast)
        {
            HunkBuffer b = this._queue.FillItem;
            Array.Copy(this._accumBuf, 0, b.Raw, 0, this._hunkBytes);
            b.RealDataLen  = isLast ? this._accumPos : this._hunkBytes;
            this._queue.ItemComplete();
            this._accumPos = 0;
        }

        // ── Parallel worker ───────────────────────────────────────────────────────────

        private void hunkCompress(HunkBuffer b)
        {
            b.Crc16        = CRC16.calc(b.Raw, this._hunkBytes);
            b.RawCrc32     = CRC.CalculateDigest(b.Raw, 0, (uint)this._hunkBytes);
            b.BestCodecIdx = -1;
            int bestLen    = int.MaxValue;

            for (int i = 0; i < 4; i++)
            {
                b.CompressedLen[i] = b.Compressed[i].Length;
                bool ok = b.Compressors[i].Compress(
                    b.Raw, 0, this._hunkBytes,
                    b.Compressed[i], 0, ref b.CompressedLen[i]) == CompressionResultCode.Success;

                if (ok && b.CompressedLen[i] < this._hunkBytes && b.CompressedLen[i] < bestLen)
                {
                    bestLen        = b.CompressedLen[i];
                    b.BestCodecIdx = i;
                    b.BestLen      = bestLen;
                }
            }
        }

        // ── Serial consumer ───────────────────────────────────────────────────────────

        private void hunkWrite(HunkBuffer b)
        {
            // rawSha1 must include every logical hunk's data, even self-referencing ones.
            this._sha1.AppendData(b.Raw, 0, b.RealDataLen);

            HunkEntry entry;
            entry.Crc16      = b.Crc16;
            entry.SelfIndex  = -1;

            // Dedup: check if an earlier hunk has the same content (CRC32 + CRC16 double-check)
            if (this._crc32ToHunkIndex.TryGetValue(b.RawCrc32, out int candidateIdx)
                && this._entries[candidateIdx].Crc16 == b.Crc16)
            {
                // Identical hunk — point to the first occurrence; no data written to file.
                entry.FileOffset = 0; // unused for COMPRESSION_SELF
                entry.StoredSize = 0;
                entry.CompType   = ChdCompressionType.COMPRESSION_SELF;
                entry.SelfIndex  = candidateIdx;
            }
            else
            {
                entry.FileOffset = this._output.Position;

                if (b.BestCodecIdx >= 0)
                {
                    this._output.Write(b.Compressed[b.BestCodecIdx], 0, b.BestLen);
                    entry.CompType   = (ChdCompressionType)b.BestCodecIdx;
                    entry.StoredSize = b.BestLen;
                }
                else
                {
                    this._output.Write(b.Raw, 0, this._hunkBytes);
                    entry.CompType   = ChdCompressionType.COMPRESSION_NONE;
                    entry.StoredSize = this._hunkBytes;
                }

                // Record the first occurrence of this content for future dedup lookups.
                this._crc32ToHunkIndex[b.RawCrc32] = this._entries.Count;
            }

            this._entries.Add(entry);
        }

        // ── Metadata chain writing ────────────────────────────────────────────────────

        /// <summary>
        /// Writes the NKit header bytes into the reserved slot at file offset 0x7C
        /// (immediately after the CHD V5 header). The slot is <see cref="NkitSlotSize"/>
        /// bytes; bytes beyond <paramref name="nkitBytes"/>.Length are left as zeros.
        /// Must be called before <see cref="Complete"/>.
        /// </summary>
        internal void PatchNkitHeader(byte[] nkitBytes)
        {
            if (nkitBytes == null || nkitBytes.Length == 0)
                return;
            if (nkitBytes.Length > NkitSlotSize)
                throw new HandledException($"NKit header ({nkitBytes.Length} bytes) exceeds reserved slot ({NkitSlotSize} bytes)");

            long saved = this._output.Position;
            this._output.Seek(_HeaderSize, SeekOrigin.Begin); // 0x7C
            this._output.Write(nkitBytes, 0, nkitBytes.Length);
            this._output.Seek(saved, SeekOrigin.Begin);
        }

        /// <summary>
        /// Appends a CHD metadata entry to the pending chain (e.g. CHT2 for CD tracks).
        /// The NKIT entry is no longer stored here — use <see cref="PatchNkitHeader"/> instead.
        /// </summary>
        private byte[] writeMetadataChain(byte[] rawSha1)
        {
            // Pre-compute file offsets so we can fill nextOffset in each entry header.
            long[] offsets = new long[this._pendingMeta.Count];
            long pos = this._output.Position;
            for (int i = 0; i < this._pendingMeta.Count; i++)
            {
                offsets[i] = pos;
                pos += 16 + this._pendingMeta[i].Data.Length;
            }

            List<byte[]> checksumHashes = new List<byte[]>();

            for (int i = 0; i < this._pendingMeta.Count; i++)
            {
                MetaEntry entry     = this._pendingMeta[i];
                long      nextOff   = (i + 1 < this._pendingMeta.Count) ? offsets[i + 1] : 0;
                uint      combined  = ((uint)entry.Flags << 24) | (uint)entry.Data.Length;

                byte[] hdr = new byte[16];
                writeU32BE(hdr, 0, entry.Tag);
                writeU32BE(hdr, 4, combined);
                writeU64BE(hdr, 8, (ulong)nextOff);
                this._output.Write(hdr, 0, 16);
                this._output.Write(entry.Data, 0, entry.Data.Length);

                // If CHECKSUM flag: build the 24-byte metaHash = tag(4) + SHA1(data)(20)
                if ((entry.Flags & 0x01) != 0)
                {
                    byte[] metaHash = new byte[24];
                    writeU32BE(metaHash, 0, entry.Tag);
                    using (SHA1 sha = SHA1.Create())
                    {
                        byte[] dataHash = sha.ComputeHash(entry.Data);
                        Array.Copy(dataHash, 0, metaHash, 4, 20);
                    }
                    checksumHashes.Add(metaHash);
                }
            }

            if (checksumHashes.Count == 0)
                return rawSha1; // sha1 == rawsha1 when no CHECKSUM entries

            // Sort metaHashes lexicographically then compute combined SHA-1 (matches MAME)
            checksumHashes.Sort(byteArrayCompare);

            using (SHA1 sha1Total = SHA1.Create())
            {
                sha1Total.TransformBlock(rawSha1, 0, rawSha1.Length, null, 0);
                foreach (byte[] h in checksumHashes)
                    sha1Total.TransformBlock(h, 0, h.Length, null, 0);
                sha1Total.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                return sha1Total.Hash;
            }
        }

        private static int byteArrayCompare(byte[] a, byte[] b)
        {
            int len = Math.Min(a.Length, b.Length);
            for (int i = 0; i < len; i++)
            {
                if (a[i] != b[i])
                    return a[i].CompareTo(b[i]);
            }
            return a.Length.CompareTo(b.Length);
        }

        // ── Map writing ───────────────────────────────────────────────────────────────

        private void writeMap()
        {
            int numHunks = this._entries.Count;
            if (numHunks == 0)
                return;

            byte lengthBits = bitsNeeded((uint)this._hunkBytes);
            byte selfBits   = bitsNeeded((uint)numHunks);
            byte parentBits = 0;

            byte[] rawmap = this.buildRawmap(numHunks);
            ushort mapcrc = CRC16.calc(rawmap, rawmap.Length);

            byte[] mapBits = this.buildMapBitstream(numHunks, lengthBits, selfBits, parentBits);
            uint   mapLen  = (uint)mapBits.Length;

            byte[] subHdr = new byte[16];
            writeU32BE(subHdr, 0, mapLen);
            writeU48BE(subHdr, 4, this._firstHunkOffset);
            writeU16BE(subHdr, 10, mapcrc);
            subHdr[12] = lengthBits;
            subHdr[13] = selfBits;
            subHdr[14] = parentBits;
            subHdr[15] = 0;

            this._output.Write(subHdr, 0, 16);
            this._output.Write(mapBits, 0, mapBits.Length);
        }

        private byte[] buildRawmap(int numHunks)
        {
            byte[] rawmap = new byte[numHunks * 12];
            long offset   = this._firstHunkOffset;

            for (int i = 0; i < numHunks; i++)
            {
                HunkEntry e = this._entries[i];
                int b = i * 12;
                rawmap[b] = (byte)e.CompType;
                if (e.CompType == ChdCompressionType.COMPRESSION_SELF)
                {
                    // For self-reference blocks: offset field holds the referenced hunk index;
                    // size is 0; file offset does NOT advance (no data written for this hunk).
                    // CRC16 must be 0 — it is not encoded in the compressed bitstream, so the
                    // reconstructed rawmap always has 0 here.  Writing the real CRC16 would cause
                    // a rawmap-CRC16 mismatch on every read (and chdman "Decompression error").
                    writeU24BE(rawmap, b + 1, 0);
                    writeU48BE(rawmap, b + 4, e.SelfIndex);
                    writeU16BE(rawmap, b + 10, 0);
                }
                else
                {
                    writeU24BE(rawmap, b + 1, (uint)e.StoredSize);
                    writeU48BE(rawmap, b + 4, offset);
                    writeU16BE(rawmap, b + 10, e.Crc16);
                    offset += e.StoredSize;
                }
            }

            return rawmap;
        }

        private byte[] buildMapBitstream(int numHunks, byte lengthBits, byte selfBits, byte parentBits)
        {
            int    bufSize = numHunks * 6 + 1024;
            byte[] buf     = new byte[bufSize];
            BitStream bitbuf = new BitStream(buf, 0, bufSize);

            Huffman huff = new Huffman(16, 8, bitbuf);
            for (int i = 0; i < numHunks; i++)
                huff.HistoOne((uint)this._entries[i].CompType);

            Nanook.NKit.Chd.HuffmanError treeErr = huff.ComputeTreeFromHisto();
            huff.ExportTreeRle(bitbuf);

            // Pass 1: type symbols
            for (int i = 0; i < numHunks; i++)
                huff.EncodeOne(bitbuf, (uint)this._entries[i].CompType);

            // Pass 2: per-hunk inline data
            for (int i = 0; i < numHunks; i++)
            {
                HunkEntry e = this._entries[i];
                switch (e.CompType)
                {
                    case ChdCompressionType.COMPRESSION_TYPE_0:
                    case ChdCompressionType.COMPRESSION_TYPE_1:
                    case ChdCompressionType.COMPRESSION_TYPE_2:
                    case ChdCompressionType.COMPRESSION_TYPE_3:
                        bitbuf.write((uint)e.StoredSize, lengthBits);
                        bitbuf.write(e.Crc16, 16);
                        break;
                    case ChdCompressionType.COMPRESSION_NONE:
                        bitbuf.write(e.Crc16, 16);
                        break;
                    case ChdCompressionType.COMPRESSION_SELF:
                        // Write the referenced hunk index using selfBits bits (matches chdman format).
                        bitbuf.write((uint)e.SelfIndex, selfBits);
                        break;
                    default:
                        break;
                }
            }

            int byteCount = bitbuf.flush();
            byte[] result = new byte[byteCount];
            Array.Copy(buf, 0, result, 0, byteCount);
            return result;
        }

        // ── Header ────────────────────────────────────────────────────────────────────

        private void writePlaceholderHeader()
        {
            byte[] hdr = new byte[_HeaderSize];
            Array.Copy(_MagicBytes, 0, hdr, 0, 8);
            writeU32BE(hdr,  8, _HeaderSize);
            writeU32BE(hdr, 12, _Version);
            for (int i = 0; i < 4; i++)
                writeU32BE(hdr, 16 + i * 4, this._codecFourCCs[i]);
            writeU64BE(hdr, 32, (ulong)this._imageSize);
            writeU32BE(hdr, 56, (uint)this._hunkBytes);
            writeU32BE(hdr, 60, this._unitBytes);
            this._output.Write(hdr, 0, (int)_HeaderSize);
        }

        private void patchHeader(long mapOffset, long metaOffset, byte[] rawSha1, byte[] combinedSha1)
        {
            long saved = this._output.Position;

            // Patch imageSize at byte 32 with the actual bytes written.
            // The pipeline's ImageSize (from SourceStream._size) may differ from the bytes
            // actually decompressed from the archive — e.g. some ZIP entries have incorrect
            // stored uncompressed sizes. Using the actual write count ensures that
            // _sectors == numHunks on readback and prevents SELF-reference indices from
            // going out of range in cleanseCompressionTypes.
            if (this._totalBytesWritten != this._imageSize)
            {
                byte[] sizeBuf = new byte[8];
                writeU64BE(sizeBuf, 0, (ulong)this._totalBytesWritten);
                this._output.Seek(32, SeekOrigin.Begin);
                this._output.Write(sizeBuf, 0, 8);
            }

            // mapOffset at byte 40 (0x28)
            byte[] mapBuf = new byte[8];
            writeU64BE(mapBuf, 0, (ulong)mapOffset);
            this._output.Seek(40, SeekOrigin.Begin);
            this._output.Write(mapBuf, 0, 8);

            // metaOffset at byte 48 (0x30)
            byte[] metaBuf = new byte[8];
            writeU64BE(metaBuf, 0, (ulong)metaOffset);
            this._output.Seek(48, SeekOrigin.Begin);
            this._output.Write(metaBuf, 0, 8);

            // rawsha1 at byte 64 (0x40) and sha1 at byte 84 (0x54)
            this._output.Seek(64, SeekOrigin.Begin);
            this._output.Write(rawSha1, 0, 20);
            this._output.Write(combinedSha1, 0, 20);

            this._output.Seek(saved, SeekOrigin.Begin);
        }

        // ── Bit-level helpers ─────────────────────────────────────────────────────────

        private static byte bitsNeeded(uint value)
        {
            byte bits = 0;
            while (value != 0) { value >>= 1; bits++; }
            return bits;
        }

        private static void writeU16BE(byte[] buf, int offset, ushort value)
        {
            buf[offset]     = (byte)(value >> 8);
            buf[offset + 1] = (byte)(value & 0xFF);
        }

        private static void writeU24BE(byte[] buf, int offset, uint value)
        {
            buf[offset]     = (byte)((value >> 16) & 0xFF);
            buf[offset + 1] = (byte)((value >>  8) & 0xFF);
            buf[offset + 2] = (byte)( value        & 0xFF);
        }

        private static void writeU32BE(byte[] buf, int offset, uint value)
        {
            buf[offset]     = (byte)((value >> 24) & 0xFF);
            buf[offset + 1] = (byte)((value >> 16) & 0xFF);
            buf[offset + 2] = (byte)((value >>  8) & 0xFF);
            buf[offset + 3] = (byte)( value        & 0xFF);
        }

        private static void writeU48BE(byte[] buf, int offset, long value)
        {
            buf[offset]     = (byte)((value >> 40) & 0xFF);
            buf[offset + 1] = (byte)((value >> 32) & 0xFF);
            buf[offset + 2] = (byte)((value >> 24) & 0xFF);
            buf[offset + 3] = (byte)((value >> 16) & 0xFF);
            buf[offset + 4] = (byte)((value >>  8) & 0xFF);
            buf[offset + 5] = (byte)( value        & 0xFF);
        }

        private static void writeU64BE(byte[] buf, int offset, ulong value)
        {
            buf[offset]     = (byte)((value >> 56) & 0xFF);
            buf[offset + 1] = (byte)((value >> 48) & 0xFF);
            buf[offset + 2] = (byte)((value >> 40) & 0xFF);
            buf[offset + 3] = (byte)((value >> 32) & 0xFF);
            buf[offset + 4] = (byte)((value >> 24) & 0xFF);
            buf[offset + 5] = (byte)((value >> 16) & 0xFF);
            buf[offset + 6] = (byte)((value >>  8) & 0xFF);
            buf[offset + 7] = (byte)( value        & 0xFF);
        }
    }
}
