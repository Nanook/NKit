using Nanook.GrindCore;
using Nanook.GrindCore.DeflateZLib;
using Nanook.NKit.Chd;
using Nanook.NKit.Configuration;
using Nanook.NKit.Steps.Shared;
using System.Collections.Generic;
using System;
using System.IO;
using System.Linq;
using System.Text;

namespace Nanook.NKit
{
    /// <summary>
    /// Converts a multi-track CD/GD-ROM image (PS1, PS2, Dreamcast, Saturn, Sega CD,
    /// PC Engine, CD-i, etc.) to a CHD V5 file using the native <see cref="ChdWriter"/>.
    ///
    /// Config string: chd[:codecs[:level[:hunksize[:parallelism]]]] — same as ConvertRawChdStep.
    ///
    /// Writes chdman-compatible CHT2 track metadata for each track (included in the
    /// metadata SHA-1 chain) and an NKit V2 source-checksum entry (ignored by MAME).
    /// </summary>
    internal sealed class ConvertIsoChdStep : StepBase, IStep
    {
        // 8 CD frames × 2448 bytes = chdman createcd default hunk size (matches MAME/chdman).
        // Each frame = 2352 bytes raw sector data + 96 zero subchannel bytes.
        private const uint _CdHunkBytes = 8u * 2448u;   // = 19,584
        private const uint _CdUnitBytes = 2448u;         // sector + subchannel
        private const int  _CdSubBytes  = 96;            // zero subchannel appended per sector

        // CHD metadata tags
        private const uint _TagCht2 = 0x43485432u; // "CHT2" — CD track metadata (chdman compat)
        private const uint _TagChgd = 0x43484744u; // "CHGD" — GD-ROM track metadata (chdman compat)
        private const uint _TagNkit = 0x4E4B4954u; // "NKIT" — NKit V2 source checksums

        // Track metadata format strings
        // CHT2: CD-ROM (without PAD field)
        private const string _Cht2Format = "TRACK:{0} TYPE:{1} SUBTYPE:{2} FRAMES:{3} PREGAP:{4} PGTYPE:{5} PGSUB:{6} POSTGAP:{7}";
        // CHGD: GD-ROM (adds PAD field — extra padding frames added after the track in the CHD)
        private const string _ChgdFormat = "TRACK:{0} TYPE:{1} SUBTYPE:{2} FRAMES:{3} PAD:{4} PREGAP:{5} PGTYPE:{6} PGSUB:{7} POSTGAP:{8}";

        private IStepContext _context;
        private string _outName;
        private ChdFormatConfiguration _chdConfig;

        private SourceFileTrack[] _tracks;
        private bool _readData;
        private byte[] _subZeros;    // 96 zero subchannel bytes appended per sector
        private byte[] _padFrame;    // 2448 zero bytes for 4-frame boundary padding between tracks
        private byte[] _swapBuf;     // temp buffer for LE→BE CDDA byte-swap on write
        private int _currentTrackIdx;         // which track we are currently writing sectors for
        private int _sectorsWrittenForTrack;  // how many sectors written so far for _currentTrackIdx
        private byte[] _slotHdrBytes;

        private string _tempChdPath;
        private FileStream _tempChdStream;
        private ChdWriter _chdWriter;

        internal override bool ContractReqPatch => false;
        internal override bool ContractReqChk => true;  // source checksums for NKIT metadata
        internal override bool ContractFullScan => true;
        internal override bool ContractIsLossy => false;
        internal override bool ContractIsExpand => false;
        internal override bool ContractIsFix => false;
        internal override OutputType ContractOutputType => OutputType.Image;
        internal override bool ContractCanCrc => true;
        internal override bool ContractCanHash => true;
        internal override string ComponentTag => LogScopes.StepConvertIsoChd;

        public override string ProposedName()
        {
            return $"{_outName}.{ConfigSettingsConstants.FormatChd}";
        }

        internal ConvertIsoChdStep(IStepContextConstruct context)
        {
            base.CheckContract(context.StepInfo);
            _outName = context.SourceImageName;

            string configStr = string.IsNullOrWhiteSpace(context.StepConfig)
                ? ConfigSettingsConstants.FormatChd
                : context.StepConfig;

            _chdConfig = ConfigSettingsFormatParser.ParseFormatConfiguration(configStr, context.SystemType) as ChdFormatConfiguration
                ?? new ChdFormatConfiguration();

            foreach (string warning in _chdConfig.Warnings)
                context.Log?.Info(() => $"CHD: {warning}");

            context.AddSettingsInfo("ConvertTo",
                $"{ConfigSettingsConstants.DisplayFormatChd} (CD) codecs:{string.Join(",", _chdConfig.Codecs)} level:{_chdConfig.CompressionLevel} block:{_CdHunkBytes}b par:{_chdConfig.Parallelism}");
        }

