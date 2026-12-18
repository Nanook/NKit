using System;
using System.Collections.Generic;

namespace Nanook.NKit.Iso.Iso9660
{
    internal class FstContext
    {
        private OrderedList<IFsFile> _files;
        private FidelityFileList _fidelityFiles;
        private OrderedList<FstFile> _missing;
        private OrderedList<FstFile> _ahead;
        private AreaInfo _areaInfo;
        private ImageHeader _header;
        private Dictionary<FsType, ImageHeaderPvd> _pvd;
        private Dictionary<long, FstFolder> _dirFolders; // keyed by FsOffset; shared between processDirectory and processPathTable
        private RangeResult _rr;
        private IBuffer _curr;
        private byte[] _fsBuff;
        private int _fsBuffUsed;

        public byte[] FsBuff => _fsBuffUsed == 0 ? null : _fsBuff;
        public int FsBuffSize => _fsBuffUsed;
        public int FsBuffClear() => _fsBuffUsed = 0;
        public ImageHeader Header => _header;
        public Dictionary<FsType, ImageHeaderPvd> Pvd => _pvd;
        public OrderedList<IFsFile> FileSystem => _files;
        public OrderedList<FstFile> Ahead => _ahead;
        public FidelityFileList FidelityFiles => _fidelityFiles;
        public long PhysicalVolumeSize { get; internal set; }

        public FstContext(ImageHeader header, AreaInfo areaInfo, IFixData fixData)
        {
            _fsBuff = new byte[0x400 * 0x400]; //1MiB
            _fsBuffUsed = 0;
            _rr = new RangeResult();
            _header = header;
            _areaInfo = areaInfo;
            FixData = fixData;
            _pvd = new Dictionary<FsType, ImageHeaderPvd>();
            _pvd.Add(FsType.System, ImageHeaderPvd.CreateSystem());
            _files = new OrderedList<IFsFile>(a => a.FsOffset, false);
            _ahead = new OrderedList<FstFile>(a => a.FsOffset, false);
            _missing = new OrderedList<FstFile>(a => a.FsOffset, false);
            _fidelityFiles = new FidelityFileList();
            _dirFolders = new Dictionary<long, FstFolder>();
        }

        public RangeResult Match => _rr;
        public long AreaFsOffset => _areaInfo.FsOffset;
        public long BaseOffset => _areaInfo.BaseOffset;
        public int BlockFsSize => _areaInfo.BlockFsSize;

        /// <summary>
        /// Register the named <see cref="FstFolder"/> for the directory extent at
        /// <paramref name="fsOffset"/>. Called by both <c>processDirectory</c> (when it creates
        /// the folder early, before <c>processPathTable</c> runs) and by <c>processPathTable</c>
        /// (normal case). The shared dictionary prevents duplicate <see cref="FstFolder"/>
        /// objects in <c>parent.Folders</c> when both callers visit the same extent.
        /// </summary>
        internal void RegisterDirFolder(long fsOffset, FstFolder folder)
        {
            _dirFolders[fsOffset] = folder;
        }

        /// <summary>
        /// Returns true and sets <paramref name="folder"/> when a named folder for the directory
        /// extent at <paramref name="fsOffset"/> has already been registered.
        /// </summary>
        internal bool TryGetDirFolder(long fsOffset, out FstFolder folder)
        {
            return _dirFolders.TryGetValue(fsOffset, out folder);
        }

        /// <summary>Returns the canonical internal name for a directory extent item.</summary>
        internal static string DirExtentName(long fsOffset) => $"__fst_{fsOffset:X}";

        public IFixData FixData { get; internal set; }

