using System.Collections.Generic;
using System.Linq;

namespace Nanook.NKit.Iso.Iso9660
{
    internal class FstIso9660 : IFstIso
    {
        //private long _eltoritoOffset;

        private FstContext _ctx;
        public FstIso9660(FstContext context)
        {
            _ctx = context;
        }

        public bool IsUdf => false;
        public long GetSize(FstFile match, byte[] buff, int offset)
        {
            if (match.Type == FsItemType.DirectoryEntry) //grab and return the size from the first block
                return FileSystemDirectoryEntry.GetSize(buff, offset);
            return _ctx.BlockFsSize;
        }

        public void ReadSystemData(FstFile match, IBuffer buffer)
        {
            if (match.Type == FsItemType.PathTable)
                processPathTable(match);
            else if (match.Type == FsItemType.DirectoryEntry)
                processDirectories(match);
            else if (match.Type == FsItemType.BootCatalog)
                processBoot(match);
        }

        public void Setup(IBuffer buffer)
        {
        }

        private void processBoot(FstFile match)
        {
            int outSize;
            int buffSize = _ctx.FsBuffSize;
            FstFile f;

            bool complete = _ctx.Header.ElTorito.EnumEntries(_ctx.FsBuff, 0, buffSize, (int)match.FsSize, (off, sz) =>
                f = _ctx.AddFile((FstFolder)match.Parent, "bootImage", FsType.ElTorito, off, sz, FsItemType.File, false, match.Endian, out int index, out bool existed),
                out outSize);

            if (match.Links.Count == 1 && match.Links[0].FsType == FsType.ElTorito) //update if we haven't seen a file in any filesystem for the boot catalog
                _ctx.UpdateSize(match, outSize); //update to what was read
        }

        private void processPathTable(FstFile match)
        {
            int pos = 0;
            long baseOffset = _ctx.AreaFsOffset;
            long fsOffset = match.FsOffset;
            int blockFsSize = _ctx.BlockFsSize;
            List<FstFolder> dirTables = new List<FstFolder>();
            ImageHeaderPvd pvd = _ctx.Pvd[((FstFolder)match.Parent).FsType];
            dirTables.Add(pvd.RootFolder);
            while (pos < (int)match.FsSize)
            {
                PathTableRecord ptr = PathTableRecord.Parse(fsOffset + pos, blockFsSize, _ctx.FsBuff, pos, match.Endian == FsBlockEndian.Big, baseOffset);
                if (ptr.Size == 0)
                    return;

                int index = _ctx.Ahead.KeyIndex(ptr.ExtentOffset, out bool exists);
                FstFile f;
                if (exists) //Path table already processed for other endian (or pre-registered entry)
                {
                    f = _ctx.Ahead[index];
                    if (match.Endian != f.Endian)
                        f.Endian = FsBlockEndian.Both;
                    // For the root directory entry (pos==0), always create or reuse the FstFolder
                    // that the else branch would have created.  ImageHeaderPvd.cs pre-registers the
                    // root dir extent in _ahead, so processPathTable hits aheadExists=true for pos==0
                    // and would skip the folder creation, reducing VirtualFsTotalFoldersCount by 1.
                    // _dirFolders prevents duplicate FstFolder objects when multiple path tables
                    // (LE, BE, Joliet) all hit aheadExists=true for the same root extent.
                    if (pos == 0 && dirTables.Count > ptr.ParentDirectoryNo - 1)
                    {
                        FstFolder rootFld;
                        if (!_ctx.TryGetDirFolder(ptr.ExtentOffset, out rootFld))
                        {
                            rootFld = new FstFolder(pvd.GetNameString(ptr.DirectoryName, out bool isRomeo), pvd.Type, dirTables[ptr.ParentDirectoryNo - 1]);
                            if (isRomeo)
                                rootFld.Romeo = isRomeo;
                            _ctx.RegisterDirFolder(ptr.ExtentOffset, rootFld);
                        }
                        // pos==0: NOT added to dirTables (same as else branch behaviour for root dir)
                    }
                }
                else
                {
                    if (dirTables.Count > ptr.ParentDirectoryNo - 1)
                    {
                        FstFolder fld = new FstFolder(pvd.GetNameString(ptr.DirectoryName, out bool isRomeo), pvd.Type, dirTables[ptr.ParentDirectoryNo - 1]);
                        if (isRomeo)
                            fld.Romeo = isRomeo;
                        if (pos != 0) //root dir
                            dirTables.Add(fld);
                        f = _ctx.AddFile(dirTables.Last(), FstContext.DirExtentName(ptr.ExtentOffset), fld.FsType, ptr.ExtentOffset, -1, FsItemType.DirectoryEntry, true, match.Endian);
                        if (f.FsOffset == 0)
                            _ctx.AddMissing(f);
                    }
                    else //missing index
                    {
                    }

                }
                pos += ptr.Size;
            }
        }

