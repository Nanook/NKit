#if NET8_0_OR_GREATER
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Nanook.NKit.Nintendo.Switch
{
    // One private workspace per conversion. The codec never sees an original input
    // path or the final destination. Only validated files leave the workspace.
    internal sealed class StandardNsz : IDisposable
    {
        private readonly string _codec;
        private readonly string _keys;
        private readonly string _root;
        private readonly ILogScope _log;
        private readonly CancellationToken _cancel;
        private string Certificate => Path.Combine(_root, "common.cert");
        private string Package => Path.Combine(_root, "source.nsp");

        internal StandardNsz(string keys, string temp, ILogScope log, CancellationToken cancel)
        {
            if (string.IsNullOrWhiteSpace(keys))
                throw Invalid("requires prod.keys for signed verification. Set --switch:keys to the file or its directory");
            _keys = Path.GetFullPath(Directory.Exists(keys) ? Path.Combine(keys, "prod.keys") : keys);
            if (!File.Exists(_keys))
                throw Invalid("prod.keys file not found");
            _codec = Environment.GetEnvironmentVariable("NKIT_NSFW_PATH")
                ?? Path.Combine(AppContext.BaseDirectory, "nsfw", OperatingSystem.IsWindows() ? "nsfw.exe" : "nsfw");
            if (!Path.IsPathFullyQualified(_codec) || !File.Exists(_codec))
                throw Invalid("install the NSFW Standard NSZ v1 helper in the nsfw application subfolder or set NKIT_NSFW_PATH to its absolute path");
            _log = log;
            _cancel = cancel;
            _root = Path.GetFullPath(Path.Combine(string.IsNullOrEmpty(temp) ? Path.GetTempPath() : temp,
                ".nkit-nsz-" + Guid.NewGuid().ToString("N")));
            if (OperatingSystem.IsWindows())
                Directory.CreateDirectory(_root);
            else
                Directory.CreateDirectory(_root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        internal FileStream Stage() => new FileStream(Package, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072);

        internal (string Path, byte[] Hash) Encode(StandardNsp package, byte[] sourceHash)
        {
            if (package?.ManifestChecked != true || !package.IntegrityChecked)
                throw Invalid("a complete Standard NSP with verified NCA headers and CNMT is required");

            // Validate the same snapshot that will be compressed. Never let the
            // codec's automatic normalization path accept a loose or tolerated NSP.
            bool hasTicket = package.FileSystem.Files.Any(f => f.Name.EndsWith(".tik", StringComparison.Ordinal));
            string output;
            using (var input = File.OpenRead(Package))
            {
                VerifyCopy(input, package.Size, sourceHash, "staged NSP", _cancel);
                PrepareCertificate(input);
                Validate(Package, false, hasTicket);
                _log?.Info(() => "Encoding Standard NSZ v1 (solid Zstandard 1.5.7, level 19, zero workers).");
                output = Transform("compress", Package, "nsz", "--level", "19", "--threads", "0");
            }
            File.Delete(Package); // release the staged copy before reconstructing another full NSP
            using var archive = File.OpenRead(output);
            byte[] archiveHash = Digest(archive, _cancel);
            Validate(output, true, hasTicket);

            // A reproducible frame alone says nothing about omitted files or
            // changed padding. Compare the entire NSP with the incoming stream.
            string restored = Expand(output);
            using (var decoded = File.OpenRead(restored))
                VerifyCopy(decoded, package.Size, sourceHash, "reconstructed NSP", _cancel);
            File.Delete(restored);
            _log?.Info(() => "Standard NSZ v1 verified. Reconstructed NSP SHA-256 matches the source.");
            return (output, archiveHash);
        }

        internal Stream Open(SourceFile source)
        {
            string path = Path.Combine(_root, "source.nsz");
            using (var original = source.OpenFileStream(_log))
            using (var file = File.Create(path))
                Copy(original, file);
            using var input = File.OpenRead(path);
            PrepareCertificate(input);
            Validate(path, true);
            return new BufferStream(File.OpenRead(Expand(path)), _log);
        }

        private void PrepareCertificate(Stream input)
        {
            // Standard packages with a ticket end in the known common chain.
            // NSFW needs a writable copy even for validation.
            byte[] cert = new byte[StandardNsp.CertificateSize];
            if (input.Length >= cert.Length)
            {
                input.Position = input.Length - cert.Length;
                input.ReadExactly(cert);
            }
            if (!NspVerifier.IsCommonCertificate(cert))
            {
                string local = Path.Combine(Path.GetDirectoryName(_keys), "common.cert");
                if (!File.Exists(local) || new FileInfo(local).Length != cert.Length)
                    throw Invalid("requires a valid common.cert beside prod.keys for a package without a certificate");
                using var stream = File.OpenRead(local);
                stream.ReadExactly(cert);
                if (!NspVerifier.IsCommonCertificate(cert))
                    throw Invalid("common certificate SHA-256 mismatch");
            }
            File.WriteAllBytes(Certificate, cert);
        }

        private string Expand(string path) => Transform("convert", path, "nsp", "--force-convert");

        private string Transform(string verb, string file, string extension, params string[] options)
        {
            string dir = Directory.CreateDirectory(Path.Combine(_root, verb)).FullName;
            Run(verb, file, ["--keep-name", "-o", dir, .. options]);
            string[] results = Directory.GetFiles(dir, "*." + extension);
            if (results.Length != 1)
                throw Invalid($"expected exactly one .{extension} from NSFW {verb}");
            return results[0];
        }

        private void Validate(string file, bool compressed, bool? hasTicket = null)
        {
            string report = Path.Combine(_root, compressed ? "nsz.json" : "nsp.json");
            _log?.Info(() => compressed ? "Checking Standard NSZ v1 frames and content hashes." : "Checking strict Standard NSP eligibility.");
            string[] options = ["--disable-titledb", "-q", "--json", report];
            Run("validate", file, compressed ? [.. options, "--require-standard-nsz"] : options);
            if (!File.Exists(report))
                throw Invalid("the NSFW helper did not return a validation report");
            using var stream = File.OpenRead(report);
            using JsonDocument document = JsonDocument.Parse(stream);
            RequireReport(document.RootElement, compressed, new FileInfo(file).Length, hasTicket);
        }

        internal static void RequireReport(JsonElement report, bool compressed, long size, bool? hasTicket = null)
        {
            // NSFW may omit false fields. Every positive assertion is mandatory.
            bool Yes(string name) => report.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.True;
            bool No(string name) => !report.TryGetProperty(name, out var item) || item.ValueKind == JsonValueKind.False;
            bool Empty(string name) => report.TryGetProperty(name, out var item) &&
                item.ValueKind == JsonValueKind.Array && item.GetArrayLength() == 0;
            bool ValidTicket()
            {
                bool present = report.TryGetProperty("ticket", out var ticket) && ticket.ValueKind != JsonValueKind.Null;
                if (hasTicket.HasValue && present != hasTicket.Value)
                    return false;
                if (!present)
                    return No("hasTicket");
                return Yes("hasTicket") && ticket.ValueKind == JsonValueKind.Object &&
                    ticket.TryGetProperty("isValid", out var valid) && valid.ValueKind == JsonValueKind.True;
            }

            if (report.ValueKind != JsonValueKind.Object ||
                !report.TryGetProperty("fileSize", out var length) || length.ValueKind != JsonValueKind.Number ||
                !length.TryGetInt64(out long reported) || reported != size ||
                !Yes(compressed ? "isStandardNsz" : "isStandardNsp") || !No(compressed ? "isStandardNsp" : "isStandardNsz") ||
                !Yes("headerSignatureValid") || !Yes("ncaValid") || !Yes("contentValid") ||
                !No("isTolerated") || !No("isHack") || !No("isAlt") || !No("isBadTicket") ||
                !Empty("errors") || !Empty("warnings") || !ValidTicket())
                throw Invalid(compressed ? "strict Standard NSZ v1 validation failed" : "only clean, verified Standard NSP input can be compressed");
        }

        private void Run(string verb, string path, string[] options)
        {
            _cancel.ThrowIfCancellationRequested();
            var start = new ProcessStartInfo(_codec)
            {
                WorkingDirectory = _root, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (string arg in new[] { verb, path, "--strict", "-k", _keys, "-c", Certificate }.Concat(options))
                start.ArgumentList.Add(arg);

            // Never forward the helper's diagnostics, which can include ticket data.
            using var process = Process.Start(start) ?? throw Invalid("failed to start the NSFW helper");
            Task stdout = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
            Task stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
            try
            {
                process.WaitForExitAsync(_cancel).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
                process.WaitForExit();
                throw;
            }
            finally
            {
                Task.WhenAll(stdout, stderr).GetAwaiter().GetResult();
            }
            if (process.ExitCode != 0)
            {
                if (verb == "validate" && Path.GetExtension(path) == ".nsz")
                    throw Invalid($"strict Standard NSZ v1 validation failed (exit {process.ExitCode}). Check the keys, content hashes and reproducible frame encoding");
                throw Invalid($"NSFW {verb} failed for {Path.GetExtension(path)} (exit {process.ExitCode}). Check the keys, source and Standard NSZ v1 helper");
            }
        }

        private static byte[] Digest(Stream input, CancellationToken cancel) =>
            SHA256.HashDataAsync(input, cancel).AsTask().GetAwaiter().GetResult();

        internal static void VerifyCopy(Stream copy, long size, byte[] hash, string description, CancellationToken cancel)
        {
            if (copy.Length != size || !hash.AsSpan().SequenceEqual(Digest(copy, cancel)))
                throw Invalid($"{description} length or SHA-256 differs from the source");
        }

        internal void Copy(Stream from, Stream to)
        {
            byte[] buffer = new byte[131072];
            int count;
            while ((count = from.Read(buffer, 0, buffer.Length)) != 0)
            {
                _cancel.ThrowIfCancellationRequested();
                to.Write(buffer, 0, count);
                (from as BufferStream)?.ReleaseTo(from.Position);
            }
        }

        private static InvalidDataException Invalid(string reason) => new InvalidDataException($"Standard NSZ: {reason}.");

        public void Dispose()
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, true);
        }
    }
}
#endif
