using System;
using System.Collections.Generic;
using System.IO;

namespace Nanook.NKit.Container
{
    /// <summary>
    /// Read-only IAsIso container for Padus DiscJuggler CDI disc images.
    ///
    /// A CDI file has no leading magic bytes; it starts with raw sector data from disc
    /// LBA 0 and appends a variable-length binary footer describing the session/track
    /// layout.  Identification is therefore two-stage:
    ///   1. Extension gate in Create() — accept only ".cdi" files.
    ///   2. Structural validation in Construct() — read footer size, validate, then
    ///      confirm the first track block magic.
    ///
    /// Track file offsets are accumulated from the start of the file (not stored
    /// explicitly) because CDI does not carry absolute offsets in its descriptor.
    ///
    /// The footer track-block size changed across DiscJuggler versions.  The parser
    /// first tries the documented layout (with session/track-index fields, 236+F bytes
    /// per bare block), then retries without those 8 bytes (228+F) if the validation
    /// check fails.  The baldies.cdi test file is the reference for which variant works.
    /// </summary>
    internal sealed class CdiAsIso : Stream, IAsIso
    {
        private Stream _stream;
        private long _position;
        private long _size;
        private List<CdTrack> _tracks;
        private byte[] _rawSector;

        // FormatSummary fields captured during Construct
        private int _numSessions;
        private uint _footerSize;
        private int _parsedBytes;

        // Magic bytes that open every Track/Disc Header block in the footer.
        private static readonly byte[] _TrackMagic =
            new byte[] { 0xFF, 0xFF, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0xFF, 0xFF, 0xFF, 0xFF };

        public ContainerType Format => ContainerType.Cdi;
        public bool Seekable => _stream != null && _stream.CanSeek;
        public bool SeekRequired => true;    // footer parsing requires seeking to end-of-file
        public long RealPosition => _stream?.Position ?? 0;
        public long RealSize => _stream?.Length ?? 0;
        public bool SizeEstimated => false;
        public NKitHeader NKitHeader => null;
        public Checksums Checksums => null;

        // ── Factory ───────────────────────────────────────────────────────────────

        // Detection: CDI has no magic bytes; use extension + footer validation.
        public static IAsIso Create(byte[] id, string name)
        {
            if (name != null && name.EndsWith(SourceFiles.ExtCdi, StringComparison.OrdinalIgnoreCase))
                return new CdiAsIso();
            return null;
        }

        private CdiAsIso()
        {
            _rawSector = new byte[2352];
            _tracks = new List<CdTrack>();
        }

        // ── IAsIso.Construct ──────────────────────────────────────────────────────

        public int Construct(Stream stream, bool allowSeek)
        {
            _stream = stream;

            // Parse footer; first try with session/track-index fields, retry without.
            if (!tryParseFooter(includeSessionTrackIndex: true))
            {
                _tracks.Clear();
                if (!tryParseFooter(includeSessionTrackIndex: false))
                    throw new HandledException("CdiAsIso: footer parse failed for both track-block variants");
            }

            // Logical size: sum of per-track sizes.  Audio sectors are 2352 bytes each
            // (full raw PCM); data sectors are 2048 (extracted payload).
            long totalSize = 0;
            foreach (CdTrack t in _tracks)
                totalSize += (long)t.SectorCount * logicalBytesFor(t.TrackType);
            _size = totalSize;

            // Build SourceFileTrack[] so Iso9660.Image can construct per-track areas.
            buildSourceFileTracks();

            _position = 0;
            return 0;
        }

        // ── Footer parser ─────────────────────────────────────────────────────────

