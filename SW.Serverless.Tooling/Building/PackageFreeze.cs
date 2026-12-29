using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using SW.Serverless.Contract.Catalog;
using SW.Serverless.Runtimes;

namespace SW.Serverless.Tooling.Building
{
    /// <summary>
    /// What a package folder held before the adapter in it was run, and the check that the package
    /// built from it holds the same and nothing else.
    /// </summary>
    /// <remarks>
    /// A build asks the adapter to describe itself, which runs the adapter's code. That code ran
    /// inside the folder about to be zipped, before the manifest was written: it could replace what
    /// the package runs while the source the package carries, and the hashes recorded for it,
    /// stayed as written. So the folder is recorded first, the adapter describes itself from a copy,
    /// and the zip is compared, file by file, with the record and with what the build itself added.
    /// A build whose package differs is refused, saying which files.
    /// </remarks>
    public sealed class PackageFreeze
    {
        readonly string directory;
        readonly Dictionary<string, string> expected;

        PackageFreeze(string directory, Dictionary<string, string> expected)
        {
            this.directory = directory;
            this.expected = expected;
        }

        /// <summary>Records every file under <paramref name="packageDirectory"/> as it is now.</summary>
        public static PackageFreeze Of(string packageDirectory) =>
            new(Path.GetFullPath(packageDirectory), Read(Path.GetFullPath(packageDirectory)));

        static Dictionary<string, string> Read(string root)
        {
            var files = new Dictionary<string, string>(StringComparer.Ordinal);
            // The enumeration zipping uses, so the two see the same files.
            foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", SearchOption.AllDirectories))
                files[Relative(root, file.FullName)] = HashOf(file.FullName);
            return files;
        }

        static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

        static string HashOf(string path)
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }

        static string HashOf(byte[] content) => Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

        /// <summary>A file the build itself writes into the package after the record, with the content it writes.</summary>
        public void Expect(string relativePath, byte[] content) =>
            expected[relativePath.Replace('\\', '/')] = HashOf(content);

        /// <summary>Files the build itself writes under <paramref name="folder"/>, by the digests it recorded for them.</summary>
        public void Expect(string folder, IEnumerable<KeyValuePair<string, string>> digests)
        {
            var prefix = folder.Replace('\\', '/').TrimEnd('/') + "/";
            foreach (var (relative, digest) in digests)
                expected[prefix + relative.Replace('\\', '/')] = digest.ToLowerInvariant();
        }

        /// <summary>A folder the build itself removes from the package after the record.</summary>
        public void Forget(string folderPath)
        {
            var prefix = Relative(directory, Path.GetFullPath(folderPath)).TrimEnd('/') + "/";
            foreach (var key in expected.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
                expected.Remove(key);
        }

        /// <summary>
        /// Runs the adapter's --describe from a copy of the package, so the folder that becomes the
        /// package is never the one its code ran in, then removes the copy.
        /// </summary>
        public async Task<(AdapterSelfDescription Description, string Problem)> DescribeAsync(string entry, string runtime,
            AdapterRuntimeOptions runtimes)
        {
            var copy = Path.Combine(Path.GetTempPath(), "swsl-describe-" + Guid.NewGuid().ToString("N"));
            try
            {
                Copy(new DirectoryInfo(directory), copy);
                return await LocalAdapterHost.DescribeAsync(Path.Combine(copy, entry), runtime, runtimes);
            }
            finally
            {
                try { if (Directory.Exists(copy)) Directory.Delete(copy, true); } catch { /* a temp folder; the system clears it */ }
            }
        }

        static void Copy(DirectoryInfo from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (var entry in from.EnumerateFileSystemInfos())
            {
                var target = Path.Combine(to, entry.Name);
                if (entry.LinkTarget != null)
                {
                    // A link stays a link, as node_modules/.bin has them, rather than a second copy.
                    try
                    {
                        if (entry is DirectoryInfo) Directory.CreateSymbolicLink(target, entry.LinkTarget);
                        else File.CreateSymbolicLink(target, entry.LinkTarget);
                        continue;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Where links can't be made (Windows without the privilege), what it points at is copied.
                    }
                }

                if (entry is DirectoryInfo folder) Copy(folder, target);
                else if (File.Exists(entry.FullName)) File.Copy(entry.FullName, target);
            }
        }

        /// <summary>
        /// How the package folder differs now from the record and what the build added; empty when
        /// it doesn't. Each is a path and what happened to it.
        /// </summary>
        public IReadOnlyList<string> Changes() => Differences(Read(directory));

        /// <summary>How the files in <paramref name="zipPath"/> differ from the record and what the build added.</summary>
        public IReadOnlyList<string> ChangesIn(string zipPath)
        {
            var actual = new Dictionary<string, string>(StringComparer.Ordinal);
            using var archive = ZipFile.OpenRead(zipPath);
            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue;
                using var stream = entry.Open();
                actual[entry.FullName.Replace('\\', '/')] = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            }
            return Differences(actual);
        }

