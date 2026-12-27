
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
    private bool _isCueOptionsVisible;
    // Initial list is RVZ encodings; switches to GetChdCodecs() when CHD is selected
    private IReadOnlyList<string> _encodingTypes = ["none", "zstd", "lzma"];
    private string _currentEncodingFormat = "rvz"; // tracks whether rvz or chd options are active

    // CUE sub-option backing fields
    private string _selectedCueType = ConfigSettingsConstants.CueTypeSource;
    private string _selectedCueBinaryExt = _SourceLabel;
    private string _selectedCueAudioExt = _SourceLabel;
    private string _selectedCueSectorSize = _SourceLabel;

    // Sentinel label used in dropdowns to mean "inherit from source" (maps to empty string)
    private const string _SourceLabel = "(source)";

    // Static option lists for CUE sub-options
    public static IReadOnlyList<string> CueTypeOptions { get; } = ConfigSettingsRanges.GetCueTypes().ToList();
    public static IReadOnlyList<string> CueBinaryExtOptions { get; } = new[] { _SourceLabel, ConfigSettingsConstants.BinaryExtensionBin, ConfigSettingsConstants.BinaryExtensionImg, ConfigSettingsConstants.BinaryExtensionIso };
    public static IReadOnlyList<string> CueAudioExtOptions { get; } = new[] { _SourceLabel, ConfigSettingsConstants.AudioExtensionBin, ConfigSettingsConstants.AudioExtensionWav, ConfigSettingsConstants.AudioExtensionFlac, ConfigSettingsConstants.AudioExtensionRaw };
    public static IReadOnlyList<string> CueSectorSizeOptions { get; } = new[] { _SourceLabel, ConfigSettingsConstants.CueSectorSizeRaw, ConfigSettingsConstants.CueSectorSizeCooked };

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
                    IsLevelVisible = IsRvzOptionsVisible && isEncodingWithLevel(encoding);
                }
            });

        // Initialize visibility based on current values
        _hasFormatOptions = isFormatWithOptions(_selectedTargetFormat);
        _isRvzOptionsVisible = string.Equals(_selectedTargetFormat, "rvz", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(_selectedTargetFormat, "chd", StringComparison.OrdinalIgnoreCase);
        _isCueOptionsVisible = isCueFormat(_selectedTargetFormat);
        _currentEncodingFormat = string.Equals(_selectedTargetFormat, "chd", StringComparison.OrdinalIgnoreCase) ? "chd" : "rvz";
        _isLevelVisible = _isRvzOptionsVisible && (_currentEncodingFormat == "chd" || isEncodingWithLevel(_selectedEncoding));
        _isLosslessVisible = string.Equals(_selectedTargetFormat, "ciso", StringComparison.OrdinalIgnoreCase)
                          || string.Equals(_selectedTargetFormat, "wbfs", StringComparison.OrdinalIgnoreCase);

        // The field initialiser hardcodes RVZ encodings. If the initial format is CHD, the
        // format-change subscription (Skip(1)) never fires, so we must patch the codec list
        // and compression defaults here before the UI binds for the first time.
        if (_currentEncodingFormat == "chd")
        {
            _encodingTypes = ConfigSettingsRanges.GetChdCodecs().ToList();
            _compressionLevels = Enumerable.Range(1, 9).ToList();
            _selectedLevel = 9;
            _selectedBlockSize = ConfigSettingsConstants.BlockSize1mb;
        }

        // Wire reactive subscriptions for visibility updates on format change
        this.WhenAnyValue(x => x.SelectedTargetFormat)
            .Skip(1) // Skip initial value (already set above)
            .Subscribe(format =>
            {
                bool isChdFormat = string.Equals(format, "chd", StringComparison.OrdinalIgnoreCase);
                bool isRvzFormat = string.Equals(format, "rvz", StringComparison.OrdinalIgnoreCase);
                bool isCue = isCueFormat(format);

                _currentEncodingFormat = isChdFormat ? "chd" : "rvz";

                HasFormatOptions = isFormatWithOptions(format);
                IsRvzOptionsVisible = isRvzFormat || isChdFormat;
                IsCueOptionsVisible = isCue;
                IsLosslessVisible = string.Equals(format, "ciso", StringComparison.OrdinalIgnoreCase)
                                 || string.Equals(format, "wbfs", StringComparison.OrdinalIgnoreCase);

                if (isChdFormat)
                {
                    // CHD defaults: zstd codec, level 9, 1 MB block  -  use same lists as NKit UI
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
                    IsLevelVisible = isEncodingWithLevel(SelectedEncoding);
                }
                else if (isCue)
                {
                    // CUE defaults: source-faithful
                    SelectedCueType = ConfigSettingsConstants.CueTypeSource;
                    SelectedCueBinaryExt = _SourceLabel;
                    SelectedCueAudioExt = _SourceLabel;
                    SelectedCueSectorSize = _SourceLabel;
                    IsLevelVisible = false;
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

    // === RVZ / CHD Options ===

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

    /// <summary>Available block sizes for RVZ/CHD format.</summary>
    public IReadOnlyList<string> BlockSizes { get; } = ConfigSettingsRanges.GetChdBlockSizes().ToList();

    /// <summary>The currently selected block size. Default: "128kb".</summary>
    public string SelectedBlockSize
    {
        get => _selectedBlockSize;
        set => this.RaiseAndSetIfChanged(ref _selectedBlockSize, value);
    }

    // === CUE Options ===

    /// <summary>Selected CUE type: "source" (match input), "split", or "joined".</summary>
    public string SelectedCueType
    {
        get => _selectedCueType;
        set
        {
            this.RaiseAndSetIfChanged(ref _selectedCueType, value);
            this.RaisePropertyChanged(nameof(IsCueAudioExtVisible));
        }
    }

    /// <summary>Selected binary track extension, or "(source)" to inherit from source.</summary>
    public string SelectedCueBinaryExt
    {
        get => _selectedCueBinaryExt;
        set => this.RaiseAndSetIfChanged(ref _selectedCueBinaryExt, value);
    }

    /// <summary>Selected audio track extension, or "(source)" to inherit from source.</summary>
    public string SelectedCueAudioExt
    {
        get => _selectedCueAudioExt;
        set => this.RaiseAndSetIfChanged(ref _selectedCueAudioExt, value);
    }

    /// <summary>Selected output sector size ("2352"/"2048"), or "(source)" to inherit from source.</summary>
    public string SelectedCueSectorSize
    {
        get => _selectedCueSectorSize;
        set => this.RaiseAndSetIfChanged(ref _selectedCueSectorSize, value);
    }

    // === Visibility Properties ===

    /// <summary>True when the format has configurable options.</summary>
    public bool HasFormatOptions
    {
        get => _hasFormatOptions;
        private set => this.RaiseAndSetIfChanged(ref _hasFormatOptions, value);
    }

    /// <summary>True when format is "rvz" or "chd".</summary>
    public bool IsRvzOptionsVisible
    {
        get => _isRvzOptionsVisible;
        private set => this.RaiseAndSetIfChanged(ref _isRvzOptionsVisible, value);
    }

    /// <summary>True when format is "cue" or "binmerge".</summary>
    public bool IsCueOptionsVisible
    {
        get => _isCueOptionsVisible;
        private set => this.RaiseAndSetIfChanged(ref _isCueOptionsVisible, value);
    }

    /// <summary>
    /// True when the audio extension option is relevant  -  hidden for "joined" since
    /// all tracks share one merged file and there are no separate audio track files.
    /// </summary>
    public bool IsCueAudioExtVisible =>
        IsCueOptionsVisible
        && !string.Equals(_selectedCueType, ConfigSettingsConstants.CueTypeJoined, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when compression level is applicable.</summary>
    public bool IsLevelVisible
    {
        get => _isLevelVisible;
        private set => this.RaiseAndSetIfChanged(ref _isLevelVisible, value);
    }

    /// <summary>True when format is "ciso" or "wbfs".</summary>
    public bool IsLosslessVisible
    {
        get => _isLosslessVisible;
        private set => this.RaiseAndSetIfChanged(ref _isLosslessVisible, value);
    }

    // === Format String Generation ===

    /// <summary>
    /// Generates the full format string for the conversion engine.
    /// </summary>
    public string GetConvertFormatString()
    {
        string? format = SelectedTargetFormat?.ToLowerInvariant();

        return format switch
        {
            "rvz"      => generateRvzString(),
            "chd"      => generateChdString(),
            "cue"      => generateCueString(),
            "binmerge" => generateBinMergeString(),
            "wbfs"     => ConfigSettingsFormatGenerator.GenerateWbfsFormatString(Lossless),
            "ciso"     => ConfigSettingsFormatGenerator.GenerateCisoFormatString(Lossless),
            _          => SelectedTargetFormat ?? string.Empty
        };
    }

    private string generateRvzString()
    {
        RvzEncodingType encoding = SelectedEncoding?.ToLowerInvariant() switch
        {
            "zstd" => RvzEncodingType.ZStd,
            "lzma" => RvzEncodingType.Lzma,
            _      => RvzEncodingType.None
        };

        int? level = encoding == RvzEncodingType.None ? null : SelectedLevel;
        return ConfigSettingsFormatGenerator.GenerateRvzFormatString(encoding, level, SelectedBlockSize, 16);
    }

    private string generateChdString()
    {
        string codec = SelectedEncoding?.ToLowerInvariant() ?? ConfigSettingsConstants.ChdDefaultCodecs;
        return ConfigSettingsFormatGenerator.GenerateChdFormatString(codec, SelectedLevel.ToString(), SelectedBlockSize, null);
    }

    private string generateCueString()
    {
        string? type   = string.Equals(_selectedCueType, ConfigSettingsConstants.CueTypeSource, StringComparison.OrdinalIgnoreCase) ? null : _selectedCueType;
        string? binary = _selectedCueBinaryExt   == _SourceLabel ? null : _selectedCueBinaryExt;
        string? audio  = _selectedCueAudioExt    == _SourceLabel ? null : _selectedCueAudioExt;
        string? sector = _selectedCueSectorSize  == _SourceLabel ? null : _selectedCueSectorSize;
        return ConfigSettingsFormatGenerator.GenerateCueFormatString(type, binary, audio, null, sector);
    }

    private string generateBinMergeString()
    {
        // binmerge only distinguishes split/joined  -  other CUE sub-options do not apply
        return string.Equals(_selectedCueType, ConfigSettingsConstants.CueTypeSplit, StringComparison.OrdinalIgnoreCase)
            ? "binmerge:split"
            : "binmerge";
    }

    // === Options Loading ===

    /// <summary>
    /// Loads persisted format options into this view model, validating each value
    /// and falling back to defaults for any invalid entries.
    /// </summary>
    public void LoadOptions(FormatOptionsEntry? options)
    {
        if (options is null)
            return;

        if (IsRvzOptionsVisible)
        {
            if (options.Encoding is not null && EncodingTypes.Contains(options.Encoding))
                SelectedEncoding = options.Encoding;

            if (options.Level.HasValue && CompressionLevels.Contains(options.Level.Value))
                SelectedLevel = options.Level.Value;

            if (options.BlockSize is not null && BlockSizes.Contains(options.BlockSize))
                SelectedBlockSize = options.BlockSize;
        }
        else if (IsLosslessVisible)
        {
            if (options.Lossless.HasValue)
                Lossless = options.Lossless.Value;
        }
        else if (IsCueOptionsVisible)
        {
            if (options.CueType is not null && CueTypeOptions.Contains(options.CueType))
                SelectedCueType = options.CueType;

            if (options.BinaryExt is not null)
                SelectedCueBinaryExt = string.IsNullOrEmpty(options.BinaryExt) ? _SourceLabel
                    : (CueBinaryExtOptions.Contains(options.BinaryExt) ? options.BinaryExt : _SourceLabel);

            if (options.AudioExt is not null)
                SelectedCueAudioExt = string.IsNullOrEmpty(options.AudioExt) ? _SourceLabel
                    : (CueAudioExtOptions.Contains(options.AudioExt) ? options.AudioExt : _SourceLabel);

            if (options.SectorSize is not null)
                SelectedCueSectorSize = string.IsNullOrEmpty(options.SectorSize) ? _SourceLabel
                    : (CueSectorSizeOptions.Contains(options.SectorSize) ? options.SectorSize : _SourceLabel);
        }
    }

    // === Helper Methods ===

    private static bool isFormatWithOptions(string format) =>
        string.Equals(format, "rvz",      StringComparison.OrdinalIgnoreCase)
        || string.Equals(format, "chd",      StringComparison.OrdinalIgnoreCase)
        || string.Equals(format, "ciso",     StringComparison.OrdinalIgnoreCase)
        || string.Equals(format, "wbfs",     StringComparison.OrdinalIgnoreCase)
        || string.Equals(format, "cue",      StringComparison.OrdinalIgnoreCase)
        || string.Equals(format, "binmerge", StringComparison.OrdinalIgnoreCase);

    private static bool isCueFormat(string format) =>
        string.Equals(format, "cue",      StringComparison.OrdinalIgnoreCase)
        || string.Equals(format, "binmerge", StringComparison.OrdinalIgnoreCase);

    private static bool isEncodingWithLevel(string encoding) =>
        string.Equals(encoding, "zstd", StringComparison.OrdinalIgnoreCase)
        || string.Equals(encoding, "lzma", StringComparison.OrdinalIgnoreCase);
}