        private bool tryParseFooter(bool includeSessionTrackIndex)
        {
            long fileSize = _stream.Length;

            // Read the self-referencing footerSize uint32 from the last 4 bytes.
            _stream.Seek(-4, SeekOrigin.End);
            byte[] tmp = new byte[4];
            _stream.Read(tmp, 0, 4);
            uint footerSize = tmp.ReadUInt32L(0);
            _footerSize = footerSize;

            if (footerSize < 8 || (long)footerSize >= fileSize)
                return false;

            // Read all footer content (excluding the trailing uint32 itself).
            int contentLen = (int)(footerSize - 4);
            byte[] footer = new byte[contentLen];
            _stream.Seek(fileSize - footerSize, SeekOrigin.Begin);
            int read = 0;
            while (read < contentLen)
            {
                int n = _stream.Read(footer, read, contentLen - read);
                if (n == 0) break;
                read += n;
            }
            if (read < contentLen)
                return false;

            int pos = 0;
            byte numSessions = footer[pos++];
            if (numSessions == 0 || numSessions > 20)
                return false;

            _numSessions = numSessions;
            _tracks.Clear();
            long fileOffset = 0;

            for (int sess = 0; sess < numSessions; sess++)
            {
                if (pos + 15 > footer.Length)
                    return false;

                byte numTracks = footer[pos + 1];
                pos += 15; // consume session block

                for (int trk = 0; trk < numTracks; trk++)
                {
                    // Every track block starts with a Track/Disc Header.
                    if (!hasMagic(footer, pos))
                    {
                        // On the first track of the first session, absence of magic is fatal.
                        if (sess == 0 && trk == 0)
                            return false;
                        // Otherwise may indicate a version mismatch — stop gracefully.
                        goto doneParsingTracks;
                    }

                    int fileNameLen = (pos + 0x10 < footer.Length) ? footer[pos + 0x10] : 0;
                    int headerBytes = 0x30 + fileNameLen; // 48 + F bytes
                    if (pos + headerBytes > footer.Length)
                        return false;
                    pos += headerBytes;

                    // num_indices (I), almost always 2
                    if (pos + 2 > footer.Length) return false;
                    int I = footer.ReadUInt16L(pos); pos += 2;
                    if (I < 1 || I > 10) return false;

                    // Index lengths: index[0]=pregap, index[1]=track sectors
                    uint trackSectors = 0;
                    for (int idx = 0; idx < I; idx++)
                    {
                        if (pos + 4 > footer.Length) return false;
                        uint len = footer.ReadUInt32L(pos); pos += 4;
                        if (idx == 1) trackSectors = len;
                    }

                    // num_cdtext_blocks (usually 0); each CDText block = 18 bytes
                    if (pos + 4 > footer.Length) return false;
                    int cdTextBytes = (int)footer.ReadUInt32L(pos) * 18; pos += 4;
                    if (pos + cdTextBytes > footer.Length) return false;
                    pos += cdTextBytes;

                    pos += 2; // Unknown 00 00

                    // track_mode — 4-byte field, low byte: 0=Audio, 1=Mode1, 2=Mode2
                    if (pos + 4 > footer.Length) return false;
                    byte trackMode = footer[pos]; pos += 4;

                    pos += 4; // Unknown

                    if (includeSessionTrackIndex)
                    {
                        // Session index + track index (present in later CDI versions)
                        if (pos + 8 > footer.Length) return false;
                        pos += 8;
                    }

                    // start_address: disc LBA of first sector
                    if (pos + 4 > footer.Length) return false;
                    uint startAddress = footer.ReadUInt32L(pos); pos += 4;

                    // track_length: sectors
                    if (pos + 4 > footer.Length) return false;
                    uint trackLength = footer.ReadUInt32L(pos); pos += 4;

                    pos += 12; // 12 Zeros
                    pos += 4;  // Unknown (0 or 1)

                    // read_mode → sector and subchannel sizes
                    if (pos + 4 > footer.Length) return false;
                    uint readMode = footer.ReadUInt32L(pos); pos += 4;

                    // Skip remaining fields to end of track block:
                    // track_ctl(4) unknown(1) track_len_repeat(4) unknown(4) ISRC(12) ISRC_valid(4)
                    // unknown(1) FF*8(8) 00000001(4) 00000080(4) 00000002(4) 00000010(4) 0000AC44(4)
                    // zeros(42) FF*4(4) zeros(12) session_type(1) zeros(5) not_last_track(1)
                    // unknown(1) session_last_track_addr(4)
                    const int _RemainingTrackFields =
                        4 + 1 + 4 + 4 + 12 + 4 + 1 + 8 + 4 + 4 + 4 + 4 + 4 + 42 + 4 + 12 + 1 + 5 + 1 + 1 + 4;
                    if (pos + _RemainingTrackFields > footer.Length) return false;
                    pos += _RemainingTrackFields;

                    // Sector and subchannel sizes from read_mode.
                    int sectorSize, subchannelSize;
                    readModeToSizes((int)readMode, out sectorSize, out subchannelSize);

                    IndexTrackType trackType = CdSector.MapToTrackType(sectorSize, trackMode);

                    _tracks.Add(new CdTrack
                    {
                        TrackNumber = _tracks.Count + 1,
                        Session = sess + 1,
                        DiscLba = (int)startAddress,
                        SectorCount = (int)trackLength,
                        SectorSize = sectorSize,
                        SubchannelSize = subchannelSize,
                        FileOffset = fileOffset,
                        TrackType = trackType
                    });

                    fileOffset += (long)trackLength * (sectorSize + subchannelSize);
                }
            }

            doneParsingTracks:

            _parsedBytes = pos;

            // Skip session sentinel (15-byte session block with numTracks=0).
            if (pos + 15 <= footer.Length)
                pos += 15;

            // Remaining bytes = Disc Info block.  We do not parse it in detail but
            // validate that the total content consumed is plausible.
            // Allow up to ~300 bytes for the disc info block (header + fields + volume ID).
            int remaining = contentLen - pos;
            if (remaining < 0 || remaining > 500)
                return false;

            return _tracks.Count > 0;
        }

