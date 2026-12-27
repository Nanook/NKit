# Nintendo Switch packages

NKit uses the bytes of a **Standard NSP** as the image for scanning, verification and storage. One image represents one title and version. The default output is `nsp`. The other choices are `cdn` and `nsz`. These formats take no parameters.

| Operation | Requirements | What survives a round trip |
| --- | --- | --- |
| Standard NSP v0.3 | Built in. Supply keys for signed verification. | The entire NSP including PFS0 padding and every member |
| CDN folder to NSP or NKDS | .NET 8 or later and `prod.keys` | Selected members in manifest order, with a generated PFS0 header |
| Standard NSZ v1 | .NET 8 or later, `prod.keys` and a compatible external NSFW helper | The exact Standard NSP, or the equivalent NSP containing every file of an eligible CDN set |

## Standard NSP v0.3

An NSP is a PFS0 container. The NSFW profile fixes the layout so two tools can reconstruct the same bytes from the same members.

1. The 16-byte header contains `PFS0`, a 32-bit file count, a 32-bit string table size and four zero bytes. Integers are little-endian.
2. Each 24-byte record contains the 64-bit offset relative to the data area, 64-bit length, 32-bit name offset and four zero bytes. Data starts at relative offset zero and is contiguous, with no trailing bytes.
3. Names are NUL-terminated ASCII strings in record order. Append 1 to 32 zero bytes to reach the **next** 32-byte boundary for the whole header. Include this padding in the string table size. An already aligned table gets 32 more bytes.
4. Store the content NCAs in content metadata table (CNMT) order, excluding delta fragments, then exactly one metadata NCA. Names are `<id>.nca` and `<id>.cnmt.nca`. Each ID is the first 16 bytes of the file's SHA-256 in lowercase hexadecimal.
5. For rights-managed content, append a normalized `<rights-id>.tik` (0x2c0 bytes) and the matching common `<rights-id>.cert` (0x700 bytes). Other packages omit both.

Without keys, NKit checks the layout, content IDs, ticket structure and common certificate. **These checks cannot establish authenticity or manifest order.** On .NET 8 or later, supply your own `prod.keys` file or directory using `--switch:keys`, `sys.switch.keys` in YAML or the Switch keys setting in NKDS. Configured keys must work. NKit verifies NCA header signatures and checks the full content hashes, sizes, types, order and rights information against the signed metadata. It does not repair nonstandard packages.

```sh
nkit verify --switch:keys "$HOME/.switch" Example.nsp
nkds add --datastore ./switch.nkds Example.nsp -switch:keys "$HOME/.switch/prod.keys"
nkds verify --datastore ./switch.nkds --mask '*.nsp' -switch:keys "$HOME/.switch/prod.keys"
nkds export --datastore ./switch.nkds --mask '*.nsp' --output ./restored
```

NKDS preserves the header as a hidden system stream and starts a stream for each member. Identical NCAs can share blocks even at different package offsets. The mounted image is an NSP. Its filesystem view exposes only the members. Extraction leaves each NCA intact.

## CDN folders

Select a title folder, its single `*.cnmt.nca` file, or a parent folder with `--recursive`. NKit uses the signed CNMT to select and order the files. It checks each required member and streams the package without writing an intermediate NSP. The folder name becomes the package name.

```sh
nkit verify --switch:keys "$HOME/.switch" ./cdn/Example
nkit convert --switch:keys "$HOME/.switch" --format nsp --output ./packages ./cdn/Example
nkit convert --format cdn --output ./members ./packages/Example.nsp
nkds export --datastore ./switch.nkds --mask '*.nsp' --format cdn --output ./members-from-store
```

For ordinary import, the matching normalized ticket is required when the content has rights. NKit looks for the rights-ID certificate, then `common.cert` in the folder or beside `prod.keys`. Unrelated files and delta fragments are excluded and cannot be recovered from the package. NKit leaves CDN source files in place. Filesystem timestamps, permissions and directory metadata are outside the format.

