#if NET8_0_OR_GREATER
using Nanook.NKit.Nintendo.Switch;
using Nanook.NKit.Steps.Shared;
using System;
using System.IO;
using System.Security.Cryptography;

namespace Nanook.NKit
{
    internal sealed class ConvertSwitchArchiveStep : StepBase, IStep, IDisposable
    {
        private readonly NKitStepContext _step;
        private readonly bool _card;
        private string Extension => _card ? "xcz" : "nsz";
        private SwitchArchive _workspace;
        private FileStream _staged;
        private IncrementalHash _sourceHash;

        internal override bool ContractReqPatch => false;
        internal override bool ContractReqChk => false;
        internal override bool ContractFullScan => true;
        internal override bool ContractIsLossy => false;
        internal override bool ContractIsExpand => false;
        internal override bool ContractIsFix => false;
        internal override OutputType ContractOutputType => OutputType.Image;
        internal override bool ContractCanCrc => false;
        internal override bool ContractCanHash => false;
        internal override string ComponentTag => _card ? LogScopes.StepConvertSwitchXcz : LogScopes.StepConvertSwitchNsz;

        public override string ProposedName() => _step.SourceImageName + "." + Extension;

        internal ConvertSwitchArchiveStep(NKitStepContext step)
        {
            _step = step;
            _card = step.StepInfo.Name == "Convert-Switch-Xcz";
            CheckContract(step.StepInfo);
            step.AddSettingsInfo("ConvertTo", _card ? "Standard XCZ v1 (mandatory verified FullXCI)" : "Standard NSZ v1 (mandatory signed verification)");
        }

        public override void Initialise(IStepContext context)
        {
            base.Initialise(context);
            if (_card)
            {
                if (context.SourceFile.ImageType != SourceImageType.Xci || _step.Header is not StandardXci)
                    throw new InvalidDataException("Standard XCZ requires a Standard XCI or a complete split pair.");
            }
            else
            {
                if (context.SourceFile.ImageType is not (SourceImageType.Nsp or SourceImageType.SwitchCdn) ||
                    _step.Header is not StandardNsp package)
                    throw new InvalidDataException("Standard NSZ requires a Standard NSP or a complete Switch CDN folder.");
                if (context.SourceFile.ImageType == SourceImageType.SwitchCdn)
                    SwitchCdn.RequireCanonicalMembers(context.SourceFile, package);
            }
            _workspace = new SwitchArchive((context.Settings as SettingsDataProvider)?.KeysPath, context.WritePath,
                context.Log, _step.CancelToken.GetValueOrDefault(), _card);
            _staged = _workspace.Stage();
            _sourceHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        }

        public override void Process(ISection section)
        {
            base.Process(section);
            int count = checked((int)section.Size);
            _sourceHash.AppendData(section.Encrypted, 0, count);
            _staged.Write(section.Encrypted, 0, count);
        }

        public void Patched(ISection section) => throw new InvalidOperationException("Switch archives cannot use patched input.");

        public override void ProcessResults()
        {
            // Reached only after all ordered section checks and Image.SetScanProperties.
            // The exception cleanup path calls StepBase.processResults directly.
            base.ProcessingComplete();
            _staged.Dispose();
            var archive = _workspace.Encode((ISwitchPackage)_step.Header, _sourceHash.GetHashAndReset());
            using var file = File.OpenRead(archive.Path);
            OutStream.NewPart(_step.SourceImageName, Extension, true);
            _workspace.Copy(file, OutStream);
            base.ProcessResults();

            // Check the closed output on disk before the task publishes it.
            string path = Path.Combine(OutStream.BasePath, OutStream.ChecksummedFiles[0].FileName);
            using var written = File.OpenRead(path);
            SwitchArchive.VerifyCopy(written, file.Length, archive.Hash, "written archive", _step.CancelToken.GetValueOrDefault());
        }

        public void Dispose()
        {
            _sourceHash?.Dispose();
            _staged?.Dispose();
            _workspace?.Dispose();
        }
    }
}
#endif