        private static void readModeToSizes(int readMode, out int sectorSize, out int subchannelSize)
        {
            switch (readMode)
            {
                case 0:  sectorSize = 2048; subchannelSize = 0;  break; // Mode1 cooked
                case 1:  sectorSize = 2336; subchannelSize = 0;  break; // Mode2 cooked
                case 2:  sectorSize = 2352; subchannelSize = 0;  break; // raw, no sub
                case 3:  sectorSize = 2352; subchannelSize = 16; break; // raw + Q
                case 4:  sectorSize = 2352; subchannelSize = 96; break; // raw + P-W
                default: sectorSize = 2352; subchannelSize = 0;  break;
            }
        }

        private static bool hasMagic(byte[] data, int offset)
        {
            if (offset + 12 > data.Length)
                return false;
            for (int i = 0; i < 12; i++)
            {
                if (data[offset + i] != _TrackMagic[i])
                    return false;
            }
            return true;
        }

        // ── IAsIso.Read ───────────────────────────────────────────────────────────

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (count == 0 || _position >= _size)
                return 0;

            if (_position + count > _size)
                count = (int)(_size - _position);

            int bytesRead = 0;

            while (bytesRead < count)
            {
                long logicalPos = _position + bytesRead;

                // Locate track by logical byte offset.  Audio sectors present 2352 bytes
                // each; data sectors present 2048.  Tracks are contiguous in the logical
                // stream — disc-level inter-session gaps are not included.
                long trackStart;
                CdTrack track = findTrackByLogical(logicalPos, out trackStart);
                if (track == null)
                    break;

                int lb = logicalBytesFor(track.TrackType);
                long relByte = logicalPos - trackStart;
                int sectorIdx = (int)(relByte / lb);
                int sectorByte = (int)(relByte % lb);

                // File offset: accumulated base + sector index × raw stride (sector + subchannel).
                int stride = track.SectorSize + track.SubchannelSize;
                long rawOffset = track.FileOffset + (long)sectorIdx * stride;

                if (this._stream.Position != rawOffset)
                    this._stream.Seek(rawOffset, SeekOrigin.Begin);

                // Read raw sector bytes (sectorSize only; skip the appended subchannel).
                int got = 0;
                while (got < track.SectorSize)
                {
                    int n = this._stream.Read(this._rawSector, got, track.SectorSize - got);
                    if (n == 0) break;
                    got += n;
                }
                if (got == 0)
                    break;

                int payloadOff = CdSector.PayloadOffset(track.TrackType);
                int payloadSize = CdSector.PayloadSize(track.TrackType, this._rawSector);

                int available = payloadSize - sectorByte;
                if (available <= 0)
                    break;

                int toCopy = Math.Min(available, count - bytesRead);
                Array.Copy(this._rawSector, payloadOff + sectorByte, buffer, offset + bytesRead, toCopy);
                bytesRead += toCopy;
            }

