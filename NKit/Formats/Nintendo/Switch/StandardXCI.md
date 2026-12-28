# Standard XCI v1

NKit uses the **FullXCI** representation for gamecard checksums, conversion, NKDS storage and export. A split dump of the same card produces the same bytes. This is NKit's strict archival profile for retail Switch T1 gamecards. The underlying fields follow the [Switchbrew XCI layout](https://switchbrew.org/wiki/XCI).

## Input and output

- A full dump is a single `Example.xci` with the initial area inside the image.
- A split dump consists of `Example.xci` and exactly one `Example (Initial Area).bin` in the same directory. Select the XCI. The companion must be exactly 512 bytes and have the same base name.
- Use `convert` to produce a single FullXCI and `extract` to recover both split files. Use separate input and output directories. A full image with a matching sidecar is ambiguous and rejected.
- Gamecards cannot be converted to or from NSP, NSZ or CDN. Use .NET 8 or later. No user keys or external conversion tools are required for these checks.

```sh
nkit verify "./cards/Example.xci"
nkit convert --format xci --output ./full "./cards/Example.xci"
nkit extract --output ./split "./full/Example.xci"
nkds add --datastore ./switch.nkds "./cards/Example.xci"
nkds export --datastore ./switch.nkds --mask '*.xci' --output ./restored
```

## Byte layout

| FullXCI offset | Length | Contents |
| --- | ---: | --- |
| `0x0000` | `0x200` | Original initial area, identical to the companion file |
| `0x0200` | `0xe00` | Zero bytes |
| `0x1000` | Physical card capacity | Entire original XCI, including all unused space |

The signed card header starts at `0x1000`, its `HEAD` marker at `0x1100` and root HFS0 at `0x10000`. To compare with a split catalog, hash the initial area and body separately. For a FullXCI catalog, hash the entire image. Only the 3,584 zero bytes between the initial area and body may be generated. NKit never invents missing initial data, removes a certificate, repairs padding or extends a trimmed dump.

## Required checks

NKit applies these checks while reading, even with `--verify n`.

1. Require a supported capacity and exact physical length. Check the initial area's package ID and SHA-256 against the signed card header. Validate the signature and the root HFS0 header hash using LibHac.
2. Require the supported T1 layout (header version 0 or 3), canonical reserved bytes and a certificate area filled with `ff`. Reject personalized dumps, secondary headers, T2 and unknown layouts.
3. Require the partitions in order `update`, optional `logo`, `normal`, `secure`. Check authenticated HFS0 headers, extent bounds, names, hashes, sector alignment, signed secure offset and valid-data end. Verify the entire logo partition when present.
4. Check every NCA's full SHA-256 against its 128-bit content ID, including update content. Require secure metadata and validate ticket and certificate pairs where present.
5. Check zero padding between data regions and `ff` from the end of valid data through the last physical byte.

These checks verify the card structure and content identities. They do not decrypt the title or verify a decrypted CNMT. A trusted FullXCI DAT provides an independent whole-image check.

## Standard XCZ v1

NKit's archival profile follows the [XCZ container convention](https://github.com/nicoboss/nsz/blob/master/docs/formats.md#xcz) of storing NCZ members inside an XCI. It adds recovery data for exact FullXCI restoration. Only a verified Standard XCI, including a complete split pair or an XCI stored in NKDS, can enter the encoder. Imported XCZ files must match the v1 profile. Generic XCZ readers may ignore the recovery data or discard entire partitions. Use NKit or NKDS to restore the complete card.

Place your own `prod.keys` in `keys/switch/` under the NKit configuration directory. Both reading and writing XCZ need it. NKit and NKDS use the card's tickets where required. No external compressor or separate initial area file is needed to read the archive. As with NSZ, NCZ section records can contain key material. Treat the archive as private.

```sh
nkit convert --format xcz --output ./compressed "./cards/Example.xci"
nkit verify "./compressed/Example.xcz"
nkit expand --output ./full "./compressed/Example.xcz"
nkit extract --output ./split "./compressed/Example.xcz"
nkds add --datastore ./switch.nkds "./compressed/Example.xcz"
nkds export --datastore ./switch.nkds --mask '*.xci' --format xcz --output ./export
```

NKDS stores the verified FullXCI. Export defaults to `xci`. Selecting `xcz` regenerates the same archive. Conversions leave the source in place.

### Archive layout

1. Start at offset zero with the original XCI body, with `HEAD` at `0x100` and the root HFS0 at `0xf000`. Keep the original card signature, all bytes before the root, and all bytes between the root header and the secure partition. This preserves update, logo, normal and their padding.
2. Within secure, preserve order. Check signed NCA headers and section hashes with the same checks as Standard NSZ. Encode every eligible Program, Data and PublicData NCA larger than `0x4000` using [Standard NSZ v1 solid NCZ frames](README.md#reproducible-encoding). Require at least one NCZ. Keep every other file verbatim. Each member starts on a 512-byte boundary. Pad each to that boundary with zeros, excluding padding from its size.
3. In the secure HFS0 table change only member offsets, sizes and compressed name suffixes (`.nca` to `.ncz`). Preserve the first-sector hashes. In the root change only the secure size and its header hash. The compressed indexes support lookup. The signed card header authenticates the **original** root recovered below.
4. Immediately after the aligned secure partition, append the original secure HFS0 header, the original 512-byte initial area, the original 512-byte root table, then a 512-byte footer. The last three pages are at fixed offsets from EOF. The authenticated root gives the length of the saved secure header.
5. The footer holds eight ASCII bytes `NKITXCZ1`, the 32-byte SHA-256 of the entire FullXCI and 472 zero bytes. There are no trailing bytes. Only verified padding may be regenerated, including the `ff` tail up to physical capacity.

### Verification and temporary space

NKit stages the source privately, checks its length and SHA-256, then encodes it. Before publishing, it expands the archive, verifies the entire FullXCI against the original digest and length, re-encodes it and compares every archive byte. It also checks the closed output on disk. A DAT match and `--verify n` cannot bypass these checks.

On input NKit authenticates the saved tables, restores the FullXCI, verifies the footer digest and all Standard XCI checks, then repeats the encoding comparison. Allow temporary space for the FullXCI and compressed archive in addition to the requested output. The comparison costs an additional compression pass.

## Testing

The regular `StandardXciTests` use synthetic data. To exercise a real card, set `NKIT_TEST_SPLIT_XCI` to the body of a split pair and run `RealSplitRoundTripAndMandatoryVerification`. It compares the recovered files with the originals, checks incompatible output formats and tests a changed final byte on a temporary copy. Allow temporary space for approximately two full images.

Set both `NKIT_TEST_SPLIT_XCI` and `NKIT_TEST_SWITCH_KEYS` to run `FullAndSplitProduceIdenticalArchivesAndRejectTampering`. This checks XCZ reproducibility across source forms, exact recovery and rejection of altered headers, tables and digest.
