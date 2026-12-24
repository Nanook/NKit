namespace NkdsUi.Models;

/// <summary>
/// Defines the valid target export formats for each (System, SourceFormat) combination.
/// </summary>
public static class FormatMappings
{
    /// <summary>
    /// Returns the ordered list of valid target formats for the given system and source format.
    /// Returns a single-element list containing the sourceFormat itself if no specific mapping exists.
    /// </summary>
    public static IReadOnlyList<string> GetTargetFormats(string system, string sourceFormat)
    {
        (string, string) key = (system?.ToLowerInvariant() ?? "", sourceFormat?.ToLowerInvariant() ?? "");
        return key switch
        {
            // Existing entries
            ("gamecube", "iso") => ["iso", "rvz", "ciso", "wbfs"],
            ("wii", "iso") => ["iso", "rvz", "ciso", "wbfs"],
            ("wiiu", "iso") => ["iso", "wux", "app"],
            ("wiiu", "app") => ["app"],
            ("wiiu", "cdn") => ["app"],
            ("directories", "folder") => ["dir"],

            // Xbox/Xbox360
            ("xbox", "iso") => ["xiso", "iso"],
            ("xbox360", "iso") => ["xiso", "iso"],

            // ISO9660 systems - ISO source (single image; uses Convert-Image-Chd for CHD output)
            ("ps1", "iso") => ["iso", "cue", "chd"],
            ("ps2", "iso") => ["iso", "cue", "chd"],
            ("ps3", "iso") => ["iso", "deciso", "cue", "chd"],
            ("saturn", "iso") => ["iso", "cue", "chd"],
            ("segacd", "iso") => ["iso", "cue", "chd"],
            ("psp", "iso") => ["iso", "chd"],
            ("cdi", "iso") => ["iso", "cue", "chd"],
            ("pcengine", "iso") => ["iso", "cue", "chd"],
            ("default", "iso") => ["iso", "cue", "chd"],

            // CUE sources — CHD uses Convert-Iso-Chd (CD CHD with multi-track metadata)
            ("default", "cue") => ["cue", "chd"],
            ("dreamcast", "cue") => ["cue", "gdi", "chd"],
            ("ps1", "cue") => ["cue", "chd"],
            ("ps2", "cue") => ["cue", "chd"],
            ("ps3", "cue") => ["cue", "chd"],
            ("saturn", "cue") => ["cue", "chd"],
            ("segacd", "cue") => ["cue", "chd"],
            ("cdi", "cue") => ["cue", "chd"],
            ("pcengine", "cue") => ["cue", "chd"],

            // GDI source (Dreamcast) — CHD uses Convert-Iso-Chd (GD-ROM CHD with track metadata)
            ("dreamcast", "gdi") => ["gdi", "cue", "chd"],

            // CHD source (Dreamcast GD-ROM). A GD-ROM CHD has no inherent cue/gdi form - it is
            // stored verbatim with its CHD metadata - so export can produce either representation
            // on demand via the CHD reader + GdRomWriter. chd first = re-CHD with NKit checksums.
            ("dreamcast", "chd") => ["chd", "cue", "gdi"],

            // CHD source (ISO9660 CD systems).
            // chd first = re-CHD to embed NKit checksums (Convert-Iso-Chd for CD track metadata,
            // Convert-Image-Chd for raw disc).  cue and iso for expansion.
            ("ps1", "chd")      => ["chd", "cue", "iso"],
            ("ps2", "chd")      => ["chd", "cue", "iso"],
            ("saturn", "chd")   => ["chd", "cue", "iso"],
            ("segacd", "chd")   => ["chd", "cue", "iso"],
            ("cdi", "chd")      => ["chd", "cue", "iso"],
            ("pcengine", "chd") => ["chd", "cue", "iso"],
            ("default", "chd")  => ["chd", "cue", "iso"],
            ("ps3", "chd")      => ["chd", "iso"],          // PS3: no CUE track format
            ("psp", "chd")      => ["chd", "iso"],          // PSP: single-image, no CUE

            // Fallback
            _ => [sourceFormat?.ToLowerInvariant() ?? "iso"],
        };
    }
}