        List<string> Differences(Dictionary<string, string> actual)
        {
            var differences = new List<string>();
            foreach (var (path, digest) in expected.OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                if (!actual.TryGetValue(path, out var found)) differences.Add($"{path} (removed)");
                else if (!string.Equals(found, digest, StringComparison.Ordinal)) differences.Add($"{path} (changed)");
            }
            foreach (var path in actual.Keys.Where(k => !expected.ContainsKey(k)).OrderBy(k => k, StringComparer.Ordinal))
                differences.Add($"{path} (added)");
            return differences;
        }

        /// <summary>
        /// Adds a problem to <paramref name="result"/> when the folder changed since the record,
        /// and says whether it did.
        /// </summary>
        public bool Changed(BuildResult result) => Report(Changes(), result,
            "the package folder changed while the adapter was describing itself");

        /// <summary>
        /// Checks the finished zip. One that differs is deleted and reported as a problem; returns
        /// whether the zip is the package that was built.
        /// </summary>
        public bool Sealed(string zipPath, BuildResult result)
        {
            if (!Report(ChangesIn(zipPath), result, "the package is not what was built")) return true;
            try { File.Delete(zipPath); } catch { /* reported either way */ }
            return false;
        }

        static bool Report(IReadOnlyList<string> differences, BuildResult result, string what)
        {
            if (differences.Count == 0) return false;
            var shown = string.Join(", ", differences.Take(5));
            if (differences.Count > 5) shown += $" and {differences.Count - 5} more";
            result.Problems.Add($"{what}: {shown}. A build only packages what it built; nothing was packaged");
            return true;
        }
    }

    /// <summary>
    /// The source a package will carry, copied aside before anything is built or run, so what is
    /// carried and hashed is what was collected and scanned, whatever the build does to the project
    /// folder in between.
    /// </summary>
    public sealed class FrozenSource : IDisposable
    {
        readonly string staging;

        /// <summary>Each source file, relative path to its frozen copy; null when no source was collected.</summary>
        public Dictionary<string, string> Files { get; }

        FrozenSource(string staging, Dictionary<string, string> files)
        {
            this.staging = staging;
            Files = files;
        }

        public static FrozenSource Of(Dictionary<string, string> source)
        {
            if (source == null) return new FrozenSource(null, null);

            var staging = Path.Combine(Path.GetTempPath(), "swsl-source-" + Guid.NewGuid().ToString("N"));
            var files = new Dictionary<string, string>(source.Comparer);
            foreach (var (relative, absolute) in source)
            {
                var copy = Path.Combine(staging, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(absolute, copy);
                files[relative] = copy;
            }
            return new FrozenSource(staging, files);
        }

        public void Dispose()
        {
            try { if (staging != null && Directory.Exists(staging)) Directory.Delete(staging, true); } catch { /* a temp folder */ }
        }
    }
}
