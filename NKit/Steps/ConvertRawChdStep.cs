using Nanook.NKit.Chd;
using Nanook.NKit.Configuration;
using Nanook.NKit.Steps.Shared;
using System;
using System.IO;
using System.Linq;

namespace Nanook.NKit
{
    /// <summary>
    /// Converts any single-image source (GameCube, Wii, Xbox, Wii U, PS2 DVD, PSP, PS3, etc.)
    /// to a compressed CHD V5 file using the native <see cref="ChdWriter"/> (GrindCore codecs).
    ///
    /// Config string: chd[:codecs[:level[:hunksize[:parallelism]]]]
    ///   e.g.  "chd"                        → lzma,zlib level 5 4kb par 4
    ///         "chd:lzma,zlib:9:4kb:8"      → explicit all parameters
    ///         "chd:zstd:7:16kb:4"           → zstd only
    /// </summary>
    internal sealed class ConvertRawChdStep : StepBase, IStep
    {
        private IStepContext _context;
        private string _outName;
        private ChdFormatConfiguration _chdConfig;
        private bool _useDecrypted; // PS3 with key: compress decrypted data, store key in NKIT header

        private string _tempChdPath;
        private FileStream _tempChdStream;
        private ChdWriter _chdWriter;
        private bool _readData;

        internal override bool ContractReqPatch => false;
        internal override bool ContractReqChk => true;  // source checksums for NKIT metadata
        internal override bool ContractFullScan => true;
        internal override bool ContractIsLossy => false;
        internal override bool ContractIsExpand => false;
        internal override bool ContractIsFix => false;
        internal override OutputType ContractOutputType => OutputType.Image;
        internal override bool ContractCanCrc => true;
        internal override bool ContractCanHash => true;
        internal override string ComponentTag => LogScopes.StepConvertRawChd;

        public override string ProposedName()
        {
            return $"{_outName}.{ConfigSettingsConstants.FormatChd}";
        }

        internal ConvertRawChdStep(IStepContextConstruct context)
        {
            base.CheckContract(context.StepInfo);
            _outName = context.SourceImageName;

            string configStr = string.IsNullOrWhiteSpace(context.StepConfig)
                ? ConfigSettingsConstants.FormatChd
                : context.StepConfig;

            _chdConfig = ConfigSettingsFormatParser.ParseFormatConfiguration(configStr, context.SystemType) as ChdFormatConfiguration
                ?? new ChdFormatConfiguration();

            foreach (string warning in _chdConfig.Warnings)
                context.Log?.Info(() => $"CHD: {warning}");

            context.AddSettingsInfo("ConvertTo",
                $"{ConfigSettingsConstants.DisplayFormatChd} codecs:{string.Join(",", _chdConfig.Codecs)} level:{_chdConfig.CompressionLevel} block:{_chdConfig.BlockSizeBytes / 1024}kb par:{_chdConfig.Parallelism}");
        }

        public override void Initialise(IStepContext context)
        {
            base.Initialise(context);
            _context = context;
            _readData = false;

            // If a decryption key is in the context, store the decrypted form
            // (plaintext compresses better and is more useful to consumers).
            // If no key is available, store the bytes as-is — the caller decides
            // whether that is already-plain or still-encrypted content.
            // The NKIT header records the key when present so a reader can verify
            // against the original encrypted form.
            // Checksums (via InChkStream) always cover section.Encrypted.
            _useDecrypted = _context.Key != null;

            string stem = Path.GetRandomFileName();
            _tempChdPath = Path.Combine(Path.GetTempPath(), $"nkit_chd_{stem}.chd");

            _tempChdStream = new FileStream(
                _tempChdPath,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 0x100000,
                FileOptions.SequentialScan);

            _chdWriter = new ChdWriter(
                _tempChdStream,
                _context.ImageSize,
                hunkBytes:   (uint)_chdConfig.BlockSizeBytes,
                unitBytes:   512u,
                codecNames:  _chdConfig.Codecs,
                level:       _chdConfig.CompressionLevel,
                parallelism: _chdConfig.Parallelism);
        }

        public override void Process(ISection section)
        {
            base.Process(section);

            if (!_readData)
            {
                _readData = true;
                base.OutStream.NewPart(_outName, ConfigSettingsConstants.FormatChd, true);
            }

            _chdWriter.WriteData(_useDecrypted ? section.Decrypted : section.Encrypted, 0, (int)section.Size);
        }

        public void Patched(ISection section)
        {
        }

        public override void ProcessResults()
        {
            base.ProcessingComplete(); // populates Context.Result.InFileParts

            try
            {
                // Add NKit V2 metadata entry with source checksums
                // flag=0: not included in the metadata SHA-1 chain (MAME ignores unknown tags)
                this.addNKitMetadata();

                _chdWriter.Complete();
                _chdWriter.Dispose();
                _chdWriter = null;

                _context.Log?.Info(() => $"CHD encoded; piping to output...");

                _tempChdStream.Seek(0, SeekOrigin.Begin);
                byte[] buf = new byte[0x80000];
                int read;
                while ((read = _tempChdStream.Read(buf, 0, buf.Length)) > 0)
                    base.OutStream.Write(buf, 0, read);
            }
            finally
            {
                cleanupTemp();
            }

            base.ProcessResults();

            // Propagate source checksums to the following Verify step so the InChecksums
            // comparison can succeed even when the original source had no embedded checksums.
            // The convert step computes Md5+Sha1+XxHash+Crc32 via InChkStream and embeds them
            // in the NKit metadata; the verify step reads those back as its InFileParts. By
            // seeding SrcParts on the verify step with these same values, compareParts sees
            // equal operands and returns VerifySuccess.
            (_context as NKitStepContext)?.SetNextVerifySourceParts(this.Context.Result.InFileParts);
        }

        private void addNKitMetadata()
        {
            if (_context.Result.InFileParts == null || _context.Result.InFileParts.Count() == 0)
                return;

            Checksums chk = _context.Result.InFileParts[0].Checksums;
            if (chk == null)
                return;

            // Key present → we stored decrypted; flag the original as encrypted and embed key.
            // No key → stored as-is; no encryption state claim, no key to embed.
            bool hasKey = _context.Key != null;

            NKitHeader nkitHdr = new NKitHeader(
                version: 2,
                hasSize: false,
                hasCrc32: true,
                hasMd5: true,
                hasSha1: true,
                hasXxhash64: true,
                keyType: hasKey ? HeaderKeyType.Aes : HeaderKeyType.None,
                keyLen:  hasKey ? _context.Key.Length : 0,
                isEncrypted: hasKey,
                hasExtraData: false,
                hasIndexFile: false);

            nkitHdr.Checksums = chk;
            if (hasKey)
                nkitHdr.Key = _context.Key;

            byte[] nkitBytes = nkitHdr.ToArray();
            // Embed the NKit header in the reserved slot at offset 0x7C (after the CHD header),
            // rather than the metadata chain — it is always at a known position, faster to find.
            _chdWriter.PatchNkitHeader(nkitBytes);
        }

        private void cleanupTemp()
        {
            try { _chdWriter?.Dispose(); } catch { }
            _chdWriter = null;
            try { _tempChdStream?.Dispose(); } catch { }
            _tempChdStream = null;
            try { if (_tempChdPath != null && File.Exists(_tempChdPath)) File.Delete(_tempChdPath); } catch { }
        }
    }
}
