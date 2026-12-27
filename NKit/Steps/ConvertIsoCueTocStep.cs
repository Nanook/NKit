using Nanook.NKit.Configuration;
using Nanook.NKit.Steps.Shared;
using System;
using System.IO;
using System.Linq;
using System.Text;

namespace Nanook.NKit
{

    internal class ConvertIsoCueTocStep : StepBase, IStep
    {
        private IStepContext _context;
        private string _outName;
        private string _outExt;
        private string[] _fmt;

        private SourceFileTrack[] _tracks;
        private long _size;
        private ContainerType _container;
        private bool _split;
        private string _binaryType;
        private string _audioType;
        //private string _subType;
        //private string _dataSize;
        //private byte[] _key;
        //private int _shift;
        //private int _align;
        private bool _multiTrackSplit;
        private bool _pastLastTrack; // set once we exhaust all declared track boundaries
        private bool _firstPartOpened; // set on the first Process() call; opens the first track's part
        private byte[] _storedIndexFileRaw; // stored original CUE/GDI from NKIT sidecar (expand only)
        private int _outputSectorSize; // 0=source, 2048=cooked, 2352=raw

        internal override bool ContractReqPatch => false;
        internal override bool ContractReqChk => false;
        internal override bool ContractFullScan => true;
        internal override bool ContractIsLossy => false;
        internal override bool ContractIsFix => false;
        internal override bool ContractIsExpand => true;
        internal override OutputType ContractOutputType => OutputType.FolderIndex;
        internal override bool ContractCanCrc => true;
        internal override bool ContractCanHash => true;
        internal override string ComponentTag => Nanook.NKit.LogScopes.StepConvertIsoCueToc;

        public override string ProposedName() => _outName;

        internal ConvertIsoCueTocStep(IStepContextConstruct context)
        {
            base.CheckContract(context.StepInfo);

            // Use configuration service to validate the entire format string first
            ValidationResult validationResult = ConfigSettingsFormatValidator.ValidateFormatString(context.SystemType, context.StepConfig);
            if (!validationResult.IsValid)
                throw new HandledException($"Convert - {validationResult.ErrorMessage}");

            _outName = context.SourceImageName;

            // Parse format configuration using unified configuration parser - no manual parsing needed
            object formatConfig = ConfigSettingsFormatParser.ParseFormatConfiguration(context.StepConfig, context.SystemType);

            switch (formatConfig)
            {
                case GdiFormatConfiguration gdiConfig:
                    if (context.SystemType != SystemType.Dreamcast)
                        throw new HandledException($"Convert to '{gdiConfig.FormatType}' format is not recognised or not supported for System {context.SystemType}");

                    _outExt = gdiConfig.FormatType;
                    _fmt = new[] { gdiConfig.FormatType, ConfigSettingsConstants.CueTypeSplit, ConfigSettingsConstants.BinaryExtensionBin, ConfigSettingsConstants.AudioExtensionRaw, "", "" };
                    context.AddSettingsInfo("ConvertTo", $"{_fmt[0]}");
                    break;

                case CueFormatConfiguration cueConfig:
                    _outExt = cueConfig.FormatType;

                    // Build the format array for compatibility with existing code - all defaults applied by parser
                    _fmt = new[] {
                        cueConfig.FormatType,
                        cueConfig.CueType,
                        cueConfig.BinaryExtension,
                        cueConfig.AudioExtension,
                        cueConfig.SubType,
                        cueConfig.SectorSize
                    };

                    // Parse sector size from _fmt[5]
                    if (_fmt[5] == ConfigSettingsConstants.CueSectorSizeRaw)
                        _outputSectorSize = 2352;
                    else if (_fmt[5] == ConfigSettingsConstants.CueSectorSizeCooked)
                        _outputSectorSize = 2048;
                    else
                        _outputSectorSize = 0; // source

                    if (_fmt[1] == ConfigSettingsConstants.CueTypeSource)
                        context.Log?.Info(() => "CUE source-faithful mode");

                    // Log configuration warnings from centralized parser
                    foreach (string warning in cueConfig.Warnings)
                    {
                        context.Log?.Info(() => $"Warning: {warning}");
                    }

                    context.AddSettingsInfo("ConvertTo", $"{_fmt[0]} (Type:{_fmt[1]}, BinaryType:{_fmt[2]}, AudioType:{_fmt[3]})");
                    break;

                default:
                    throw new HandledException($"Convert format configuration type '{formatConfig.GetType().Name}' is not supported by this step");
            }
        }

