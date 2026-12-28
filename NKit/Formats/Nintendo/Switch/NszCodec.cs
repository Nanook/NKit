#if NET8_0_OR_GREATER
using LibHac.Common.Keys;
using LibHac.Fs;
using LibHac.Spl;
using LibHac.Tools.Fs;
using LibHac.Tools.FsSystem;
using LibHac.Tools.FsSystem.NcaUtils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using static Nanook.NKit.Nintendo.Switch.SwitchArchive;

namespace Nanook.NKit.Nintendo.Switch
{
    internal static class NszCodec
    {
        internal static void Compress(Stream input, StandardNsp package, Stream output, string keys, CancellationToken cancel)
        {
            if (!package.IntegrityChecked || !package.ManifestChecked || input.Length != package.Size)
                throw Invalid("compression requires a verified Standard NSP");
            Transform(input, package, output, true, keys, cancel);
        }

        internal static void Expand(Stream input, Stream output, string keys, CancellationToken cancel) =>
            Transform(input, new StandardNsp(input, compressed: true), output, false, keys, cancel);

        private static void Transform(Stream input, StandardNsp package, Stream output, bool compress, string keys, CancellationToken cancel)
        {
            var members = new List<(string Name, long Size)>();
            var keySet = ExternalKeyReader.ReadKeyFile(keys);
            var files = package.FileSystem.Files;
            if (files[^1].Name.EndsWith(".cert", StringComparison.Ordinal))
            {
                byte[] ticket = new byte[StandardNsp.TicketSize];
                byte[] cert = new byte[StandardNsp.CertificateSize];
                input.Position = files[^2].FsOffset;
                input.ReadExactly(ticket);
                input.ReadExactly(cert);
                NspVerifier.CheckTicket(ticket, cert);
                keySet.ExternalKeySet.Add(new RightsId(ticket.AsSpan(0x2a0, 16)), new AccessKey(ticket.AsSpan(0x180, 16))).ThrowIfFailure();
            }

            // .nca and .ncz names occupy the same space. Fill in the final sizes
            // and offsets once the solid frames have been written.
            output.Position = package.Data.Length;
            bool hasFrame = false;
            using var storage = new StreamStorage(input, true);
            if (compress)
                ValidateSections(storage, package, keySet, cancel);
            byte[] buffer = new byte[131072];
            foreach (IFsFile file in files)
            {
                if (file.IsSystemFile)
                    continue;
                cancel.ThrowIfCancellationRequested();
                string name = file.Name;
                long start = output.Position;
                using var part = new SubStorage(storage, file.FsOffset, file.FsSize);
                using var stream = part.AsStream(FileAccess.Read, true);
                bool compressed = name.EndsWith(".ncz", StringComparison.Ordinal);
                if (compressed || name.EndsWith(".nca", StringComparison.Ordinal))
                {
                    var nca = new Nca(keySet, part);
                    bool eligible = IsEligible(nca, file.FsSize, compressed);
                    long size = nca.Header.NcaSize;
                    if (!compress && eligible != compressed)
                        throw Invalid("unexpected NCZ selection");
                    if (eligible)
                    {
                        hasFrame = true;
                        if (compress)
                            StandardNcz.Write(nca, stream, output, cancel);
                        else
                            StandardNcz.Read(stream, output, size, cancel);
                        members.Add((name[..^4] + (compress ? ".ncz" : ".nca"), output.Position - start));
                        continue;
                    }
                }

                for (long left = file.FsSize; left > 0;)
                {
                    cancel.ThrowIfCancellationRequested();
                    int count = (int)Math.Min(buffer.Length, left);
                    stream.ReadExactly(buffer, 0, count);
                    output.Write(buffer, 0, count);
                    left -= count;
                }
                members.Add((name, file.FsSize));
            }
            if (!hasFrame)
                throw Invalid("at least one eligible NCZ is required");
            if (output.Length != output.Position)
                throw Invalid("unexpected archive length");
            output.Position = 0;
            output.Write(SwitchCdn.BuildHeader(members));
        }

        internal static bool IsEligible(Nca nca, long length, bool compressed)
        {
            long size = nca.Header.NcaSize;
            if (nca.VerifyHeaderSignature() != LibHac.Common.Validity.Valid || size < StandardNsp.NcaHeaderSize ||
                size % 0x200 != 0 || (!compressed && size != length))
                throw new InvalidDataException("Invalid NCA header signature or size.");
            return size > StandardNcz.HeaderSize && nca.Header.ContentType is
                NcaContentType.Program or NcaContentType.Data or NcaContentType.PublicData;
        }

        private static void ValidateSections(IStorage storage, StandardNsp package, KeySet keys, CancellationToken cancel)
        {
            // A matching encrypted content hash cannot tell us whether the
            // ticket actually opens that content. Check before encoding any NCZ.
            bool needsTicket = false;
            bool verifiedTicket = false;
            foreach (IFsFile file in package.FileSystem.Files)
            {
                if (!file.Name.EndsWith(".nca", StringComparison.Ordinal))
                    continue;
                using var part = new SubStorage(storage, file.FsOffset, file.FsSize);
                var nca = new Nca(keys, part);
                needsTicket |= nca.Header.HasRightsId;
                verifiedTicket |= ValidateSections(nca, cancel);
            }
            if (needsTicket && !verifiedTicket)
                throw Invalid("no encrypted section could verify the ticket");
        }

        internal static bool ValidateSections(Nca nca, CancellationToken cancel)
        {
            bool verifiedTicket = false;
            for (int i = 0; i < 4; i++)
            {
                cancel.ThrowIfCancellationRequested();
                if (!nca.Header.IsSectionEnabled(i))
                    continue;
                if (nca.GetFsHeader(i).ExistsSparseLayer())
                    throw new InvalidDataException("sparse NCAs are unsupported");
                var result = nca.ValidateSectionMasterHash(i);
                // A standalone patch lacks the base image needed to validate
                // its combined filesystem. Its NCA still has a full CNMT hash.
                if (result == LibHac.Common.Validity.Unchecked && nca.GetFsHeader(i).EncryptionType == NcaEncryptionType.AesCtrEx)
                    continue;
                if (result != LibHac.Common.Validity.Valid)
                    throw new InvalidDataException($"NCA section integrity check failed ({nca.Header.ContentType} {i}, {nca.GetFsHeader(i).EncryptionType}, {result})");
                if (nca.Header.HasRightsId && nca.GetFsHeader(i).EncryptionType == NcaEncryptionType.AesCtr)
                    verifiedTicket = true;
            }
            return verifiedTicket;
        }
    }
}
#endif
