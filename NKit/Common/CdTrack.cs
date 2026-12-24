using System.IO;

namespace Nanook.NKit
{
    /// <summary>
    /// Describes one track in a CD image file as parsed by a CcdAsIso, CdiAsIso,
    /// TocAsIso or MdsAsIso container.  Holds everything needed for the two key
    /// operations: (1) mapping a logical disc LBA to a byte offset in the image
    /// file, and (2) extracting the 2048-byte user-data payload from a raw sector.
    /// </summary>
    internal sealed class CdTrack
    {
        internal int    TrackNumber;    // 1-based track number on disc
        internal int    Session;        // 1-based session number
        internal int    DiscLba;        // disc-absolute LBA of track's index-1 start
        internal int    SectorCount;    // number of sectors in this track (index-1 body only)
        internal int    SectorSize;     // raw bytes per sector in the image file (2048/2336/2352)
        internal int    SubchannelSize; // 0 or 96 bytes appended after each raw sector
        internal long   FileOffset;     // byte offset in the image file for the first sector
        internal Stream DataStream;     // image file stream; may differ per track (TOC format)
        internal IndexTrackType TrackType;
    }
}