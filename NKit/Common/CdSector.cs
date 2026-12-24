namespace Nanook.NKit
{
    /// <summary>
    /// Static helpers for extracting user-data payloads from raw CD-ROM sectors.
    /// Used by CcdAsIso, CdiAsIso, and future CD image containers.
    /// All five CD image formats (CCD, CDI, TOC, MDS, CUE) share the same raw-sector
    /// encoding — only the offset within the 2352-byte raw sector differs by mode.
    /// </summary>
    internal static class CdSector
    {
        // Returns the byte offset within a raw sector where the user-data payload starts.
        // Audio sectors present the first 2048 bytes of their 2352-byte PCM block so the
        // logical stream is uniform (2048 bytes/sector for all track types).
        internal static int PayloadOffset(IndexTrackType mode)
        {
            switch (mode)
            {
                case IndexTrackType.Mode1:
                case IndexTrackType.Mode2Form1:
                    return 0;    // cooked 2048: entire sector is payload
                case IndexTrackType.Mode1Raw:
                    return 16;   // raw 2352: 12 sync + 3 addr + 1 mode byte
                case IndexTrackType.Mode2:
                case IndexTrackType.Mode2FormMix:
                    return 8;    // cooked 2336: 8-byte XA sub-header prefix
                case IndexTrackType.Mode2Form2:
                case IndexTrackType.Mode2Raw:
                    return 24;   // raw 2352 XA: 16-byte raw hdr + 8-byte sub-hdr
                case IndexTrackType.Audio:
                    return 0;    // raw PCM: NKit presents first 2048 bytes
                default:
                    return 0;
            }
        }

        // Returns the logical user-data size (bytes) for one sector.
        // For NKit's IAsIso stream all sectors present 2048 bytes except Mode2XA Form2 (2324).
        // rawSector may be null; when non-null it is used to detect the XA form for Mode2Raw.
        internal static int PayloadSize(IndexTrackType mode, byte[] rawSector)
        {
            if (mode == IndexTrackType.Mode2Raw && rawSector != null && rawSector.Length >= 24)
                return (rawSector[22] >> 5 & 1) == 0 ? 2048 : 2324;
            if (mode == IndexTrackType.Mode2Form2)
                return 2324;
            if (mode == IndexTrackType.Audio)
                return 2352;  // full raw PCM sector — matches CUE/CHD presentation of audio
            return 2048;
        }

        // For raw 2352-byte Mode2 XA sectors: return 0 for Form1 (2048 user bytes)
        // or 1 for Form2 (2324 user bytes).  Uses the duplicate subheader at bytes 20-23.
        internal static int DetectXaForm(byte[] rawSector)
        {
            if (rawSector == null || rawSector.Length < 24)
                return 0;
            return rawSector[22] >> 5 & 1;
        }

        // Maps (sectorSize, rawTrackMode) from a format descriptor to the canonical
        // NKit IndexTrackType.  rawTrackMode: 0=Audio, 1=Mode1, 2=Mode2.
        internal static IndexTrackType MapToTrackType(int sectorSize, int rawTrackMode)
        {
            switch (sectorSize)
            {
                case 2048:
                    return rawTrackMode == 2 ? IndexTrackType.Mode2Form1 : IndexTrackType.Mode1;
                case 2336:
                    return IndexTrackType.Mode2;        // cooked Mode2, 8-byte XA sub-header
                case 2352:
                    switch (rawTrackMode)
                    {
                        case 0:  return IndexTrackType.Audio;
                        case 1:  return IndexTrackType.Mode1Raw;
                        default: return IndexTrackType.Mode2Raw;
                    }
                default:
                    return IndexTrackType.Unknown;
            }
        }
    }
}