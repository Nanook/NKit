<p align="center">
  <img src="NKit-Banner.jpg" alt="NKit" />
</p>

<h1 align="center">NKit & NKDS</h1>

<p align="center">
  <strong>Multiplatform disc image processor & deduplicated game storage</strong><br/>
  Convert, extract, scan, verify, fix, and deduplicate images across 15 gaming systems.<br/>
  Then store your entire collection at ~80% space savings with instant virtual-drive mounting.
</p>

<p align="center">
  <a href="https://discord.gg/YT792u5yWJ"><img src="https://img.shields.io/badge/Discord-Join%20Us-5865F2?logo=discord&logoColor=white" alt="Discord" /></a>
  <a href="https://ko-fi.com/nanook_"><img src="https://img.shields.io/badge/Ko--fi-Buy%20Me%20a%20Beer-FF5E5B?logo=kofi&logoColor=white" alt="Ko-fi" /></a>
  <a href="https://ko-fi.com/nanook_/tiers"><img src="https://img.shields.io/badge/Ko--fi-Sponsor%20Me-FF5E5B?logo=kofi&logoColor=white" alt="Sponsor" /></a>
  <a href="https://www.youtube.com/@nanook_nkit"><img src="https://img.shields.io/badge/YouTube-Channel-red?logo=youtube&logoColor=white" alt="YouTube" /></a>
</p>

---

## What is NKit?

NKit is a free, multiplatform disc image processor written in C#/.NET (native AOT compiled). It reads and writes 15+ disc image formats, processes images directly from archives without extraction, and provides scanning, verification, conversion, extraction, fixing, and deduplication - all in one tool.

NKit started nearly 10 years ago as a GameCube/Wii recovery tool. NKit 2 is a full rewrite encompassing all the functionality of dozens of scattered community tools into one unified, cross-platform toolkit.

**Four applications ship together:**

| App | Type | Description |
|-----|------|-------------|
| `nkit` | CLI | Disc image processing (convert, extract, scan, verify, fix, dedupe) |
| `nkit-ui` | GUI | Same features with drag-and-drop, progress bars, visual config |
| `nkds` | CLI | DataStore management (add, mount, export, compact, verify) |
| `nkds-ui` | GUI | Full DataStore UI with storage analysis, per-image stats, mounting |

All binaries are native AOT executables - **no .NET runtime required**. Download, run, done.

---

## NKDS - The NKit DataStore

NKDS is a deduplicated game-storage and archiving format. It understands what's inside disc images - not just raw bytes - and uses that knowledge for massive space savings.

<p align="center">
  <a href="https://youtu.be/s1tzQhFwMS4">
    <img src="https://img.youtube.com/vi/s1tzQhFwMS4/maxresdefault.jpg" alt="NKDS Launch Video" width="600" />
  </a>
  <br/>
  <em>Watch the NKDS introduction video</em>
</p>

### Why NKDS?

Storage costs money. A full Wii set is 16 TB. Compressed to RVZ that's still ~6 TB. **NKDS stores it in under 3 TB** - an 83% reduction.

This isn't better compression. It's **filesystem-level deduplication** - shared system updates, engine libraries, and textures stored once instead of thousands of times, across your entire collection.

### Key Features

- **~80% space savings** - Deduplication + Zstandard compression
- **Mountable virtual drive** - Emulators see regular ISOs, no extraction needed (Dokan/FUSE)
- **Byte-perfect reconstruction** - Every image verifiable, no data loss
- **Crash-safe** - Dual-header atomic commits, automatic recovery from power loss
- **Flexible storage** - Single-file (portable per-game) or multi-file (scalable to hundreds of TB)
- **Any source format** - ISO, RVZ, WBFS, WUX, CHD, archives - NKDS reads them all
- **Multiple workflows** - Use `nkds` / `nkds-ui` directly, or use NKit's dedupe task (`nkit -task dedupe`) to create and populate NKDS sets
- **Folder storage** - Store non-disc content too (MAME sets, versioned ROM collections)
- **Export on demand** - Reconstruct to any format (ISO, RVZ, WUX, CSO...) directly from the store

---

## NKit - Features at a Glance

### Supported Systems

| System | Convert | Extract | Fix | Scan | Verify | Dedupe (NKDS) |
|--------|:-------:|:-------:|:---:|:----:|:------:|:-------------:|
| GameCube | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| Wii | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| Wii U | ✅ | ✅ | - | ✅ | ✅ | ✅ |
| Switch (Standard NSP, Standard NSZ and CDN) | ✅ | ✅ | - | ✅ | ✅ | ✅ |
| PS3 | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| PS1 / PS2 / PSP | ✅ | ✅ | - | ✅ | ✅ | ✅ |
| Dreamcast | ✅ | ✅ | - | ✅ | ✅ | ✅ |
| Saturn / Sega CD / CD-i / PC Engine | ✅ | ✅ | - | ✅ | ✅ | ✅ |
| Xbox / Xbox 360 | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| Default / ISO9660 | ✅ | ✅ | - | ✅ | ✅ | ✅ |

### Supported Formats