        private void processDirectories(FstFile match)
        {
            Dictionary<string, FsFileParts> splitFiles = null;

            int pos = 0;
            int block = 0;

            while (pos + 1 < match.FsSize)
            {
                FstFile f = processDirectory(ref pos, match, out int index, out bool existed);
                if (pos == -1)
                    pos = (++block) * _ctx.BlockFsSize; //skip to next block
                else if (f != null)
                {
                    FsFileParts splitFile = null;
                    bool exists = splitFiles?.TryGetValue(f.Name, out splitFile) ?? false;
                    if (f.SplitIndex == -1 || exists)
                    {
                        if (splitFiles == null)
                            splitFiles = new Dictionary<string, FsFileParts> { { f.Name, splitFile = new FsFileParts() } };
                        else if (splitFile == null)
                            splitFiles.Add(f.Name, splitFile = new FsFileParts());
                        splitFile.Parts.Add(new FsFilePart() { FsFile = f });
                    }
                }
            }

            //sum the split files
            if (splitFiles != null)
            {
                foreach (KeyValuePair<string, FsFileParts> kv in splitFiles)
                {
                    int i = 0;
                    foreach (FsFilePart f in kv.Value.Parts)
                    {
                        f.OffsetInFile = kv.Value.Size; //current sum is the offset
                        f.Index = i++;
                        ((FstFile)f.FsFile).SplitIndex = f.Index;
                        ((FstFile)f.FsFile).SplitParts = kv.Value;
                        kv.Value.Size += ((FstFile)f.FsFile).FsSize; //sum
                    }

                }

            }
        }

        private FstFile processDirectory(ref int offset, FstFile match, out int index, out bool existed)
        {
            index = -1;
            existed = false;
            FstFile f = null;

            FileSystemDirectoryEntry fsEntry = FileSystemDirectoryEntry.Parse(match.FsOffset, _ctx.BlockFsSize, _ctx.FsBuff, offset, _ctx.AreaFsOffset);
            if (fsEntry == null)
                offset = -1; //no more entries
            else
            {
                offset += fsEntry.FsSize;

                bool parentPointer = fsEntry.ExtentOffset == match.Parent.Files[0].FsOffset; //parent folder pointer

                if (!parentPointer && fsEntry.ExtentOffset != match.FsOffset && fsEntry.ExtentOffset != 0) //not ourselves
                {
                    // For all entries (files AND subdirectories), call AddFile to
                    // trigger the merge path which maintains VFS folder.Files references.
                    FstFolder fld = (FstFolder)match.Parent;
                    bool isDirectoryEntry = (fsEntry.Flags & FileFlags.Directory) != 0;
                    string entryDisplayName = _ctx.Pvd[fld.FsType].GetNameString(fsEntry.Name, out bool isRomeo);
                    // For unencrypted areas, pre-register subdirectory extents in _ahead so the
                    // cursor processes them while section 0 is still in the buffer.  Without this,
                    // processPathTable (run when the path table section is fetched) is the only
                    // creator of these items.  If the path table sits in a later section the cursor
                    // has already passed the directory tables, so their FsSize is never resolved
                    // (FFFFFFFFFFFFFFFF in the scan).
                    // Only queue entries not yet in _files -- if processPathTable already ran
                    // (normal disc: path table before root dir), the entry is already there and the
                    // original merge path handles it unchanged.
                    bool queueDirEntry = isDirectoryEntry;
                    FsItemType entryType = FsItemType.File;
                    string entryName = entryDisplayName;
                    if (queueDirEntry)
                    {
                        _ctx.Index(fsEntry.ExtentOffset, out bool alreadyInFiles);
                        if (alreadyInFiles)
                            queueDirEntry = false; // processPathTable already created this; use original merge path
                        else
                        {
                            entryType = FsItemType.DirectoryEntry;
                            entryName = FstContext.DirExtentName(fsEntry.ExtentOffset);
                        }
                    }
                    f = _ctx.AddFile(fld, entryName, fld.FsType, fsEntry.ExtentOffset, fsEntry.DataSize, entryType, queueDirEntry, match.Endian, out index, out existed);

                    if ((fsEntry.Flags & FileFlags.Directory) != 0)
                    {
                        // For directory entries, update size if still unknown, set RockRidge
                        // name, and clear the returned file reference (caller doesn't track directories)
                        if (f.FsSize == -1)
                        {
                            f.FsSize = fsEntry.DataSize;
                            // Rerun gap analysis now that FsSize is known. The path-table pass adds
                            // directory entries with FsSize=-1, so setFileAnalysis skips the
                            // PostGapFsOffset/PostGapSize computation for them. processDirectory may
                            // run from ReadSystemData called by a PARENT directory's resolution,
                            // which is before this entry is resolved by Current() - meaning Current()
                            // later sees FsSize!=-1 and skips the setFileAnalysis call. Without this
                            // refresh, PostGapFsOffset stays 0 for the last directory-area entry,
                            // making the large gap before the first data file invisible to ProcessData.
                            _ctx.RefreshFileAnalysis(f);
                        }
                        if (fsEntry.RockRidge != null)
                            f.RockRidge = fsEntry.RockRidge;
                        f = null;
                    }
                    else
                    {
                        if (f.Links.Any(a => a.FsType == FsType.ElTorito)) //update any eltorito sizes
                            f.FsSize = fsEntry.DataSize;
                        if (isRomeo)
                            f.Romeo = isRomeo;
                        if (fsEntry.RockRidge != null)
                            f.RockRidge = fsEntry.RockRidge; //set as items from the path table created items (they don't contain the rockridge stuff)
                        if (fsEntry.Cdxa)
                            f.Cdxa = fsEntry.Cdxa;
                        f.SplitIndex = (fsEntry.Flags & FileFlags.MultiExtent) != 0 ? -1 : 0;
                    }
                }
            }
            return f;
        }
    }
}