        public override void Initialise(IStepContext context)
        {
            base.Initialise(context);
            _context = context;
            _readData = false;

            _tracks = _context.ImageInfo.Tracks?.Select(a => a.Clone()).ToArray() ?? Array.Empty<SourceFileTrack>();

            _subZeros = new byte[_CdSubBytes];
            _padFrame = new byte[_CdUnitBytes]; // 2448 zero bytes for 4-frame boundary padding
            _sectorsWrittenForTrack = 0;
            _currentTrackIdx = 0;

            // Logical image size: each track contributes (Blocks + padding) × _CdUnitBytes.
            // chdman pads every track to the next 4-frame boundary; ChdMetaData.Parse uses
            // the same formula when computing LogicalOffset on readback.
            long logicalImageSize = _tracks.Length > 0
                ? _tracks.Sum(t => (long)(t.Blocks + (4 - t.Blocks % 4) % 4) * _CdUnitBytes)
                : _context.ImageSize;

            string stem = Path.GetRandomFileName();
            _tempChdPath = Path.Combine(Path.GetTempPath(), $"nkit_chdcd_{stem}.chd");

            _tempChdStream = new FileStream(
                _tempChdPath,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 0x100000,
                FileOptions.SequentialScan);

            _chdWriter = new ChdWriter(
                _tempChdStream,
                logicalImageSize,
                hunkBytes:   _CdHunkBytes,
                unitBytes:   _CdUnitBytes,
                codecNames:  _chdConfig.Codecs,
                level:       _chdConfig.CompressionLevel,
                parallelism: _chdConfig.Parallelism);
        }

        public override void Process(ISection section)
        {
            base.Process(section);

            if (!_readData)
            {
                _readData = true;
                base.OutStream.NewPart(_outName, ConfigSettingsConstants.FormatChd, true);
            }

            // Determine the track this section belongs to — needed for sector size and
            // whether CDDA byte-swap applies.  Audio sectors are stored big-endian in the
            // CHD (chdman convention) so we swap each pair of bytes (LE PCM → BE PCM) before
            // writing.  On readback ChdAsIso.Read applies the same swap, restoring LE PCM.
            SourceFileTrack track = null;
            foreach (SourceFileTrack t in _tracks)
            {
                if (section.ImageOffset >= t.ImageOffset && section.ImageOffset < t.ImageOffset + t.Size)
                {
                    track = t;
                    break;
                }
            }
            int sectorSize = track?.BlockSize ?? 2352;
            bool isAudio   = track?.TrackType == IndexTrackType.Audio;
            int padBytes   = (int)_CdUnitBytes - sectorSize;

            byte[] data = section.Encrypted;
            int dataLen  = (int)section.Size;

            int pos = 0;
            while (pos < dataLen)
            {
                int take = Math.Min(sectorSize, dataLen - pos);
                // chdman convention: CD audio is stored as big-endian PCM for all codecs.
                // Swap pairs of bytes (LE PCM → BE PCM) before writing.  ChdAsIso.Read
                // applies the reverse swap to restore LE PCM for the pipeline.
                if (isAudio && take > 0)
                {
                    if (_swapBuf == null || _swapBuf.Length < take)
                        _swapBuf = new byte[take];
                    for (int s = 0; s < take - 1; s += 2)
                    {
                        _swapBuf[s]     = data[pos + s + 1];
                        _swapBuf[s + 1] = data[pos + s];
                    }
                    _chdWriter.WriteData(_swapBuf, 0, take);
                }
                else
                {
                    _chdWriter.WriteData(data, pos, take);
                }

                // Append zero subchannel bytes to reach _CdUnitBytes per sector.
                // After each complete sector, also check for track-boundary padding.
                // chdman pads every track to the next 4-frame boundary; ChdMetaData.Parse
                // accounts for this when computing LogicalOffset on readback.
                if (take == sectorSize)
                {
                    if (padBytes > 0)
                        _chdWriter.WriteData(_subZeros, 0, padBytes);

                    _sectorsWrittenForTrack++;

                    while (_currentTrackIdx < _tracks.Length &&
                           _sectorsWrittenForTrack >= _tracks[_currentTrackIdx].Blocks)
                    {
                        int tBlocks       = _tracks[_currentTrackIdx].Blocks;
                        int paddingFrames = (4 - (tBlocks % 4)) % 4;
                        for (int p = 0; p < paddingFrames; p++)
                            _chdWriter.WriteData(_padFrame, 0, (int)_CdUnitBytes);
                        _currentTrackIdx++;
                        _sectorsWrittenForTrack = 0;
                    }
                }

                pos += take;
            }
        }