**Reads:** ISO, RVZ, WIA, WBFS, CISO, WUD, WUX, GCZ, CHD, CSO, ZSO, DAX, JSO, CUE+BIN, GDI, NKit (legacy), Wii U CDN/APP, XISO, Standard NSP, Standard NSZ, Switch CDN

**Writes:** ISO, RVZ (Zstandard/LZMA), WBFS, CISO, WUX, CSO, ZSO, APP, CUE, GDI, Standard NSP, Standard NSZ, Switch CDN

### Nintendo Switch packages

NKit reads NSFW Standard NSP v0.3 files and Switch CDN folders. NKDS stores the original PFS0 header and each package member separately. Export defaults to an exact NSP and can also write a CDN folder.

```sh
nkit verify --switch:keys "$HOME/.switch" Example.nsp
nkit convert --switch:keys "$HOME/.switch" --format nsp --output ./packages ./cdn/Example
nkds add --datastore ./switch.nkds Example.nsp -switch:keys "$HOME/.switch/prod.keys"
```

**Standard NSZ v1 is optional.** It requires a separate compatible NSFW helper and a verified Standard NSP or exact CDN set. NKit checks that the archive restores the complete original package before publishing it, even with `--verify n`.

See the [Switch format and verification guide](NKit/Formats/Nintendo/Switch/README.md) for requirements, examples, the byte layout and the limits of keyless checks.

### Archive Support (Forward-Reading)

NKit reads images directly from archives. Standard NSZ operations also use temporary storage for verification.

- **RAR** (1–5) - split, multi-volume, solid
- **ZIP / ZipX** - split, multi-volume, Zstandard/XZ compression
- **7-Zip** - split, solid, Zstandard
- **GZip** - split

### Processing Tasks

- **Convert** - Between any readable/writable format pair, lossless or lossy
- **Extract** - Pull files from disc images with wildcard/regex masks
- **Scan** - Generate container-independent XML fingerprints
- **Verify** - Multiple fallback methods (checksums, dat matching, scan comparison)
- **Fix** - Repair modified images (unscrub, restore partitions, rebuild from IRD)
- **Dedupe** - Deduplicate to NKDS DataStore

---

## Platform Support

| Platform | Architecture | Notes |
|----------|-------------|-------|
| Windows | x64, ARM64 | No runtime needed. SmartScreen bypass on first run. |
| Linux | x64, ARM64 | `chmod +x` then run. Legacy builds for older glibc. |
| macOS | Apple Silicon, Intel | Remove quarantine attribute on first run. |

---

## Downloads

Releases are published to this repository. Check the [Releases](https://github.com/Nanook/NKit/releases) page for the latest builds.

---

## Source Code

The source is here: [github.com/Nanook/NKit](https://github.com/Nanook/NKit). Nearly 10 years of development, now open.

Bug reports and feature requests: open a [GitHub Issue](https://github.com/Nanook/NKit/issues).  
Contributions: see [Contributing](https://github.com/Nanook/NKit/wiki/Contributing) in the wiki.

---

## FAQ

**Q: When will the source code be released?**
It's public now - you're looking at it.

**Q: Can I contribute?**
Yes. See [Contributing](https://github.com/Nanook/NKit/wiki/Contributing) for how to build, test, and submit a PR.

**Q: Where do I report bugs?**
[GitHub Issues](https://github.com/Nanook/NKit/issues) is the primary channel. [Discord](https://discord.gg/YT792u5yWJ) is good for questions and discussion.

**Q: Is this free?**
Yes, always. NKit and NKDS are a hobby and a gift to the communities I enjoy being part of. If you'd like to support the work, you can [buy me a beer](https://ko-fi.com/nanook_) or [sponsor me](https://ko-fi.com/nanook_/tiers).

**Q: Does NKDS support all systems?**
See the Dedupe column in Supported Systems above. Switch sets support Standard NSP, Standard NSZ and CDN folder import, verification and export.

**Q: Do I need to install .NET?**
No. All releases are native AOT binaries - fully self-contained.

**Q: Where do I report bugs?**
[GitHub Issues](https://github.com/Nanook/NKit/issues) is the primary channel. [Discord](https://discord.gg/YT792u5yWJ) is good for questions and discussion.

**Q: What about NKit 1 / the old nkit.iso format?**
NKit 2 reads the legacy `.nkit.iso`/`.nkit.gcz` format for both GameCube and Wii. For GameCube, NKit 2 also writes `.nkit.iso` - use `--format nkitiso` (the old `nkit.iso` spelling is accepted as an alias). For Wii, RVZ is the recommended format. Use NKit 2 to convert your old nkit files to RVZ or (GameCube only) back to nkitiso.

---

## Links

| | |
|---|---|
| Discord | https://discord.gg/YT792u5yWJ |
| Ko-fi (Donate) | <https://ko-fi.com/nanook_> |
| Ko-fi (Sponsor) | https://ko-fi.com/nanook_/tiers |
| YouTube | https://www.youtube.com/@nanook_nkit |
| NKDS Launch Video | https://youtu.be/s1tzQhFwMS4 |

---

## License

MIT - see [LICENSE](LICENSE).

---

<p align="center">
  <sub>NKit & NKDS by <a href="https://github.com/Nanook">Nanook</a> - nearly 10 years of late-night development for game preservation.</sub>
</p>
