
using Nanook.NKit;
using Nanook.NKit.Configuration;
using NkdsUi.Models;
using ReactiveUI;
using ReactiveUI.Primitives;

namespace NkdsUi.ViewModels;
/// <summary>
/// Represents a single row in the export format grid.
/// Each row corresponds to a unique (System, SourceFormat) combination.
/// </summary>
public class FormatRowViewModel : ViewModelBase
{
    private string _selectedTargetFormat;
    private bool _lossless;
    private string _selectedEncoding = "zstd";
    private IReadOnlyList<int> _compressionLevels = Enumerable.Range(1, 22).ToList();
    private int _selectedLevel = 19;
    private string _selectedBlockSize = "128kb";
    private bool _hasFormatOptions;
    private bool _isRvzOptionsVisible;
    private bool _isLevelVisible;
    private bool _isLosslessVisible;
    // Initial list is RVZ encodings; switches to GetChdCodecs() when CHD is selected
    private IReadOnlyList<string> _encodingTypes = ["none", "zstd", "lzma"];
    private string _currentEncodingFormat = "rvz"; // tracks whether rvz or chd options are active

    public FormatRowViewModel(string system, string sourceFormat, IReadOnlyList<string> targetFormats, string? defaultSelection = null)
    {
        System = system;
        SourceFormat = sourceFormat;
        TargetFormats = targetFormats;

        // Use persisted selection if valid, otherwise first item
        _selectedTargetFormat = (defaultSelection != null && targetFormats.Contains(defaultSelection))
            ? defaultSelection
            : targetFormats[0];

        // When SelectedEncoding changes, update CompressionLevels, SelectedLevel, and level visibility.
        // Level ranges differ by format: RVZ zstd uses 1-22; CHD normalises all codecs to 1-9.
        // All CHD codecs (zstd/zlib/lzma) support levels; RVZ "none" does not.
        this.WhenAnyValue(x => x.SelectedEncoding)
            .Subscribe(encoding =>
            {
                if (_currentEncodingFormat == "chd")
                {
                    // CHD: all codecs normalised to 1-9
                    CompressionLevels = Enumerable.Range(1, 9).ToList();
                    SelectedLevel = string.Equals(encoding, "lzma", StringComparison.OrdinalIgnoreCase) ? 5 : 9;
                    IsLevelVisible = IsRvzOptionsVisible; // all CHD codecs have a level
                }
                else
                {
                    switch (encoding)
                    {
                        case "zstd":
                            CompressionLevels = Enumerable.Range(1, 22).ToList();
                            SelectedLevel = 19;
                            break;
                        case "lzma":
                            CompressionLevels = Enumerable.Range(1, 9).ToList();
                            SelectedLevel = 5;
                            break;
                        case "none":
                            CompressionLevels = Array.Empty<int>();
                            break;
                    }
                    IsLevelVisible = IsRvzOptionsVisible && IsEncodingWithLevel(encoding);
                }
            });

        // Initialize visibility based on current values
        _hasFormatOptions = IsFormatWithOptions(_selectedTargetFormat);
        _isRvzOptionsVisible = string.Equals(_selectedTargetFormat, "rvz", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(_selectedTargetFormat, "chd", StringComparison.OrdinalIgnoreCase);
        _currentEncodingFormat = string.Equals(_selectedTargetFormat, "chd", StringComparison.OrdinalIgnoreCase) ? "chd" : "rvz";
        _isLevelVisible = _isRvzOptionsVisible && (_currentEncodingFormat == "chd" || IsEncodingWithLevel(_selectedEncoding));
        _isLosslessVisible = string.Equals(_selectedTargetFormat, "ciso", StringComparison.OrdinalIgnoreCase)
                          || string.Equals(_selectedTargetFormat, "wbfs", StringComparison.OrdinalIgnoreCase);

        // Wire reactive subscriptions for visibility updates on format change
        this.WhenAnyValue(x => x.SelectedTargetFormat)
            .Skip(1) // Skip initial value (already set above)
            .Subscribe(format =>
            {
                bool isChdFormat = string.Equals(format, "chd", StringComparison.OrdinalIgnoreCase);
                bool isRvzFormat = string.Equals(format, "rvz", StringComparison.OrdinalIgnoreCase);

                _currentEncodingFormat = isChdFormat ? "chd" : "rvz";

                HasFormatOptions = IsFormatWithOptions(format);
                IsRvzOptionsVisible = isRvzFormat || isChdFormat;
                IsLosslessVisible = string.Equals(format, "ciso", StringComparison.OrdinalIgnoreCase)
                                 || string.Equals(format, "wbfs", StringComparison.OrdinalIgnoreCase);

                if (isChdFormat)
                {
                    // CHD defaults: zstd codec, level 9, 1 MB block — use same lists as NKit UI
                    EncodingTypes = ConfigSettingsRanges.GetChdCodecs().ToList();
                    SelectedEncoding = ConfigSettingsConstants.ChdCodecZstd;
                    CompressionLevels = Enumerable.Range(1, 9).ToList();
                    SelectedLevel = 9;
                    SelectedBlockSize = ConfigSettingsConstants.BlockSize1mb;
                    IsLevelVisible = true;
                }
                else if (isRvzFormat)
                {
                    // RVZ defaults
                    EncodingTypes = ["none", "zstd", "lzma"];
                    SelectedEncoding = "zstd";
                    CompressionLevels = Enumerable.Range(1, 22).ToList();
                    SelectedLevel = 19;
                    SelectedBlockSize = "128kb";
                    IsLevelVisible = IsEncodingWithLevel(SelectedEncoding);
                }
                else
                {
                    IsLevelVisible = false;
                }
            });
    }

    /// <summary>The system name (e.g., "GameCube", "Wii", "WiiU").</summary>
    public string System { get; }

    /// <summary>The source format (e.g., "iso", "app").</summary>
    public string SourceFormat { get; }

    /// <summary>Display label combining system and source format.</summary>
    public string Label => $"{System} ({SourceFormat})";

    /// <summary>Available target format options for this row.</summary>
    public IReadOnlyList<string> TargetFormats { get; }

    /// <summary>The currently selected target format.</summary>
    public string SelectedTargetFormat
    {
        get => _selectedTargetFormat;
        set => this.RaiseAndSetIfChanged(ref _selectedTargetFormat, value);
    }

    /// <summary>Lossless mode option for CISO/WBFS formats. Default: false.</summary>
    public bool Lossless
    {
        get => _lossless;
        set => this.RaiseAndSetIfChanged(ref _lossless, value);
    }

    // === RVZ / CHD Options (shared encoding/level/block section) ===

    /// <summary>
    /// Available encoding types for the current format.
    /// RVZ: none / zstd / lzma.  CHD: zstd / zlib / lzma.
    /// </summary>
    public IReadOnlyList<string> EncodingTypes
    {
        get => _encodingTypes;
        private set => this.RaiseAndSetIfChanged(ref _encodingTypes, value);
    }

    /// <summary>The currently selected encoding type. Default: "zstd".</summary>
    public string SelectedEncoding
    {
        get => _selectedEncoding;
        set => this.RaiseAndSetIfChanged(ref _selectedEncoding, value);
    }

    /// <summary>Available compression levels based on the current encoding selection.</summary>
    public IReadOnlyList<int> CompressionLevels
    {
        get => _compressionLevels;
        set => this.RaiseAndSetIfChanged(ref _compressionLevels, value);
    }

    /// <summary>The currently selected compression level. Default: 19 for ZStd, 5 for LZMA.</summary>
    public int SelectedLevel
    {
        get => _selectedLevel;
        set => this.RaiseAndSetIfChanged(ref _selectedLevel, value);
    }

    /// <summary>Available block sizes for RVZ/CHD format. Loaded from ConfigSettingsRanges to match NKit UI.
    /// CHD uses GetChdBlockSizes() (4kb–1mb); for other formats this provides RVZ-compatible sizes as default.</summary>
    public IReadOnlyList<string> BlockSizes { get; } = ConfigSettingsRanges.GetChdBlockSizes().ToList();

    /// <summary>The currently selected block size. Default: "128kb".</summary>
    public string SelectedBlockSize
    {
        get => _selectedBlockSize;
        set => this.RaiseAndSetIfChanged(ref _selectedBlockSize, value);
    }

    // === Visibility Computed Properties ===

    /// <summary>True when the selected target format supports format-specific options (rvz, ciso, or wbfs).</summary>
    public bool HasFormatOptions
    {
        get => _hasFormatOptions;
        private set => this.RaiseAndSetIfChanged(ref _hasFormatOptions, value);
    }

    /// <summary>True when the selected target format is "rvz" or "chd" (both use the encoding/level/block options section).</summary>
    public bool IsRvzOptionsVisible
    {
        get => _isRvzOptionsVisible;
        private set => this.RaiseAndSetIfChanged(ref _isRvzOptionsVisible, value);
    }

    /// <summary>True when the encoding is "zstd" or "lzma" (compression level is applicable).</summary>
    public bool IsLevelVisible
    {
        get => _isLevelVisible;
        private set => this.RaiseAndSetIfChanged(ref _isLevelVisible, value);
    }

    /// <summary>True when the selected target format is "ciso" or "wbfs".</summary>
    public bool IsLosslessVisible
    {
        get => _isLosslessVisible;
        private set => this.RaiseAndSetIfChanged(ref _isLosslessVisible, value);
    }

    // === Format String Generation ===

    /// <summary>
    /// Generates the full format string for the conversion engine.
    /// Uses ConfigSettingsFormatGenerator for RVZ, CHD, WBFS, and CISO formats.
    /// Returns the bare format name for formats without options (e.g., iso, wux).
    /// </summary>
    public string GetConvertFormatString()
    {
        string? format = SelectedTargetFormat?.ToLowerInvariant();

        return format switch
        {
            "rvz" => GenerateRvzString(),
            "chd" => GenerateChdString(),
            "wbfs" => ConfigSettingsFormatGenerator.GenerateWbfsFormatString(Lossless),
            "ciso" => ConfigSettingsFormatGenerator.GenerateCisoFormatString(Lossless),
            _ => SelectedTargetFormat ?? string.Empty
        };
    }

    private string GenerateRvzString()
    {
        RvzEncodingType encoding = SelectedEncoding?.ToLowerInvariant() switch
        {
            "zstd" => RvzEncodingType.ZStd,
            "lzma" => RvzEncodingType.Lzma,
            _ => RvzEncodingType.None
        };

        // For None encoding, level is not applicable (GenerateRvzFormatString handles this)
        int? level = encoding == RvzEncodingType.None ? null : SelectedLevel;

        return ConfigSettingsFormatGenerator.GenerateRvzFormatString(encoding, level, SelectedBlockSize, 16);
    }

    private string GenerateChdString()
    {
        string codec = SelectedEncoding?.ToLowerInvariant() ?? ConfigSettingsConstants.ChdDefaultCodecs;
        return ConfigSettingsFormatGenerator.GenerateChdFormatString(codec, SelectedLevel.ToString(), SelectedBlockSize, null);
    }

    // === Options Loading ===

    /// <summary>
    /// Loads persisted format options into this view model, validating each value
    /// and falling back to defaults for any invalid entries.
    /// Must be called after construction when persisted options are available.
    /// </summary>
    /// <param name="options">The persisted options entry, or null if no persisted options exist.</param>
    public void LoadOptions(FormatOptionsEntry? options)
    {
        if (options is null)
            return;

        if (IsRvzOptionsVisible) // covers both rvz and chd
        {
            // Set encoding FIRST - this triggers the subscription that updates
            // CompressionLevels and resets SelectedLevel to the default for that encoding.
            if (options.Encoding is not null && EncodingTypes.Contains(options.Encoding))
            {
                SelectedEncoding = options.Encoding;
            }

            // After encoding is set (and CompressionLevels updated), validate and apply level.
            if (options.Level.HasValue && CompressionLevels.Contains(options.Level.Value))
            {
                SelectedLevel = options.Level.Value;
            }

            // Validate and apply block size.
            if (options.BlockSize is not null && BlockSizes.Contains(options.BlockSize))
            {
                SelectedBlockSize = options.BlockSize;
            }
        }
        else if (IsLosslessVisible)
        {
            // CISO/WBFS: apply lossless value if present; fall back to false (the default).
            if (options.Lossless.HasValue)
            {
                Lossless = options.Lossless.Value;
            }
        }
    }

    // === Helper Methods ===

    private static bool IsFormatWithOptions(string format) =>
        string.Equals(format, "rvz",  StringComparison.OrdinalIgnoreCase)
        || string.Equals(format, "chd",  StringComparison.OrdinalIgnoreCase)
        || string.Equals(format, "ciso", StringComparison.OrdinalIgnoreCase)
        || string.Equals(format, "wbfs", StringComparison.OrdinalIgnoreCase);

    private static bool IsEncodingWithLevel(string encoding) =>
        string.Equals(encoding, "zstd", StringComparison.OrdinalIgnoreCase)
        || string.Equals(encoding, "lzma", StringComparison.OrdinalIgnoreCase);
}