        public void Patched(ISection section)
        {
        }

        public override void ProcessResults()
        {
            base.ProcessingComplete(); // populates Context.Result.InFileParts

            try
            {
                // CHT2 entries: one per track, chdman-compatible, flag=0x01 (included in sha1)
                this.addCht2Metadata();

                // NKIT entry: source checksums, flag=0 (not in sha1 chain, ignored by MAME)
                this.addNKitMetadata();

                _chdWriter.Complete();

                // Write the minimal NKit slot header AFTER Complete() so there is no race
                // between PatchNkitHeader's seek-to-124 and the compression workers that are
                // still writing hunk data before Complete() drains the queue.
                if (_slotHdrBytes != null && _slotHdrBytes.Length <= Nanook.NKit.Chd.ChdWriter.NkitSlotSize)
                    _chdWriter.PatchNkitHeader(_slotHdrBytes);

                _chdWriter.Dispose();
                _chdWriter = null;

                _context.Log?.Info(() => $"CHD (CD) encoded; piping to output...");

                _tempChdStream.Seek(0, SeekOrigin.Begin);
                byte[] buf = new byte[0x80000];
                int read;
                while ((read = _tempChdStream.Read(buf, 0, buf.Length)) > 0)
                    base.OutStream.Write(buf, 0, read);
            }
            finally
            {
                cleanupTemp();
            }

            base.ProcessResults();
        }

        private void addCht2Metadata()
        {
            if (_tracks == null || _tracks.Length == 0)
                return;

            // Dreamcast GD-ROM uses CHGD metadata (adds PAD field) so chdman recognises
            // the disc as a GD-ROM and extracts it as a GDI.  For all other CD systems
            // the standard CHT2 format is used.
            bool isGdRom = _context.SystemType == SystemType.Dreamcast;

            foreach (SourceFileTrack trk in _tracks)
            {
                string typeStr   = trackTypeString(trk);
                string subStr    = trk.SubSize > 0 ? "RW" : "NONE";
                string pgTypeStr = trk.PreGap > 0 && trk.PreGapDataSize > 0 ? typeStr : "NONE";
                string pgSubStr  = trk.PreGap > 0 && trk.SubSize > 0 ? subStr : "NONE";

                string text;
                uint   tag;

                if (isGdRom)
                {
                    // GDROM_TRACK_METADATA_FORMAT: PAD comes after FRAMES
                    text = string.Format(_ChgdFormat,
                        trk.TrackIndex,
                        typeStr,
                        subStr,
                        trk.Blocks,
                        trk.Pad,       // extra padding frames from the original GDI
                        trk.PreGap,
                        pgTypeStr,
                        pgSubStr,
                        trk.PostGap);
                    tag = _TagChgd;
                }
                else
                {
                    text = string.Format(_Cht2Format,
                        trk.TrackIndex,
                        typeStr,
                        subStr,
                        trk.Blocks,
                        trk.PreGap,
                        pgTypeStr,
                        pgSubStr,
                        trk.PostGap);
                    tag = _TagCht2;
                }

                byte[] data = Encoding.ASCII.GetBytes(text + '\0');
                _chdWriter.AddMetadataEntry(tag, 0x01, data); // flag=CHD_MDFLAGS_CHECKSUM
            }
        }

        /// <summary>
        /// Maps NKit's <see cref="IndexTrackType"/> to the chdman CHT2 TYPE string.
        /// Inverse of ChdMetaData.processType().
        /// </summary>
        private static string trackTypeString(SourceFileTrack trk)
        {
            switch (trk.TrackType)
            {
                case IndexTrackType.Audio:
                    return "AUDIO";
                case IndexTrackType.Mode1:
                    return "MODE1/2048";
                case IndexTrackType.Mode1Raw:
                    return "MODE1/2352";
                case IndexTrackType.Mode2Form1:
                    return "MODE2/2048";
                case IndexTrackType.Mode2Form2:
                    return "MODE2/2324";
                case IndexTrackType.Mode2:
                    return "MODE2/2336";
                case IndexTrackType.Mode2FormMix:
                    return "MODE2_FORM_MIX";
                case IndexTrackType.Mode2Raw:
                    return "MODE2/2352";
                default:
                    return trk.BlockSize == 2352 ? "MODE1/2352" : "MODE1/2048";
            }
        }