        public override void Initialise(IStepContext context)
        {
            base.Initialise(context);

            _context = context;
            //_key = _context.Key;
            _size = _context.ImageSize;
            _container = (ContainerType)Enum.Parse(typeof(ContainerType), _fmt[0], true);
            _split = _fmt[1] == "split";
            _binaryType = _fmt[2];
            _audioType = _fmt[3];
            //_subType = _fmt[4];
            //_dataSize = _fmt[5];
            _tracks = _context.ImageInfo.Tracks?.Select(a => a.Clone()).ToArray();

            _multiTrackSplit = _split && (_tracks?.Length ?? 0) > 1;

            // ── Stored index file (expand from NKit-written CHD) ─────────────────────────
            // For the Expand task, if the CHD contains the original CUE/GDI in its NKIT
            // sidecar, use it verbatim to produce a 1:1 round-trip.  The stored CUE
            // preserves FLAGS, INDEX 00 pregaps, and other directives that regeneration
            // from CHT2 would lose.
            //
            // For the Convert task (cue:split, cue:joined, binmerge, …) the user chose an
            // explicit output format, so we always regenerate from CHT2 regardless of
            // what was stored  -  the layout may intentionally differ.
            _storedIndexFileRaw = null;
            if (context.StepInfo.StepType == TaskType.Expand
                && _context.ImageInfo.StoredIndexFileData != null
                && !string.IsNullOrEmpty(_context.ImageInfo.StoredIndexFileName))
            {
                string storedExt  = System.IO.Path.GetExtension(_context.ImageInfo.StoredIndexFileName)
                                        ?.TrimStart('.').ToLowerInvariant();
                string outputExt  = _outExt?.ToLowerInvariant();

                // Only use stored index when the extension matches the output format
                // (CUE→CUE or GDI→GDI). Don't use a stored CUE when outputting GDI or vice versa.
                if (storedExt == outputExt)
                {
                    // Parse the stored CUE/GDI so we can determine the correct split/join
                    // mode from the original rather than from the routing config.
                    IndexFile storedIdx = IndexFile.Parse(
                        "", System.IO.Path.GetFileName(_context.ImageInfo.StoredIndexFileName),
                        "." + storedExt, null,
                        _context.ImageInfo.StoredIndexFileData, false, false, null);

                    if (storedIdx?.Items?.Length > 0)
                    {
                        // Detect split/join from the original CUE: split = multiple distinct BIN files.
                        bool storedIsSplit = storedIdx.Items
                            .Select(t => t.FileName)
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .Count() > 1;

                        _split            = storedIsSplit;
                        _multiTrackSplit  = _split && (_tracks?.Length ?? 0) > 1;
                        _storedIndexFileRaw = _context.ImageInfo.StoredIndexFileData;
                    }
                }
            }

            // Source-faithful: detect split/join from source when type is "source"
            if (_fmt[1] == ConfigSettingsConstants.CueTypeSource)
            {
                if (_storedIndexFileRaw != null)
                {
                    // Already handled above  -  storedIndexFileRaw detection already set _split correctly
                }
                else if (_tracks != null && _tracks.Length > 0)
                {
                    // No stored index: detect from live tracks
                    // If all tracks share the same filename → joined source, else split
                    bool allSameFile = _tracks.Select(t => t.FileName)
                        .Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1;
                    _split = !allSameFile;
                    _multiTrackSplit = _split && _tracks.Length > 1;
                }
                else
                {
                    // Fallback: split (safest default for multi-track discs)
                    _split = true;
                    _multiTrackSplit = (_tracks?.Length ?? 0) > 1;
                }

                // Source sector size: use first data track's block size
                if (_outputSectorSize == 0 && _tracks != null && _tracks.Length > 0)
                {
                    SourceFileTrack firstDataTrack = _tracks.FirstOrDefault(t => t.TrackType != IndexTrackType.Audio);
                    if (firstDataTrack != null && firstDataTrack.BlockSize > 0)
                        _outputSectorSize = firstDataTrack.BlockSize;
                }
            }

            // Compute track sizes from adjacent ImageOffset values when not already set.
            // CUE source tracks (IndexFile.Parse) have ImageOffset set from INDEX positions
            // but Size=0.  With Size=0 the split condition in writeData fires immediately
            // (t.Size == OutStream.Position == 0 on every new part), cascading through all
            // tracks before any data is written and producing wrong output files.
            if (_tracks != null && _tracks.Length > 1 && _tracks.Any(t => t.Size == 0))
            {
                for (int i = 0; i < _tracks.Length - 1; i++)
                {
                    if (_tracks[i].Size == 0)
                        _tracks[i].Size = _tracks[i + 1].ImageOffset - _tracks[i].ImageOffset;
                }
                if (_tracks[_tracks.Length - 1].Size == 0)
                    _tracks[_tracks.Length - 1].Size = _size - _tracks[_tracks.Length - 1].ImageOffset;
            }

            // Update track block sizes to match output sector size
            if (_outputSectorSize > 0)
            {
                foreach (SourceFileTrack t in _tracks)
                {
                    if (t.TrackType != IndexTrackType.Audio)
                        t.BlockSize = _outputSectorSize;
                }
            }

            _firstPartOpened = false;
            _pastLastTrack = false;

            int pad = _tracks.Length.ToString().Length;
            for (int i = 1; i <= _tracks.Length; i++)
            {
                string tn = "";
                if (_multiTrackSplit)
                    tn = $" (Track {i.ToString().PadLeft(pad, '0')})";
                string ext = _tracks[i - 1].TrackType == IndexTrackType.Audio ? _audioType : _binaryType;
                _tracks[i - 1].FileName = $"{_context.SourceImageName}{tn}.{ext}";
            }

            if (_container == ContainerType.Gdi)
            {
                _container = ContainerType.Cue;
                _context.Log?.Info(() => "GDI not supported for non-GDRom images, CUE will be used");
            }
        }

