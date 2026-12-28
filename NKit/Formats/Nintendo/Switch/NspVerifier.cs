using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using static Nanook.NKit.Nintendo.Switch.StandardNsp;

namespace Nanook.NKit.Nintendo.Switch
{
    /// <summary>One forward pass. NCAs remain opaque and are always stored unchanged.</summary>
    internal sealed class NspVerifier : IDisposable
    {
        private const string CommonCertificateHash = "3c4f20dca231655e90c75b3e9689e4dd38135401029ab1f2ea32d1c2573f1dfe";
        private readonly StandardNsp _package;
        private readonly IncrementalHash _hash;
        private int _index = 1; // skip the PFS0 header
        private long _written;
        private byte[] _ticket;
        private byte[] _certificate;
#if NET8_0_OR_GREATER
        private readonly NspManifestVerifier _manifest;
#endif

        internal NspVerifier(StandardNsp package, string keys)
        {
            _package = package;
            if (!string.IsNullOrEmpty(keys))
            {
#if NET8_0_OR_GREATER
                _manifest = new NspManifestVerifier(Directory.Exists(keys) ? Path.Combine(keys, "prod.keys") : keys);
#else
                throw new NotSupportedException("Switch keys require the .NET 8 or later NKit build.");
#endif
            }
            _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        }

        internal void Append(IFsFile file, long offset, byte[] buffer, int start, int count)
        {
            if (file != _package.FileSystem.Files[_index] || offset != _written || count > file.FsSize - offset)
                throw Invalid("discontinuous member data");
            bool nca = file.Name.EndsWith(".nca", StringComparison.Ordinal);
            if (nca)
            {
                _hash.AppendData(buffer, start, count);
#if NET8_0_OR_GREATER
                _manifest?.Capture(file, offset, buffer, start, count);
#endif
            }
            else
            {
                byte[] target = file.Name.EndsWith(".tik", StringComparison.Ordinal)
                    ? _ticket ??= new byte[TicketSize]
                    : _certificate ??= new byte[CertificateSize];
                Array.Copy(buffer, start, target, offset, count);
            }

            _written += count;
            if (_written != file.FsSize)
                return;
            if (nca)
            {
                byte[] hash = _hash.GetHashAndReset();
                if (!MatchesId(hash, file.Name))
                    throw Invalid($"SHA-256 content ID mismatch for {file.Name}");
#if NET8_0_OR_GREATER
                _manifest?.CheckNca(file, hash);
#endif
            }
            _written = 0;
            if (++_index != _package.FileSystem.Files.Count)
                return;

            if (_ticket != null)
            {
                if (!MatchesId(_ticket.AsSpan(0x2a0, 16), file.Name))
                    throw Invalid("ticket rights ID does not match the ticket and certificate names");
                CheckTicket(_ticket, _certificate);
            }
#if NET8_0_OR_GREATER
            if (_manifest != null)
            {
                _manifest.Complete(_ticket);
                _package.ManifestChecked = true;
            }
#endif
            _package.IntegrityChecked = true;
        }

        internal static bool MatchesId(ReadOnlySpan<byte> id, string name)
        {
            const string hex = "0123456789abcdef";
            for (int i = 0; i < 16; i++)
                if (name[2 * i] != hex[id[i] >> 4] || name[2 * i + 1] != hex[id[i] & 15])
                    return false;
            return true;
        }

        internal static bool IsCommonCertificate(byte[] certificate)
        {
            using SHA256 sha = SHA256.Create();
            return certificate?.Length == CertificateSize && sha.ComputeHash(certificate).ToHexString().ToLowerInvariant() == CommonCertificateHash;
        }

        internal static void CheckTicket(byte[] ticket, byte[] certificate)
        {
            if (!IsCommonCertificate(certificate))
                throw Invalid("common certificate SHA-256 mismatch");

            byte[] issuer = new byte[64];
            Encoding.ASCII.GetBytes("Root-CA00000003-XS00000020").CopyTo(issuer, 0);
            if (ticket.Length != TicketSize || BinaryPrimitives.ReadUInt32LittleEndian(ticket) != 0x10004
                || !Filled(ticket, 0x104, 0x3c, 0) || !ticket.AsSpan(0x140, 64).SequenceEqual(issuer)
                || !Filled(ticket, 0x190, 0xf0, 0) || ticket[0x280] != 2 || ticket[0x281] != 0
                || !Filled(ticket, 0x282, 3, 0) || !Filled(ticket, 0x286, 0x1a, 0)
                || !Filled(ticket, 0x2b0, 8, 0) || BinaryPrimitives.ReadUInt32LittleEndian(ticket.AsSpan(0x2b8)) != TicketSize
                || !Filled(ticket, 0x2bc, 4, 0))
                throw Invalid("ticket is not normalized");

            // NSFW retains signed update tickets. Validate those against the known common chain.
            if (!Filled(ticket, 4, 256, 0xff))
            {
                using RSA rsa = RSA.Create();
                rsa.ImportParameters(new RSAParameters
                {
                    Modulus = certificate.AsSpan(1480, 256).ToArray(),
                    Exponent = certificate.AsSpan(1736, 4).ToArray()
                });
                if (!rsa.VerifyData(ticket.AsSpan(0x140), ticket.AsSpan(4, 256), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
                    throw Invalid("invalid update ticket signature");
            }
        }

        internal static bool Filled(byte[] data, int start, int count, byte value)
        {
            for (int i = start; i < start + count; i++)
                if (data[i] != value)
                    return false;
            return true;
        }

        public void Dispose() => _hash.Dispose();
    }
}