        private void addNKitMetadata()
        {
            if (_context.Result.InFileParts == null || _context.Result.InFileParts.Count() == 0)
                return;

            Checksums chk = _context.Result.InFileParts[0].Checksums;
            if (chk == null)
                return;

            // Build an in-memory ZIP bundle with the original index file (CUE/GDI) and any
            // additional sidecar files associated with the source.  Storing a ZIP rather than
            // a single raw file allows future callers to include multiple files (SBI, M3U, etc.)
            // and supports folder structure — all in-memory, no temp files.
            byte[] indexRaw      = _context.SourceFile.IndexFile?.Data;
            string indexFileName = _context.SourceFile.IndexFile?.FileName;
            bool   hasIndex      = indexRaw != null && indexRaw.Length > 0 && !string.IsNullOrEmpty(indexFileName);

            byte[] zipCompressed  = null;
            int    zipUncompLen   = 0;

            if (hasIndex)
            {
                List<SidecarEntry> entries = new List<SidecarEntry>();
                // Primary index as the first entry (using just the filename, not the full path)
                entries.Add(new SidecarEntry(System.IO.Path.GetFileName(indexFileName), indexRaw));

                // Future: add additional sidecar files (SBI, M3U, extra BINs…) here

                byte[] zipRaw = SidecarZip.Build(entries);
                zipUncompLen  = zipRaw.Length;
                zipCompressed = compressZipBytes(zipRaw);
            }

            bool hasIndexFile = hasIndex && zipCompressed != null;

            NKitHeader nkitHdr = new NKitHeader(
                version: 2,
                hasSize: false,
                hasCrc32: true,
                hasMd5: true,
                hasSha1: true,
                hasXxhash64: true,
                keyType: HeaderKeyType.None,
                keyLen: 0,
                isEncrypted: false,
                hasExtraData: false,
                hasIndexFile: hasIndexFile);
            nkitHdr.Checksums = chk;

            if (hasIndexFile)
            {
                nkitHdr.IndexFileName            = SidecarZip.ZipFileName; // "sidecar.zip"
                nkitHdr.IndexFileUncompressedLen = zipUncompLen;
                nkitHdr.IndexFileData            = zipCompressed; // triggers Length recompute
            }

            byte[] nkitBytes = nkitHdr.ToArray();
            _chdWriter.AddMetadataEntry(_TagNkit, 0, nkitBytes); // flag=0: not in SHA-1 chain

            // Build a minimal NKit header (checksums only) for the CHD reserved slot.
            // The actual write is deferred to after Complete() to avoid a race condition
            // with the compression workers.
            NKitHeader slotHdr = new NKitHeader(
                version: 2,
                hasSize: false,
                hasCrc32: true,
                hasMd5: true,
                hasSha1: true,
                hasXxhash64: true,
                keyType: HeaderKeyType.None,
                keyLen: 0,
                isEncrypted: false,
                hasExtraData: false,
                hasIndexFile: false);
            slotHdr.Checksums = chk;
            _slotHdrBytes = slotHdr.ToArray();
        }

        /// <summary>
        /// Outer-compresses a ZIP byte buffer using GrindCore Deflate for storage in the
        /// NKit header slot.  Returns the original bytes when compression gives no benefit
        /// (the caller detects this via <c>compressedLen == uncompressedLen</c>).
        /// </summary>
        private static byte[] compressZipBytes(byte[] raw)
        {
            if (raw == null || raw.Length == 0)
                return raw;

            // Upper bound: outer-deflate of an already-compressed ZIP rarely helps,
            // but we try anyway; the fallback returns the raw bytes.
            byte[] outBuf = new byte[raw.Length + 1024];
            int compLen = outBuf.Length;

            using (DeflateBlock deflate = new DeflateBlock(new CompressionOptions
            {
                Type      = (CompressionType)9,
                BlockSize = raw.Length
            }))
            {
                CompressionResultCode rc = deflate.Compress(raw, 0, raw.Length, outBuf, 0, ref compLen);
                if (rc != CompressionResultCode.Success || compLen >= raw.Length)
                    return raw; // store raw if compression gave no benefit
            }

            byte[] result = new byte[compLen];
            Array.Copy(outBuf, 0, result, 0, compLen);
            return result;
        }

        private void cleanupTemp()
        {
            try { _chdWriter?.Dispose(); } catch { }
            _chdWriter = null;
            try { _tempChdStream?.Dispose(); } catch { }
            _tempChdStream = null;
            try { if (_tempChdPath != null && File.Exists(_tempChdPath)) File.Delete(_tempChdPath); } catch { }
        }
    }
}