        public override void Process(ISection section)
        {
            base.Process(section);

            // Open the first output file on the very first section, regardless of ImageOffset.
            // The old condition (section.ImageOffset == 0) never fires for audio-only CDs
            // where NKit's pipeline delivers sections starting at the first track's ImageOffset
            // (e.g. 77,616 bytes = 33 × 2352 for a CUE disc with pre-leadin), causing the split
            // cascade to fire immediately and all tracks to be misrouted.
            if (!this._firstPartOpened)
            {
                this._firstPartOpened = true;
                this.OutStream.NewPart(Path.GetFileNameWithoutExtension(_tracks[0].FileName), Path.GetExtension(_tracks[0].FileName), true);
            }
            writeData(section.Encrypted, 0, (int)section.Size); //decrypted if no encryption
        }

        public void Patched(ISection section)
        {
        }

        public override void ProcessResults()
        {
            base.ProcessingComplete();

            string fn = $"{Path.GetFileName(_context.SourceImageName)}.{_container.ToString().ToLower()}";

            int blockIdx = 0;
            long off = 0;

            foreach (SourceFileTrack trk in _tracks)
            {
                trk.Blocks = (int)(trk.Size / trk.BlockSize);
                trk.BlockIdx = blockIdx;
                trk.Pad = 0;
                trk.ImageOffset = off;
                off += trk.Size;
                blockIdx += trk.Blocks;
            }

            string file;
            if (_storedIndexFileRaw != null)
            {
                // Expand from NKit-written CHD: use the stored original CUE/GDI verbatim,
                // updating only the FILE entry filename(s) to match the actual output BIN names.
                // This preserves FLAGS, INDEX 00 pregap entries, track types, comments, and all
                // other CUE directives that regeneration from CHT2 would lose.
                string storedText = System.Text.Encoding.ASCII.GetString(_storedIndexFileRaw);
                if (_split)
                {
                    // Split: replace each FILE entry with the corresponding track filename.
                    // The regex matches FILE "..." BINARY or FILE "..." WAVE (case-insensitive).
                    int trackIdx = 0;
                    SourceFileTrack[] sortedTracks = _tracks;
                    storedText = System.Text.RegularExpressions.Regex.Replace(
                        storedText,
                        @"FILE\s+""[^""]*""\s+\S+",
                        m =>
                        {
                            if (trackIdx >= sortedTracks.Length)
                                return m.Value;
                            string outName = Path.GetFileName(sortedTracks[trackIdx].FileName);
                            string format  = sortedTracks[trackIdx].TrackType == IndexTrackType.Audio ? "WAVE" : "BINARY";
                            trackIdx++;
                            return $"FILE \"{outName}\" {format}";
                        },
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                }
                else
                {
                    // Joined: single FILE entry pointing to the merged BIN.
                    string outName = $"{Path.GetFileName(_context.SourceImageName)}.{_binaryType}";
                    storedText = System.Text.RegularExpressions.Regex.Replace(
                        storedText,
                        @"FILE\s+""[^""]*""\s+\S+",
                        $"FILE \"{outName}\" BINARY",
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                }
                file = storedText;
                _context.Log?.Info(() => "Using stored original index file for 1:1 expand round-trip");
            }
            else if (_container == ContainerType.Toc)
                file = IndexFile.ToToc(_tracks.Select(a => Path.GetFileName(a.FileName)).ToList(), _context.ImageInfo.CdDiscType ?? CdType.Cdrom, _tracks);
            else
                file = IndexFile.ToCue(_tracks.Select(a => Path.GetFileName(a.FileName)).ToList(), _split, _tracks);

            base.OutStream.WriteAdditionalFile(Encoding.Default.GetBytes(file), 0, -1, fn, true, true);

            base.ProcessResults();
        }

        private void writeData(byte[] buff, int offset, int sz)
        {
            int files = this.OutStream.ChecksummedFiles.Count;
            if (files >= _tracks.Length)
                return; // all declared tracks written, discard any trailing section
            SourceFileTrack t = _tracks[files];
            int total = 0;

            while (total != sz)
            {
                if (!_pastLastTrack && _split && t.Size == base.OutStream.Position)
                {
                    if (files + 1 >= _tracks.Length)
                    {
                        // No next track: extra data beyond the last declared track (e.g. Datel
                        // discs that place filler or a hidden track after the TOC entry). Write
                        // it into the last track's output file rather than dropping it, so the
                        // round-trip is lossless.
                        _pastLastTrack = true;
                    }
                    else
                    {
                        bool cached = false;
                        t = _tracks[files + 1];
                        this.OutStream.NewPart(Path.GetFileNameWithoutExtension(t.FileName), Path.GetExtension(t.FileName), true);
                        if (cached)
                            return; //don't write next track
                    }
                }

                int write = (!_split || _pastLastTrack) ? sz - total : (int)Math.Min(sz - total, t.Size - base.OutStream.Position);
                // TODO: When _outputSectorSize == 2048 and source is 2352, strip 16-byte sector headers
                // and 288-byte EDC/ECC tails per sector. Requires sector-aligned iteration over the buffer.
                // CdSector.PayloadOffset(track.TrackType) gives the header size for each track type.
                base.OutStream.Write(buff, offset + total, write); //decrypted if no encryption
                total += write;
            }
        }

    }
}