            _position += bytesRead;
            return bytesRead;
        }

        // Build SourceFileTrack[] from the parsed CdTrack list.
        private void buildSourceFileTracks()
        {
            System.Collections.Generic.List<SourceFileTrack> sfts = new System.Collections.Generic.List<SourceFileTrack>();
            long logicalOffset = 0;
            long blockIdx = 0;

            foreach (CdTrack t in this._tracks)
            {
                int lb = logicalBytesFor(t.TrackType);
                long trackSize = (long)t.SectorCount * lb;

                IndexTrackBasicType basicType =
                    t.TrackType == IndexTrackType.Audio ? IndexTrackBasicType.Audio :
                    t.TrackType == IndexTrackType.Mode1 || t.TrackType == IndexTrackType.Mode1Raw ? IndexTrackBasicType.Mode1 :
                    IndexTrackBasicType.Mode2;

                SourceFileTrack sft = new SourceFileTrack()
                {
                    TrackIndex = t.TrackNumber,
                    TrackType = t.TrackType,
                    BasicType = basicType,
                    BlockSize = lb,
                    FileFormat = IndexFileFormat.Binary,
                    FileName = string.Empty,
                    Session = t.Session,
                    ImageOffset = logicalOffset,
                    LogicalOffset = logicalOffset,
                    Size = trackSize,
                    Blocks = t.SectorCount,
                    BlockIdx = blockIdx
                };
                sfts.Add(sft);

                logicalOffset += trackSize;
                blockIdx += t.SectorCount;
            }
            this.Tracks = sfts.ToArray();
        }

        // Find the track that contains the given logical byte position.
        // Tracks are contiguous in the logical stream: audio sectors consume 2352 bytes
        // each, data sectors 2048.  No disc-level gaps appear in the logical stream.
        private CdTrack findTrackByLogical(long pos, out long trackStart)
        {
            long cur = 0;
            foreach (CdTrack t in this._tracks)
            {
                long sz = (long)t.SectorCount * logicalBytesFor(t.TrackType);
                if (pos >= cur && pos < cur + sz)
                {
                    trackStart = cur;
                    return t;
                }
                cur += sz;
            }
            trackStart = cur;
            return null;
        }

        // Returns logical bytes per sector for a given track type:
        // 2352 for audio (full raw PCM sector), 2048 for all data modes.
        private static int logicalBytesFor(IndexTrackType mode)
        {
            return mode == IndexTrackType.Audio ? 2352 : 2048;
        }


        // ── IAsIso surface ────────────────────────────────────────────────────────

        public long Size => _size;

        public SourceFileTrack[] Tracks { get; private set; }

        public string FormatSummary =>
            $"CDI {_numSessions} session(s), {_tracks.Count} track(s), footerSize {_footerSize}, parsed {_parsedBytes} bytes";

        public Checksums CustomChecksums() => null;

        public void Complete() { }

        public void SetRemovedBlock(Action<MetaData> setBlock) { }

        // ── Stream overrides ──────────────────────────────────────────────────────

        public override long Position
        {
            get { return _position; }
            set { _position = value; }
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            if (origin == SeekOrigin.Begin)
                _position = offset;
            else if (origin == SeekOrigin.Current)
                _position += offset;
            else
                _position = _size + offset;
            return _position;
        }

        public override long Length => _size;
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _stream = null; // stream lifetime owned by caller (NKitInput)
            }
            base.Dispose(disposing);
        }
    }
}