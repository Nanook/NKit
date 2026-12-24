using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Nanook.NKit.Container
{
    /// <summary>
    /// Read-only IAsIso container for CloneCD CCD/IMG/SUB disc images.
    ///
    /// A CCD image consists of three companion files sharing a base name:
    ///   .ccd  — INI-style text descriptor (session/track metadata, magic "[CloneCD]\r\n")
    ///   .img  — raw binary; always 2352 bytes/sector, all sectors from disc LBA 0
    ///   .sub  — optional subchannel data, 96 bytes/sector
    ///
    /// The logical byte stream presented to downstream IImage consumers uses
    /// 2048 bytes per sector (the user-data payload), starting at disc LBA 150
    /// (the standard 150-sector CD pregap is skipped).  Audio sectors expose
    /// their first 2048 PCM bytes so the stream width is uniform.
    /// </summary>
    internal sealed class CcdAsIso : Stream, IAsIso
    {
        private string _name;
        private Stream _imgStream;
        private Stream _subStream;
        private long _position;
        private long _size;
        private List<CdTrack> _tracks;
        private int _leadOutLba;
        private byte[] _rawSector;
        private SourceFile _sourceFile;    // null in legacy magic path
        private bool _isMagicMatch;        // true when .ccd stream passed directly

        // FormatSummary fields captured during Construct
        private int _version;
        private int _trackCount;

        public ContainerType Format => ContainerType.Ccd;
        public bool Seekable => _imgStream != null && _imgStream.CanSeek;
        public bool SeekRequired => true;
        public long RealPosition => _imgStream?.Position ?? 0;
        public long RealSize => _imgStream?.Length ?? 0;
        public bool SizeEstimated => false;
        public NKitHeader NKitHeader => null;
        public Checksums Checksums => null;

        // ── Factory ───────────────────────────────────────────────────────────────

        // Standard production path: SourceFile carries the parsed IndexFile (Ccd type)
        // and ImageFiles[0] points to the .img.  Also still matches the magic bytes so
        // tests that inject a .ccd stream directly continue to work.
        public static IAsIso Create(byte[] id, SourceFile sourceFile)
        {
            if (id.ReadString(0, 11) == "[CloneCD]\r\n")
                return new CcdAsIso(sourceFile, isMagicMatch: true);
            if (sourceFile?.IndexFile?.FileType == IndexFileType.Ccd)
                return new CcdAsIso(sourceFile, isMagicMatch: false);
            return null;
        }

        // Legacy overload kept for DetectImage() and existing test helpers.
        public static IAsIso Create(byte[] id, string name)
        {
            if (id.ReadString(0, 11) == "[CloneCD]\r\n")
                return new CcdAsIso(null, isMagicMatch: true, name: name);
            return null;
        }

        private CcdAsIso(SourceFile sourceFile, bool isMagicMatch, string name = null)
        {
            _sourceFile = sourceFile;
            _isMagicMatch = isMagicMatch;
            // name: used only in the legacy magic path to build .img/.sub sibling paths
            _name = name
                ?? (sourceFile?.ImageFiles != null && sourceFile.ImageFiles.Length > 0
                    ? Path.Combine(sourceFile.ImageFiles[0].Path, sourceFile.ImageFiles[0].FileName)
                    : string.Empty);
            _rawSector = new byte[2352];
            _tracks = new List<CdTrack>();
        }

        // ── IAsIso.Construct ──────────────────────────────────────────────────────

        public int Construct(Stream stream, bool allowSeek)
        {
            if (_isMagicMatch)
            {
                // ── Legacy / magic path ───────────────────────────────────────────────
                // stream IS the .ccd text file. Parse it here, then open the companion
                // .img via File.OpenRead (local files only; for archives use the index path).
                parseCcd(stream);

                string imgPath = Path.ChangeExtension(_name, ".img");
                if (!File.Exists(imgPath))
                    throw new HandledException($"CCD companion .img file not found: {imgPath}");
                _imgStream = File.OpenRead(imgPath);

                string subPath = Path.ChangeExtension(_name, SourceFiles.ExtSub);
                if (File.Exists(subPath))
                {
                    _subStream = File.OpenRead(subPath);
                    foreach (CdTrack t in _tracks)
                        t.SubchannelSize = 96;
                }
            }
            else
            {
                // ── Standard index path ───────────────────────────────────────────────
                // stream IS the .img file, opened by SourceFile.OpenFileStream() which
                // supports both local files and archives via BufferStream.  The .ccd text
                // is re-read from IndexFile.Data to build the track layout.
                _imgStream = stream;

                byte[] ccdBytes = _sourceFile?.IndexFile?.Data;
                if (ccdBytes == null || ccdBytes.Length == 0)
                    throw new HandledException("CcdAsIso: IndexFile.Data is empty; cannot build track layout.");

                parseCcd(new MemoryStream(ccdBytes));

                // .sub is in IndexFile.Additional — not yet streamed through the standard
                // path; SubchannelSize stays 0. Future: open it from SourceFile.Additional.
            }

            // Cap the last track at the img file boundary (leadOut includes run-out sectors
            // not stored in the img).
            if (_tracks.Count > 0 && _imgStream.Length > 0)
            {
                long imgSectors = _imgStream.Length / 2352L;
                CdTrack last = _tracks[_tracks.Count - 1];
                long maxCount = imgSectors - last.DiscLba;
                if (maxCount < last.SectorCount)
                    last.SectorCount = (int)maxCount;
            }

            // Logical size: sum of per-track sizes.
            long totalSize = 0;
            foreach (CdTrack t in _tracks)
                totalSize += (long)t.SectorCount * logicalBytesFor(t.TrackType);
            _size = totalSize;

            // Expose track metadata for Iso9660.Image (area construction, expand output).
            string imgFileName = (_imgStream is FileStream fsi)
                ? Path.GetFileName(fsi.Name)
                : (_sourceFile?.ImageFiles != null && _sourceFile.ImageFiles.Length > 0
                    ? _sourceFile.ImageFiles[0].FileName : "image.img");
            buildSourceFileTracks(imgFileName);

            _position = 0;
            return 0;
        }

        // ── CCD text parser ───────────────────────────────────────────────────────

        private void parseCcd(Stream stream)
        {
            // Parse INI sections into a list of (sectionName, {key→value}) pairs.
            // A list (not Dictionary) preserves order and allows duplicate section names.
            List<(string name, Dictionary<string, string> kv)> sections
                = new List<(string, Dictionary<string, string>)>();
            string currentSection = null;
            Dictionary<string, string> currentDict = null;

            using (StreamReader sr = new StreamReader(stream, System.Text.Encoding.ASCII, false, 4096, true))
            {
                string line;
                while ((line = sr.ReadLine()) != null)
                {
                    line = line.Trim();
                    if (line.Length == 0)
                        continue;

                    if (line.StartsWith("[") && line.EndsWith("]"))
                    {
                        currentSection = line.Substring(1, line.Length - 2).Trim();
                        currentDict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        sections.Add((currentSection, currentDict));
                    }
                    else if (currentDict != null)
                    {
                        int eq = line.IndexOf('=');
                        if (eq > 0)
                        {
                            string key = line.Substring(0, eq).Trim();
                            string val = line.Substring(eq + 1).Trim();
                            currentDict[key] = val;
                        }
                    }
                }
            }

            // Extract version from [CloneCD] section.
            _version = 3;
            foreach ((string sname, Dictionary<string, string> kv) in sections)
            {
                if (string.Equals(sname, "CloneCD", StringComparison.OrdinalIgnoreCase))
                {
                    if (kv.TryGetValue("Version", out string verStr))
                        int.TryParse(verStr, out _version);
                    break;
                }
            }

            // Track modes from [TRACK N] sections (Version=3 only).
            Dictionary<int, int> trackModes = new Dictionary<int, int>();
            foreach ((string sname, Dictionary<string, string> kv) in sections)
            {
                if (!sname.StartsWith("TRACK ", StringComparison.OrdinalIgnoreCase))
                    continue;
                string numStr = sname.Substring(6).Trim();
                if (!int.TryParse(numStr, out int tNum))
                    continue;
                if (kv.TryGetValue("MODE", out string modeStr) && int.TryParse(modeStr, out int modeVal))
                    trackModes[tNum] = modeVal;
            }

            // Track entries from [Entry N] sections.
            // Point 0x01–0x63: track start PLBA.  Point 0xA2: lead-out PLBA.
            List<(int trackNum, int plba, int control, int session)> entries
                = new List<(int, int, int, int)>();
            int leadOutLba = 0;

            foreach ((string sname, Dictionary<string, string> kv) in sections)
            {
                if (!sname.StartsWith("Entry ", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!kv.TryGetValue("Point", out string pointStr))
                    continue;

                int point = parseHexOrDec(pointStr);
                kv.TryGetValue("PLBA", out string plbaStr);
                kv.TryGetValue("Control", out string ctrlStr);
                kv.TryGetValue("Session", out string sessStr);

                int plba = 0, ctrl = 0, sess = 1;
                if (plbaStr != null) int.TryParse(plbaStr, out plba);
                if (ctrlStr != null) ctrl = parseHexOrDec(ctrlStr);
                if (sessStr != null) int.TryParse(sessStr, out sess);

                if (point >= 0x01 && point <= 0x63)
                    entries.Add((point, plba, ctrl, sess));
                else if (point == 0xA2)
                    leadOutLba = Math.Max(leadOutLba, plba);
            }

            _leadOutLba = leadOutLba;
            _trackCount = entries.Count;

            // Sort by PLBA ascending to establish track order.
            entries.Sort((a, b) => a.plba.CompareTo(b.plba));

            for (int i = 0; i < entries.Count; i++)
            {
                (int trackNum, int plba, int ctrl, int sess) = entries[i];

                int sectorCount = i + 1 < entries.Count
                    ? entries[i + 1].plba - plba
                    : leadOutLba - plba;

                // Determine track type: use MODE from [TRACK N] when available;
                // fall back to Control field (0x00=audio, 0x04=data).
                IndexTrackType trackType;
                if (trackModes.TryGetValue(trackNum, out int mode))
                    trackType = CdSector.MapToTrackType(2352, mode);
                else
                    trackType = ctrl == 0x00 ? IndexTrackType.Audio : IndexTrackType.Mode2Raw;

                _tracks.Add(new CdTrack
                {
                    TrackNumber = trackNum,
                    Session = sess,
                    DiscLba = plba,
                    SectorCount = sectorCount,
                    SectorSize = 2352,     // CCD IMG always stores 2352 bytes/sector
                    SubchannelSize = 0,    // updated after .sub open if present
                    FileOffset = (long)plba * 2352L,
                    TrackType = trackType
                });
            }
        }

        // Parse a decimal or "0x…" hex string into an int.
        private static int parseHexOrDec(string s)
        {
            if (s == null)
                return 0;
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                return Convert.ToInt32(s, 16);
            int v;
            int.TryParse(s, out v);
            return v;
        }

        // ── IAsIso.Read ───────────────────────────────────────────────────────────

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (count == 0 || _position >= _size)
                return 0;

            // Clamp to avoid reading past the declared size.
            if (_position + count > _size)
                count = (int)(_size - _position);

            int bytesRead = 0;

            while (bytesRead < count)
            {
                long logicalPos = _position + bytesRead;

                // Locate track by logical byte offset.  Audio sectors present 2352 bytes
                // each; data sectors present 2048.  The logical stream starts at the first
                // track's actual PLBA — not at a hardcoded +150 offset.
                long trackStart;
                CdTrack track = findTrackByLogical(logicalPos, out trackStart);
                if (track == null)
                    break;

                int lb = logicalBytesFor(track.TrackType);
                long relByte = logicalPos - trackStart;
                int sectorIdx = (int)(relByte / lb);
                int sectorByte = (int)(relByte % lb);

                // Seek to raw 2352-byte sector in .img file (sector N at byte N×2352).
                long rawOffset = track.FileOffset + (long)sectorIdx * 2352L;
                if (this._imgStream.Position != rawOffset)
                    this._imgStream.Seek(rawOffset, SeekOrigin.Begin);

                int got = 0;
                while (got < 2352)
                {
                    int n = this._imgStream.Read(this._rawSector, got, 2352 - got);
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
        // These are consumed by Iso9660.Image (area construction, system detection) and
        // ConvertIsoCueTocStep (per-track BIN output for expand/convert).
        private void buildSourceFileTracks(string imgPath)
        {
            string imgFileName = Path.GetFileName(imgPath);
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
                    FileName = imgFileName,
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
            $"CCD v{_version}, {_trackCount} track(s), leadOutLBA {_leadOutLba}, img {_imgStream?.Length ?? 0} bytes";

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
                try { _imgStream?.Dispose(); } catch { }
                try { _subStream?.Dispose(); } catch { }
                _imgStream = null;
                _subStream = null;
            }
            base.Dispose(disposing);
        }
    }
}