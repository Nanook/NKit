#if NET8_0_OR_GREATER
using LibHac.Common;
using LibHac.Common.Keys;
using LibHac.Fs;
using LibHac.Fs.Fsa;
using LibHac.FsSystem;
using ContentType = LibHac.Ncm.ContentType;
using LibHac.Tools.Fs;
using LibHac.Tools.FsSystem;
using LibHac.Tools.FsSystem.NcaUtils;
using LibHac.Tools.Ncm;
using System;
using System.Collections.Generic;
using System.Linq;
using static Nanook.NKit.Nintendo.Switch.StandardNsp;

namespace Nanook.NKit.Nintendo.Switch
{
    // Only the metadata NCA needs a filesystem read. Capture it as it passes so even
    // an archived NSP never needs a second pass or a seek over the payload NCAs.
    internal sealed class NspManifestVerifier
    {
        internal const int MaxMetadataSize = 64 * 1024 * 1024;
        internal string RightsId => _rightsId?.ToHexString().ToLowerInvariant();
        private readonly KeySet _keys;
        private readonly List<(byte[] Hash, long Size, NcaContentType Type)> _contents = new();
        private readonly byte[] _header = new byte[NcaHeaderSize];
        private byte[] _metadata;
        private byte[] _rightsId;
        private int _generation;
        private bool _update;
        private bool _hasMain;

        public NspManifestVerifier(string keysPath)
        {
            if (!System.IO.File.Exists(keysPath))
                throw Invalid("Switch keys file not found");
            _keys = ExternalKeyReader.ReadKeyFile(keysPath);
        }

        public void Capture(IFsFile file, long offset, byte[] buffer, int start, int count)
        {
            if (offset == 0 && file.Name.EndsWith(".cnmt.nca", StringComparison.Ordinal))
            {
                if (file.FsSize > MaxMetadataSize)
                    throw Invalid("metadata NCA exceeds the 64 MiB verification limit");
                _metadata = new byte[file.FsSize];
            }
            byte[] target = _metadata ?? _header;
            if (offset < target.Length)
                Array.Copy(buffer, start, target, offset, Math.Min(count, target.Length - offset));
        }

        // A CDN source must select its members before streaming. Use the same signed
        // headers and integrity-checked CNMT parser for planning and final verification.
        internal Nca ReadHeader(IStorage storage, string name, long size)
        {
            Nca nca = new Nca(_keys, storage);
            if (nca.VerifyHeaderSignature() != Validity.Valid || nca.Header.NcaSize != size)
                throw Invalid($"invalid signed NCA header or size for {name}");
            if (nca.Header.HasRightsId)
            {
                _rightsId ??= nca.Header.RightsId.ToArray();
                if (!nca.Header.RightsId.SequenceEqual(_rightsId))
                    throw Invalid("multiple rights IDs");
            }
            return nca;
        }

        private Cnmt ReadCnmt(Nca nca)
        {
            if (nca.Header.ContentType != NcaContentType.Meta)
                throw Invalid("expected a metadata NCA");
            using var fs = nca.OpenFileSystem(NcaSectionType.Data, IntegrityCheckLevel.ErrorOnInvalid);
            string path = fs.EnumerateEntries("/", "*.cnmt").Single().FullPath;
            using var cnmtFile = new UniqueRef<IFile>();
            fs.OpenFile(ref cnmtFile.Ref, path.ToU8Span(), OpenMode.Read).ThrowIfFailure();
            using var stream = cnmtFile.Get.AsStream();
            Cnmt cnmt = new Cnmt(stream);
            _update = (byte)cnmt.Type is 0x81 or 0x84; // Patch or DataPatch
            if ((byte)cnmt.Type is not (0x80 or 0x81 or 0x82 or 0x84))
                throw Invalid("unsupported CNMT type");
            return cnmt;
        }

        internal IEnumerable<(string Name, long Size)> ReadCdnContents(string name, byte[] metadata)
        {
            using var storage = new MemoryStorage(metadata);
            Cnmt cnmt = ReadCnmt(ReadHeader(storage, name, metadata.Length));
            foreach (var entry in cnmt.ContentEntries)
                if (entry.Type != ContentType.DeltaFragment)
                    yield return (entry.NcaId.ToHexString().ToLowerInvariant() + ".nca", entry.Size);
        }

        public void CheckNca(IFsFile file, byte[] hash)
        {
            using var storage = new MemoryStorage(_metadata ?? _header);
            Nca nca = ReadHeader(storage, file.Name, file.FsSize);
            NcaContentType type = nca.Header.ContentType;
            if (_metadata == null)
            {
                _contents.Add((hash, file.FsSize, type));
                if (!_hasMain && type is NcaContentType.Program or NcaContentType.PublicData)
                {
                    _hasMain = true;
                    _generation = nca.Header.KeyGeneration;
                }
                return;
            }

            if (!_hasMain)
                throw Invalid("missing main NCA");
            Cnmt cnmt = ReadCnmt(nca);

            int index = 0;
            foreach (var entry in cnmt.ContentEntries)
            {
                if (entry.Type == ContentType.DeltaFragment)
                    continue;
                if (index >= _contents.Count)
                    throw Invalid("missing CNMT content");
                var actual = _contents[index++];
                if (!actual.Hash.AsSpan().SequenceEqual(entry.Hash) || !actual.Hash.AsSpan(0, 16).SequenceEqual(entry.NcaId)
                    || actual.Size != entry.Size || !MatchesType(entry.Type, actual.Type))
                    throw Invalid($"CNMT order, hash, size or content type mismatch at entry {index}");
            }
            if (index != _contents.Count)
                throw Invalid("extra NCA or delta fragment");
            _metadata = null;
        }

        private static bool MatchesType(ContentType expected, NcaContentType actual) => expected switch
        {
            ContentType.Program => actual == NcaContentType.Program,
            ContentType.Data => actual is NcaContentType.Data or NcaContentType.PublicData,
            ContentType.Control => actual == NcaContentType.Control,
            ContentType.HtmlDocument => actual == NcaContentType.Manual,
            ContentType.LegalInformation => actual == NcaContentType.Manual,
            _ => false
        };

        public void Complete(byte[] ticket)
        {
            if ((_rightsId == null) != (ticket == null))
                throw Invalid("missing or unexpected ticket");
            if (ticket == null)
                return;
            bool signedTicket = !NspVerifier.Filled(ticket, 4, 256, 0xff);
            if (!ticket.AsSpan(0x2a0, 16).SequenceEqual(_rightsId)
                || ticket[0x285] != (_generation < 3 ? 0 : _rightsId[15])
                || _update != signedTicket)
                throw Invalid("ticket does not match the signed content");
        }
    }
}
#endif
