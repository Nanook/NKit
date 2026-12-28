using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using static Nanook.NKit.Nintendo.Switch.StandardNsp;

namespace Nanook.NKit.Nintendo.Switch
{
    // Present the selected CDN members as one Standard NSP. The normal Switch
    // image pipeline checks every hash and signature before committing output.
    internal static class SwitchCdn
    {
        // Ordinary CDN import can select a subset and supply a missing chain. NSZ
        // creation must instead prove that the *original* directory is canonical.
        internal static void RequireCanonicalMembers(SourceFile source, StandardNsp package)
        {
            var expected = new HashSet<string>(package.FileSystem.Files.Where(f => !f.IsSystemFile)
                .Select(f => f.Name), StringComparer.Ordinal);
            string folder = source.ImageFiles[0].Path;
            if (source.IsArchived)
            {
                var parts = source.ArchiveFiles.Select(p => new FileInfo(Path.Combine(p.Path, p.FileName))).ToArray();
                using var archive = SharpCompress.Archives.ArchiveFactory.OpenArchive(parts);
                foreach (var item in archive.Entries.Where(e => !e.IsDirectory))
                {
                    string path = item.Key.Replace('\\', '/');
                    int start = path.LastIndexOf('/') + 1;
                    if (path.Substring(0, start) == folder.Replace('\\', '/') && !expected.Remove(path.Substring(start)))
                        throw Invalid("Standard NSZ requires an exact CDN set without extra or misnamed files");
                }
            }
            else
            {
                foreach (string path in Directory.EnumerateFiles(folder))
                    if (!expected.Remove(Path.GetFileName(path)))
                        throw Invalid("Standard NSZ requires an exact CDN set without extra or misnamed files");
            }
            if (expected.Count != 0)
                throw Invalid("Standard NSZ requires every CDN member, including any rights-ID certificate, in the source folder");
        }

        internal static Stream Open(SourceFile source, string keys, ILogScope log, CancellationToken? cancel)
        {
#if NET8_0_OR_GREATER
            if (source.ImageFiles.Count(f => f.FileName.EndsWith(".cnmt.nca", StringComparison.OrdinalIgnoreCase)) != 1)
                throw Invalid("Switch CDN requires one .cnmt.nca per directory");
            if (string.IsNullOrWhiteSpace(keys))
                throw Invalid("Switch CDN requires prod.keys to read the signed CNMT. Set --switch:keys to the file or its directory");
            string keyFile = Directory.Exists(keys) ? Path.Combine(keys, "prod.keys") : keys;
            var manifest = new NspManifestVerifier(keyFile);
            var files = new Dictionary<string, SourceFileItem>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in source.ImageFiles)
                if (!files.TryAdd(file.FileName, file))
                    throw Invalid($"ambiguous CDN member {file.FileName}");

            SourceFileItem Require(string name, long size)
            {
                if (!files.TryGetValue(name, out var file))
                    throw Invalid($"missing CDN member {name}");
                if (file.Size != size)
                    throw Invalid($"incorrect size for CDN member {name}");
                return file;
            }

            var meta = source.ImageFiles[0];
            if (meta.Size < NcaHeaderSize || meta.Size > NspManifestVerifier.MaxMetadataSize)
                throw Invalid("invalid CDN metadata NCA size");
            byte[] metadata = new byte[meta.Size];
            using (var stream = source.OpenRawPart(meta))
                ReadFully(stream, metadata, 0, metadata.Length);

            // The input order is immaterial. Probe just the headers to identify the
            // required ticket, including for titles with some rights-free NCAs.
            var members = new List<(string Name, long Size, Func<Stream> Open)>();
            byte[] header = new byte[NcaHeaderSize];
            foreach (var (name, size) in manifest.ReadCdnContents(meta.FileName, metadata))
            {
                cancel?.ThrowIfCancellationRequested();
                var part = Require(name, size);
                using var input = source.OpenRawPart(part);
                ReadFully(input, header, 0, header.Length);
                using var storage = new LibHac.Fs.MemoryStorage(header);
                manifest.ReadHeader(storage, name, size);
                members.Add((name, size, () => source.OpenRawPart(part)));
            }
            members.Add((meta.FileName.ToLowerInvariant(), meta.Size, () => new MemoryStream(metadata, false)));

            if (manifest.RightsId != null)
            {
                string ticketName = manifest.RightsId + ".tik";
                string certName = manifest.RightsId + ".cert";
                var ticket = Require(ticketName, TicketSize);
                members.Add((ticketName, ticket.Size, () => source.OpenRawPart(ticket)));

                // No-Intro folders may omit the common chain. Read the local copy
                // directly without creating or replacing files in the source.
                if (files.TryGetValue(certName, out var cert) || files.TryGetValue("common.cert", out cert))
                {
                    Require(cert.FileName, CertificateSize);
                    members.Add((certName, cert.Size, () => source.OpenRawPart(cert)));
                }
                else
                {
                    string path = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(keyFile)), "common.cert");
                    if (!File.Exists(path) || new FileInfo(path).Length != CertificateSize)
                        throw Invalid($"missing {certName} or common.cert beside prod.keys");
                    members.Add((certName, CertificateSize, () => File.OpenRead(path)));
                }
            }

            log?.Info(() => $"Switch CDN: streaming {members.Count} files in CNMT order as Standard NSP.");
            return OpenPackage(members, log);
#else
            throw new NotSupportedException("Switch CDN input requires the .NET 8 or later NKit build.");
#endif
        }

        // Sizes come from the manifest, so the complete small header can be built
        // before any payload is copied. SourceStream opens only one part at a time.
        internal static Stream OpenPackage(IReadOnlyList<(string Name, long Size, Func<Stream> Open)> members, ILogScope log)
        {
            byte[] header = BuildHeader(members.Select(m => (m.Name, m.Size)).ToArray());
            long[] sizes = members.Select(m => m.Size).Prepend(header.LongLength).ToArray();
            return new BufferStream(SourceStream.Open(
                i => i == 0 ? new MemoryStream(header, false) : members[i - 1].Open(), sizes, false, log), log);
        }

        internal static byte[] BuildHeader(IReadOnlyList<(string Name, long Size)> members)
        {
            if (members.Count is < 2 or > 65536)
                throw Invalid("invalid CDN member count");
            int names = 16 + 24 * members.Count;
            int end = checked(names + members.Sum(m => m.Name.Length + 1));
            byte[] header = new byte[checked(end + 32 - end % 32)];
            using (var writer = new BinaryWriter(new MemoryStream(header)))
            {
                writer.Write("PFS0"u8);
                writer.Write(members.Count);
                writer.Write(header.Length - names);
                writer.Write(0);
                long offset = 0;
                int nameOffset = 0;
                foreach (var member in members)
                {
                    writer.Write(offset);
                    writer.Write(member.Size);
                    writer.Write(nameOffset);
                    writer.Write(0);
                    offset = checked(offset + member.Size);
                    nameOffset += member.Name.Length + 1;
                }
                foreach (var member in members)
                {
                    writer.Write(Encoding.ASCII.GetBytes(member.Name));
                    writer.Write((byte)0);
                }
            }
            return header;
        }
    }
}