        public long FsOffToOff(long offset) => Buffer.FsOffsetToOffset(offset, _areaInfo.BlockSize, _areaInfo.BlockFsOffset, _areaInfo.BlockFsSize, false);
        public FstFile Current(IBuffer buffer, Func<FstFile, byte[], int, long> getSize)
        {
            _curr = buffer;
            while (_ahead.Count > 0)
            {
                FstFile f = _ahead[0];
                long fOffset = FsOffToOff(f.FsOffset);
                if (fOffset >= buffer.ImageOffset + buffer.Size)
                    break; // the next pending extent starts beyond this buffer - wait for next block

                // Guard: if this entry's FS offset is beyond the physical volume (truncated disc /
                // malformed PVD sector count), TestFsRange could overflow (now handled by
                // TestRangeBounds clamping), but as a belt-and-suspenders defence remove the
                // entry if its FS offset lies so far beyond the volume start that even the
                // offset-from-buffer would overflow int.  Entries whose f.FsOffset is simply
                // BEFORE buffer.FsOffset are normal ongoing multi-section files (e.g. BIG.DAT
                // started in section 0 but continues here) - leave them in _ahead.
                long bufferOffsetL = f.FsOffset - buffer.FsOffset;
                if (bufferOffsetL > int.MaxValue)
                {
                    _ahead.RemoveAt(0);
                    continue;
                }

                if (f.FsSize == -1)
                {
                    long relOffset = fOffset - buffer.AreaOffset;
                    // Guard: relOffset must fit in an int and land inside the buffer.
                    int relOffsetInt = (relOffset >= 0 && relOffset < buffer.Size) ? (int)relOffset : 0;
                    f.FsSize = getSize == null ? BlockFsSize : getSize(f, buffer.Decrypted, relOffsetInt);
                    setFileAnalysis(_files.KeyIndex(f.FsOffset, out _));
                }

                buffer.TestFsRange(f.FsOffset, f.FsSize, _rr);
                if (_rr.IsMatch)
                {
                    if (f.Type != FsItemType.File)
                    {
                        if (_rr.RangeOffset == 0)
                            _fsBuffUsed = 0;
                        if (f.FsSize > _fsBuff.Length)
                        {
                            // Cap to prevent overflow on a malformed/huge FsSize from a truncated
                            // disc. Real directory extents are at most a few megabytes.
                            const int maxDirExtent = 64 * 1024 * 1024; // 64 MiB hard cap
                            int allocSize = (int)Math.Min(f.FsSize, maxDirExtent);
                            _fsBuff = new byte[allocSize + 0x400];
                        }
                        // Guard: cap the read to what _fsBuff can actually hold. For very large
                        // CUE images cached as one buffer, _rr.Size may exceed the 64 MiB-capped
                        // allocation and would crash Buffer.Copy with "destination array too small".
                        int readSize = Math.Min(_rr.Size, _fsBuff.Length - _fsBuffUsed);
                        if (readSize > 0)
                        {
                            buffer.ReadFs(_rr.BufferOffset, _fsBuff, _fsBuffUsed, 0x8000, 0, 0x8000, readSize);
                            _fsBuffUsed += readSize;
                        }
                    }
                    if (_rr.RangeComplete)
                    {
                        _ahead.RemoveAt(0);
                        return f;
                    }
                }
                break; // entry is in this buffer's range but not yet complete - wait for more data
            }
            return null;
        }

        public int Index(long fsOffset) => _files.KeyIndex(fsOffset, out _);
        public int Index(long fsOffset, out bool existed) => _files.KeyIndex(fsOffset, out existed);
        public int AheadIndex(long fsOffset) => _ahead.KeyIndex(fsOffset, out _);
        public int AheadIndex(long fsOffset, out bool existed) => _ahead.KeyIndex(fsOffset, out existed);

        internal void UpdateSize(FstFile file, long fsSize)
        {
            setFileAnalysis(_files.KeyIndex(file.FsOffset, out _));
            if (file.FsSize != fsSize)
            {
                file.FsSize = fsSize;
                Current(_curr, null); //refresh
            }
        }

        internal void UpdateGapToFile(FstFile file, out int index, out bool exists)
        {
            index = _files.InsertIfMissing(file, out exists);
            if (!exists)
            {
                setFileAnalysis(index);
                setFileAnalysis(index - 1);
            }
        }

        /// <summary>
        /// Re-runs gap analysis for a file whose FsSize was set AFTER initial insertion.
        /// This corrects PostGapFsOffset/PostGapSize which are skipped when FsSize=-1 at
        /// insert time (e.g. directory entries resolved via processDirectory before Current()).
        /// Also refreshes the predecessor's PostGapSize.
        /// </summary>
        internal void RefreshFileAnalysis(FstFile file)
        {
            int idx = _files.KeyIndex(file.FsOffset, out bool found);
            if (!found) return;
            setFileAnalysis(idx);
            if (idx > 0) setFileAnalysis(idx - 1);
        }

        public FstFile AddMissing(FstFile file)
        {
            Add(file.FsOffset, file.Links, lnks => file, out int index, out _);
            _files.Remove(file);
            _ahead.Remove(file);
            _missing.Add(file);
            return file;
        }

        public FstFile Add(long fsOffset, IEnumerable<FstLink> links, Func<IEnumerable<FstLink>, FstFile> createFile, out int index, out bool existed)
        {
            existed = false;
            index = _files.KeyIndex(fsOffset, out bool exists);
            FstFile f;
            if (!exists)
            {
                _files.Insert(index, f = createFile(links));
                setFileAnalysis(index);
                _ahead.InsertIfMissing(f, out bool _);
            }
            else
                FstLink.Merge(links, (f = (FstFile)_files[index]).Links);
            return f;
        }

        public FstFile AddFile(FstFolder folder, string name, FsType fsType, long fsOffset, long size, FsItemType type) => AddFile(folder, name, fsType, fsOffset, size, type, false, FsBlockEndian.Both, out _, out _);

        public FstFile AddFile(FstFolder folder, string name, FsType fsType, long fsOffset, long size, FsItemType type, bool isSystem, FsBlockEndian endian) => AddFile(folder, name, fsType, fsOffset, size, type, isSystem, endian, out _, out _);

        public FstFile AddFile(FstFolder folder, string name, FsType fsType, long fsOffset, long size, FsItemType type, bool isSystem) => AddFile(folder, name, fsType, fsOffset, size, type, isSystem, FsBlockEndian.Both, out _, out _);