## Lossless Standard NSZ v1

This profile uses solid NCZ streams readable by [nicoboss NSZ 5.0.0](https://github.com/nicoboss/nsz/releases/tag/5.0.0). The additional encoding and validation rules define the v1 profile. A generic NSZ file does not automatically qualify.

### Requirements

Install a trusted NSFW build with Standard NSZ v1 support separately. NKit does not bundle it. Put the executable and its dependencies in `nsfw/` beside the application, or set `NKIT_NSFW_PATH` to the absolute executable path. The helper must support `validate --strict --json`, `validate --require-standard-nsz`, `compress --level 19 --threads 0` and `convert --force-convert`. For ticketless packages, supply a valid `common.cert` beside `prod.keys`. Allow temporary space for an expanded NSP and the compressed archive. Frame verification costs a second compression pass.

```sh
nkit convert --switch:keys "$HOME/.switch" --format nsz --output ./compressed Example.nsp
nkit convert --switch:keys "$HOME/.switch" --format nsz --output ./from-cdn ./cdn/Example
nkit verify --switch:keys "$HOME/.switch" ./compressed/Example.nsz
nkit expand --switch:keys "$HOME/.switch" --output ./restored ./compressed/Example.nsz
cmp Example.nsp ./restored/Example.nsp
nkds add --datastore ./compressed.nkds ./compressed/Example.nsz -switch:keys "$HOME/.switch/prod.keys"
nkds export --datastore ./compressed.nkds --mask '*.nsp' --format nsz --output ./export -switch:keys "$HOME/.switch/prod.keys"
```

### Eligibility and recovery

- Only a fully verified Standard NSP or an exact CDN set can enter the encoder. CDN names and contents must match the Standard NSP members exactly, including lowercase IDs and the rights-ID certificate where required. Extra files, deltas, fallback certificates, missing or renamed members and tolerated packages are rejected. The checks apply to archive members and NKDS exports too. A DAT match, a prior scan and `--verify n` cannot bypass them.
- NKit hashes the incoming package, checks the staged copy and requires a clean helper report before compression. The report must confirm the format, size, signed headers, content and any required ticket without errors or warnings.
- The helper checks the compressed profile and recompresses each frame. NKit then requires the reconstructed NSP to match the original length and SHA-256, including the header, ticket and certificate. It closes and rereads the output, comparing its length and SHA-256 with the validated archive before publication. NSZ creation keeps the source.
- Reading an NSZ also requires strict v1 validation. Older files with the same marker can fail the frame check. NKDS stores the restored NSP and regenerates an NSZ on request. For long-term storage, keep an independent copy and a trusted SHA-256 record for later comparison.

### Reproducible encoding

Keep the PFS0 layout rules and member order above. Encode eligible Program and Data NCAs larger than `0x4000` as `<id>.ncz`. Copy the other members verbatim. At least one NCZ is required. Sparse or unsupported layouts are rejected.

Each NCZ starts with the original `0x4000` bytes, then `NCZSECTN`, a little-endian 64-bit section count and 64-byte section records covering the remainder in order. The reserved eight bytes at offset `0x18` of each record contain `4E 53 46 57 01 05 07 13`. The marker identifies the requested profile. Verification also compares the actual compressed frames.

Use one solid Zstandard 1.5.7 frame per NCZ, level 19, zero background workers, no dictionary and the streaming defaults of ZstdSharp 0.8.5. Feed 32 KiB chunks with a final short chunk as needed. Finish once at the end of the NCZ without flushing at section boundaries.

### Testing

The regular `StandardNspTests` use synthetic packages and require no private files. To run the optional full round trip, set `NKIT_TEST_STANDARD_NSP` to a clean compressible NSP and `NKIT_TEST_SWITCH_KEYS` to your keys file or directory. Configure the helper as above and run `StandardNszRoundTripsFromNspAndCdnWithIdenticalArchives`. It checks exact NSP recovery, reproducible NSZ output across both source types and rejection of an extra CDN member.