        public FstFile AddFile(FstFolder folder, string name, FsType fsType, long fsOffset, long size, FsItemType type, bool isSystem, FsBlockEndian endian, out int index, out bool existed)
        {
            existed = false;
            index = _files.KeyIndex(fsOffset, out bool exists);
            FstFile f;
            if (!exists)
            {
                f = new FstFile(folder, name, fsType, fsOffset, size, type) { Endian = endian, IsSystemFile = isSystem };
                _files.Insert(index, f);
                setFileAnalysis(index);
                if (f.Type != FsItemType.File)
                {
                    // Skip directory extents whose FS offset lies beyond the physical volume.
                    // A truncated disc or malformed PVD sector-count can produce entries with
                    // LBAs past the end of the BIN file; chasing them causes an integer overflow
                    // when converting the raw image offset back to a buffer-relative int.
                    // PhysicalVolumeSize is in raw image bytes; FsOffToOff converts FS offset to raw.
                    bool beyondVolume = PhysicalVolumeSize > 0 && FsOffToOff(fsOffset) >= PhysicalVolumeSize;
                    if (!beyondVolume)
                        _ahead.InsertIfMissing(f, out bool _);
                }
                _fidelityFiles.Add(f);
            }
            else
            {
                f = (FstFile)_files[index];
                // Check if a larger incoming size would overlap the next file in the OrderedList.
                // If so, it's a genuine shared-extent/overlap (SSIF-like) that needs fidelity tracking.
                bool largerOverlapsNext = false;
                if (size > f.FsSize && index + 1 < _files.Count)
                    largerOverlapsNext = (fsOffset + size) > _files[index + 1].FsOffset;

                // Case-insensitive name match = same logical file from different FS view
                // (e.g., ISO9660 uppercase vs UDF/Joliet mixed case). Always merge these
                // regardless of size differences (CDXA sectors cause size discrepancies).
                // However, do NOT override largerOverlapsNext - if the larger size genuinely
                // overlaps the next file (e.g., PS1 CDXA extended data), it must go to collision.
                bool isSameLogicalFile = string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase);

                if ((f.FsSize == size || f.Type != type || f.Name == name || f.IsSystemFile || isSystem
                    || size == 0 || f.FsSize == 0 || size > f.FsSize || isSameLogicalFile)
                    && !largerOverlapsNext)
                {
                    // Merge: just update links. This covers same-size aliases, different types,
                    // same-name multi-fs views, system entries, zero-length placeholders, AND
                    // cases where a larger size is reported from a different filesystem view
                    // (e.g., Joliet vs ISO9660 size discrepancy due to CDXA sectors).
                    // The first-registered size is kept (original behavior).
                    bool insertedLink = false;
                    f.Links.InsertIfMissing(new FstLink(folder, name, fsType, size), out insertedLink);
                    // Add to parent's Files list to maintain VFS references across filesystem views.
                    if (f.Parent != null)
                        ((FstFolder)f.Parent).Files.Add(f);
                }
                else // collision - genuinely different file at same offset (smaller size or overlapping larger size)
                {
                    // Maintain VFS reference for the existing file (matches original unconditional merge behavior).
                    if (f.Parent != null)
                        ((FstFolder)f.Parent).Files.Add(f);

                    // Same offset + smaller size = genuinely different file → add to fidelity only
                    // For SSIF/m2ts shared extents (FsItemType.File, non-system, different name):
                    // use null parent to avoid VFS count inflation.
                    // For all other cases: use real parent to preserve the folder tree.
                    FstFolder parent = (type == FsItemType.File && !isSystem) ? null : folder;
                    FstFile collision = new FstFile(parent, name, fsType, fsOffset, size, type)
                    { Endian = endian, IsSystemFile = isSystem };
                    if (parent == null)
                    {
                        // Manually set parent link without adding to folder.Files
                        collision.Links.Clear();
                        collision.Links.Add(new FstLink(folder, name, fsType));
                    }
                    _fidelityFiles.Add(collision);
                    // Return the collision for regular files so split-parts tracking references
                    // the correct entry. For system/directory entries, return the winner since
                    // callers use the return value for structural navigation.
                    if (type == FsItemType.File)
                        f = collision;
                }
            }

            return f;
        }

        private void setFileAnalysis(int idx)
        {
            FstFile f = (FstFile)_files[idx];
            if (idx == _files.Count - 1)
            {
                if (idx > 0)
                    ((FstFile)_files[_files.Count - 2]).IsLastFile = false;
                f.IsLastFile = true;
            }

            if (idx > 0) //set gap from previous file
            {
                FstFile f2 = (FstFile)_files[idx - 1];
                if (f2.FsSize != -1)
                {
                    f2.PostGapFsOffset = f2.FsOffset + f2.FsSize;
                    f2.PostGapSize = f.FsOffset - f2.PostGapFsOffset;
                }
            }

            if (f.FsSize != -1)
            {
                f.PostGapFsOffset = f.FsOffset + f.FsSize;
                if (idx + 1 < _files.Count)
                {
                    FstFile f2 = (FstFile)_files[idx + 1];
                    f.PostGapSize = f2.FsOffset - f.PostGapFsOffset;
                }
                else
                    f.PostGapSize = this.PhysicalVolumeSize - f.PostGapFsOffset;
            }
        }

    }

}