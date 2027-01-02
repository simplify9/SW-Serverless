using SW.Serverless.Runtimes;
using Microsoft.Extensions.Caching.Memory;
using SW.PrimitiveTypes;
using SW.Serverless.Contract.Catalog;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SW.Serverless
{
    /// <summary>
    /// Resolves an adapter id to a local entry assembly, downloading and extracting it from cloud
    /// storage on first use. Shared by the classic per-invocation path and the resident one, so
    /// "install an adapter at runtime" means the same thing for both.
    /// </summary>
    public class AdapterInstaller
    {
        public const string NamingPrefix = "serverless.adapters";

        static readonly SemaphoreSlim extractionGate = new(1, 1);

        readonly ServerlessOptions options;
        readonly IMemoryCache memoryCache;
        readonly ICloudFilesService cloudFilesService;
        readonly AdapterRuntimes runtimes;

        public AdapterInstaller(ServerlessOptions options, IMemoryCache memoryCache,
            ICloudFilesService cloudFilesService, AdapterRuntimes runtimes = null)
        {
            this.options = options;
            this.memoryCache = memoryCache;
            this.cloudFilesService = cloudFilesService;
            this.runtimes = runtimes ?? new AdapterRuntimes(null);
        }

        /// <summary>
        /// The most an adapter package may unpack to. A guard against a zip bomb filling the node's
        /// disk, set well above any real adapter (the largest seen are a few hundred MB).
        /// </summary>
        public static long MaxExtractedBytes { get; set; } = 4L * 1024 * 1024 * 1024;

        /// <summary>The file in each extraction that names the adapter it belongs to.</summary>
        internal const string OwnerMarker = ".swsl-adapter";

        public async Task<InstalledAdapter> InstallAsync(string adapterId)
        {
            var metadata = await GetMetadataAsync(adapterId);
            var directory = metadata.Directory;

            await extractionGate.WaitAsync();
            try
            {
                if (!Directory.Exists(directory))
                    await ExtractAsync(adapterId, metadata.RemoteKey, directory, metadata.Sha256);
            }
            finally
            {
                extractionGate.Release();
            }

            PruneSupersededVersions(adapterId, directory);

            await ApplyManifestAsync(metadata);
            return metadata;
        }

        /// <summary>
        /// Reads the package's own <see cref="AdapterManifest"/>, when it has one. Where the manifest
        /// and the storage metadata disagree about what to start, the manifest wins: it travels inside
        /// the package, while metadata can be changed without touching it. A package without a
        /// manifest — every package published before them — is left exactly as its metadata says.
        /// </summary>
        async Task ApplyManifestAsync(InstalledAdapter installed)
        {
            if (installed.Manifest != null || string.IsNullOrEmpty(installed.Directory)) return;

            var path = Path.Combine(installed.Directory, AdapterManifest.FileName);
            if (!File.Exists(path)) return;

            AdapterManifest manifest;
            try
            {
                manifest = AdapterManifest.Parse(File.ReadAllText(path));
            }
            catch (Exception ex)
            {
                throw new InvalidDataException(
                    $"Adapter '{installed.AdapterId}' has an {AdapterManifest.FileName} that cannot be read: {ex.Message}", ex);
            }

            // Everything that would stop it running is refused now, saying why, rather than found
            // out by a process that fails to start, or starts on the wrong runtime.
            var runtimeName = string.IsNullOrWhiteSpace(manifest.Runtime) ? AdapterManifest.DotnetRuntime : manifest.Runtime;
            if (runtimes.Find(runtimeName) == null)
                throw new NotSupportedException(
                    $"Adapter '{installed.AdapterId}' needs the '{runtimeName}' runtime, which this host does not have.");
            if (runtimes.UnsupportedReason(runtimeName) is { } unsupported)
                throw new NotSupportedException($"Adapter '{installed.AdapterId}' cannot run here. {unsupported}.");

            // .NET adapters have always been started without asking whether dotnet is there, and
            // still are: only a version the manifest asks for is checked. Every other runtime is
            // checked before anything is started.
            var isDotnet = string.Equals(runtimeName, AdapterManifest.DotnetRuntime, StringComparison.OrdinalIgnoreCase);
            if (!isDotnet || !string.IsNullOrWhiteSpace(manifest.RuntimeVersion))
            {
                var status = await runtimes.StatusAsync(runtimeName);
                if (!status.Available)
                    throw new NotSupportedException(
                        $"Adapter '{installed.AdapterId}' needs the '{runtimeName}' runtime, which this host does not have: {status.Reason}.");
                if (!RuntimeVersionRange.Satisfies(manifest.RuntimeVersion, status.Version))
                    throw new NotSupportedException(
                        $"Adapter '{installed.AdapterId}' needs {runtimeName} {manifest.RuntimeVersion}; this host has {status.Version}.");
            }

            var platform = AdapterRuntimes.CurrentPlatform;
            if (manifest.Platforms is { Count: > 0 } platforms &&
                !platforms.Contains(platform, StringComparer.OrdinalIgnoreCase))
                throw new NotSupportedException(
                    $"Adapter '{installed.AdapterId}' is built for {string.Join(", ", platforms)}; this host is {platform}.");

            if (!HostInfo.Satisfies(manifest.Compatibility?.MinHostVersion))
                throw new InvalidOperationException(
                    $"Adapter '{installed.AdapterId}' needs SW.Serverless {manifest.Compatibility.MinHostVersion} or later; this host is {HostInfo.Version}.");

            var entry = manifest.EntryFor(platform);
            if (!string.IsNullOrWhiteSpace(entry))
            {
                installed.LocalPath = ContainedPath(installed.Directory, entry.Replace("\\", "/"))
                                      ?? throw new InvalidOperationException(
                                          $"Adapter '{installed.AdapterId}' declares an entry outside its package: '{entry}'.");
                installed.EntryAssembly = entry;
            }

            // A zip doesn't reliably carry the execute bit, and an exec adapter's entry is the
            // program itself.
            if (string.Equals(runtimeName, AdapterManifest.ExecRuntime, StringComparison.OrdinalIgnoreCase) &&
                !OperatingSystem.IsWindows() && File.Exists(installed.LocalPath))
                File.SetUnixFileMode(installed.LocalPath, File.GetUnixFileMode(installed.LocalPath) |
                                                          UnixFileMode.UserExecute | UnixFileMode.GroupExecute);

            installed.Manifest = manifest;
        }

        /// <summary>
        /// Downloads and unpacks into a temporary sibling directory, then renames it into place. An
        /// extraction directory therefore only ever exists complete: a host killed half-way leaves a
        /// temporary directory behind rather than a half-filled one that "exists, so installed" would
        /// trust forever, and a second host process sharing the path sees either nothing or all of it.
        /// </summary>
        /// <param name="expectedSha256">
        /// The digest the package's metadata records, or null for a package published without one.
        /// What was downloaded is unpacked only if it is that package.
        /// </param>
        async Task ExtractAsync(string adapterId, string remoteKey, string directory, string expectedSha256 = null)
        {
            // ZipArchive needs a SEEKABLE stream to read the central directory. The
            // cloud-storage read stream is not seekable, so handing it directly to
            // ZipArchive silently makes .NET buffer the entire archive into one
            // in-memory MemoryStream first - for a large adapter (DevExpress-sized,
            // several hundred MB uncompressed) that one-time spike is big enough to
            // OOM the whole host process on a memory-constrained container, well
            // before the child adapter process itself even starts. Downloading to a
            // temp FILE first keeps memory use to one bounded copy-buffer regardless
            // of archive size, and a FileStream is seekable so ZipArchive reads
            // straight off disk.
            var tempZipPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.zip");
            var staging = $"{directory}.extracting-{Guid.NewGuid():N}";
            try
            {
                using (var remoteStream = await cloudFilesService.OpenReadAsync(remoteKey))
                using (var tempFileStream = new FileStream(tempZipPath, FileMode.Create,
                           FileAccess.Write, FileShare.None))
                {
                    await remoteStream.CopyToAsync(tempFileStream);
                }

                // Before a single entry is read. The metadata was read a moment ago and the bytes
                // now: they are two objects' worth of trust, and only the digest ties the package
                // that was described, checked and approved to the one about to be unpacked and run.
                if (expectedSha256 != null)
                {
                    string actual;
                    using (var downloaded = File.OpenRead(tempZipPath))
                        actual = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(downloaded));
                    if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException(
                            $"Adapter '{adapterId}' package at '{remoteKey}' is not the one its metadata describes: " +
                            $"Sha256 {Short(expectedSha256)} is recorded, {Short(actual)} was downloaded. Nothing was installed.");
                }

                Directory.CreateDirectory(staging);
                using (var archiveStream = new FileStream(tempZipPath, FileMode.Open,
                           FileAccess.Read, FileShare.Read))
                using (var archive = new ZipArchive(archiveStream, ZipArchiveMode.Read))
                {
                    var sourcePrefix = SourcePrefixOf(archive);
                    long total = 0;
                    foreach (var entry in archive.Entries)
                    {
                        if (string.IsNullOrEmpty(entry.Name)) continue;

                        // The source a package carries is for reading and rebuilding, never for
                        // running: left in storage rather than unpacked onto every host.
                        if (sourcePrefix != null &&
                            entry.FullName.Replace("\\", "/").StartsWith(sourcePrefix, StringComparison.Ordinal))
                            continue;

                        // An entry's name is the package author's to choose, and "../../app/x.dll"
                        // would otherwise be written over the host's own files before any adapter
                        // code ran. Every entry must land inside the extraction directory.
                        var path = ContainedPath(staging, entry.FullName.Replace("\\", "/"))
                                   ?? throw new InvalidDataException(
                                       $"Adapter '{adapterId}' package has an entry outside its directory: '{entry.FullName}'.");

                        total += entry.Length;
                        if (total > MaxExtractedBytes)
                            throw new InvalidDataException(
                                $"Adapter '{adapterId}' package unpacks to more than {MaxExtractedBytes} bytes.");

                        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                        entry.ExtractToFile(path, overwrite: true);
                    }
                }

                await File.WriteAllTextAsync(Path.Combine(staging, OwnerMarker), adapterId.ToLowerInvariant());

                try
                {
                    Directory.Move(staging, directory);
                }
                catch (IOException) when (Directory.Exists(directory))
                {
                    // Another host process sharing the path finished the same version first.
                    Directory.Delete(staging, true);
                }
            }
            catch
            {
                try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { /* best effort */ }
                throw;
            }
            finally
            {
                try { File.Delete(tempZipPath); } catch { /* best-effort cleanup */ }
            }
        }

        /// <summary>
        /// The folder a package's manifest says holds its source, as a "folder/" prefix, or null
        /// when the manifest declares none. Only a declared source folder is skipped: a package
        /// from before manifests had source may well have a folder called "source" it needs to run.
        /// </summary>
        static string SourcePrefixOf(ZipArchive archive)
        {
            var manifestEntry = archive.GetEntry(AdapterManifest.FileName);
            if (manifestEntry == null) return null;
            try
            {
                using var reader = new StreamReader(manifestEntry.Open());
                var source = AdapterManifest.Parse(reader.ReadToEnd()).Source;
                if (source == null || !AdapterManifest.IsPackagePath(source.Path ?? "")) return null;
                return source.Path.Replace("\\", "/").TrimEnd('/') + "/";
            }
            catch (System.Text.Json.JsonException)
            {
                // A manifest that can't be read is reported, with its reason, once the package is
                // unpacked; here it only means there's no source folder to leave out.
                return null;
            }
        }

        /// <summary>
        /// <paramref name="relative"/> under <paramref name="root"/>, or null when it would resolve
        /// outside it — an absolute path, or one climbing out with "..".
        /// </summary>
        internal static string ContainedPath(string root, string relative)
        {
            if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative)) return null;
            var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(Path.Combine(fullRoot, relative));
            return full.StartsWith(fullRoot, StringComparison.Ordinal) ? full : null;
        }

        static string Short(string digest) => digest.Length > 12 ? digest[..12].ToLowerInvariant() + "…" : digest;

        /// <summary>Whether <paramref name="value"/> is a SHA-256 digest written as 64 hex digits.</summary>
        internal static bool IsSha256(string value) =>
            value is { Length: 64 } && System.Linq.Enumerable.All(value, char.IsAsciiHexDigit);

        /// <summary>
        /// The extraction directory's name for a package <paramref name="hash"/>. The hash comes from
        /// storage metadata — an ETag, usually — and is used as a path segment, so anything beyond
        /// letters, digits, '.', '_' and '-' (quotes in an ETag, or a crafted "../..") is replaced
        /// by a digest of it: the same hash still always maps to the same directory.
        /// </summary>
        internal static string DirectoryNameOf(string hash)
        {
            var plain = hash.Length <= 128 && hash.Trim('.').Length > 0 &&
                        System.Linq.Enumerable.All(hash, c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');
            if (plain) return hash;
            return "h" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(hash)))[..32].ToLowerInvariant();
        }

        /// <summary>
        /// Removes older extractions of the same adapter. Without this, every published version
        /// stays on disk for the life of the pod — a few MB each, forever, and worse once pods are
        /// long-lived because adapters are resident.
        /// </summary>
        /// <remarks>
        /// Only directories stamped with this adapter's id are candidates — matching by entry
        /// assembly name let two adapters both built as "Adapter.dll" delete each other — and a
        /// directory a running adapter was started from is kept: on Linux the delete succeeds under
        /// a live process, which then fails the next time it loads an assembly, and a restart of it
        /// finds nothing to start.
        /// </remarks>
        void PruneSupersededVersions(string adapterId, string keepDirectory)
        {
            try
            {
                var root = new DirectoryInfo(options.AdapterLocalPath);
                if (!root.Exists) return;

                foreach (var directory in root.GetDirectories())
                {
                    if (string.Equals(directory.FullName.TrimEnd(Path.DirectorySeparatorChar),
                            keepDirectory.TrimEnd(Path.DirectorySeparatorChar), StringComparison.Ordinal)) continue;

                    if (directory.Name.Contains(".extracting-", StringComparison.Ordinal)) continue;
                    var marker = Path.Combine(directory.FullName, OwnerMarker);
                    if (!File.Exists(marker)) continue;
                    if (!string.Equals(File.ReadAllText(marker).Trim(), adapterId, StringComparison.OrdinalIgnoreCase)) continue;
                    if (AdapterDirectoryLeases.InUse(directory.FullName)) continue;

                    try { directory.Delete(recursive: true); }
                    catch { /* still in use by a running adapter; the next install retries */ }
                }
            }
            catch { /* pruning is housekeeping and must never fail an install */ }
        }

        /// <summary>
        /// Where <paramref name="adapterRef"/>'s package is stored, and the metadata stored with it.
        /// A plain id is the current package, as it always was. A pinned ref, <c>{id}/{version}</c>,
        /// is the version under the versions prefix, or — for a version an older installer
        /// published — beside the current package, where that installer put it.
        /// </summary>
        async Task<(string Key, Dictionary<string, string> Metadata)> LocateAsync(string adapterRef)
        {
            var root = options.AdapterRemotePath;
            var (adapterId, version) = AdapterCatalogPaths.Split(adapterRef);

            var key = version == null
                ? AdapterCatalogPaths.Current(root, adapterRef)
                : AdapterCatalogPaths.Version(root, adapterId, version);
            if (await TryReadMetadataAsync(key) is { } found) return (key, found);

            if (version != null)
                key = AdapterCatalogPaths.LegacyVersion(root, adapterId, version);
            // An adapter in a runtime older hosts can't run has no adapters/{id} — it is kept
            // out of their sight on purpose — so its current version is the catalog's.
            else if ((await new AdapterCatalogStore(cloudFilesService, root).GetAsync(adapterRef))?.Current is { } current)
                key = AdapterCatalogPaths.Version(root, adapterRef, current);

            // The last place it can be: missing here too, the store's own error says so.
            return (key, IgnoringCase(await cloudFilesService.GetMetadataAsync(key)));
        }

        /// <summary>The metadata stored with the package at <paramref name="key"/>, or null when there is no package there.</summary>
        /// <remarks>
        /// Asked for first, and looked for in a listing only when that fails: a store finds one object
        /// by its key at once, while a listing of a large bucket can take seconds, even for one exact
        /// key. The listing is still what tells a missing package from a failed read, because what a
        /// missing key throws differs by storage provider. A read that failed for any other reason is
        /// thrown, never taken for a missing package, which would run another one in its place.
        /// </remarks>
        async Task<Dictionary<string, string>> TryReadMetadataAsync(string key)
        {
            Dictionary<string, string> metadata;
            try
            {
                metadata = IgnoringCase(await cloudFilesService.GetMetadataAsync(key));
            }
            catch
            {
                if (!await ExistsAsync(key)) return null;
                throw;
            }

            // A provider may also answer a missing key with empty metadata instead of throwing.
            return metadata.ContainsKey("EntryAssembly") || await ExistsAsync(key) ? metadata : null;
        }

        static Dictionary<string, string> IgnoringCase(IReadOnlyDictionary<string, string> metadata) =>
            new(metadata, StringComparer.OrdinalIgnoreCase);

        async Task<bool> ExistsAsync(string key) =>
            (await cloudFilesService.ListAsync(key)).Any(f => string.Equals(f.Key, key, StringComparison.Ordinal));

        public async Task<InstalledAdapter> GetMetadataAsync(string adapterId)
        {
            if (memoryCache.TryGetValue($"{NamingPrefix}.{adapterId}", out InstalledAdapter cached))
                return cached;

            if (cloudFilesService == null)
                throw new InvalidOperationException(
                    $"Adapter '{adapterId}' must be installed from cloud storage, but no " +
                    "ICloudFilesService is registered. Register one, or start it from a local path.");

            var (remotePath, metadata) = await LocateAsync(adapterId);

            if (!metadata.TryGetValue("EntryAssembly", out var entryAssembly) ||
                string.IsNullOrWhiteSpace(entryAssembly))
                throw new InvalidOperationException(
                    $"Adapter '{adapterId}' metadata at '{remotePath}' is missing 'EntryAssembly'.");

            if (!metadata.TryGetValue("Hash", out var hash) || string.IsNullOrWhiteSpace(hash))
                throw new InvalidOperationException(
                    $"Adapter '{adapterId}' metadata at '{remotePath}' is missing 'Hash'.");

            // The digest of the zip, recorded by the publisher (10.1.0 and later). A package without
            // one is installed as it always was; one that has it is held to it. A value that isn't a
            // digest is refused rather than read as "none": it would otherwise be the way to turn
            // the check off.
            metadata.TryGetValue("Sha256", out var sha256);
            sha256 = string.IsNullOrWhiteSpace(sha256) ? null : sha256.Trim().ToLowerInvariant();
            if (sha256 != null && !IsSha256(sha256))
                throw new InvalidOperationException(
                    $"Adapter '{adapterId}' metadata at '{remotePath}' has a 'Sha256' that is not a SHA-256 digest.");

            var installed = new InstalledAdapter
            {
                AdapterId = adapterId,
                RemoteKey = remotePath,
                EntryAssembly = entryAssembly,
                Hash = hash,
                Sha256 = sha256,
                AdapterValues = metadata
            };
            // Named after the digest where there is one, so the folder is the content it was
            // checked against: 'Hash' is whatever the store or the uploader says, and naming the
            // folder after it let a package claim one that was already unpacked from another.
            installed.Directory = Path.GetFullPath(Path.Combine(options.AdapterLocalPath, DirectoryNameOf(sha256 ?? installed.Hash)));
            installed.LocalPath = ContainedPath(installed.Directory, installed.EntryAssembly.Replace("\\", "/"))
                                  ?? throw new InvalidOperationException(
                                      $"Adapter '{adapterId}' metadata at '{remotePath}' has an 'EntryAssembly' outside its package.");

            // A pinned version never changes once published, so its resolution is kept for the life
            // of the process. Only a plain id's current package can move, and it is read again after
            // AdapterMetadataCacheDuration. A host whose agents are all pinned then makes no storage
            // round trip per adapter every few minutes.
            if (AdapterCatalogPaths.Split(adapterId).Version != null)
                return memoryCache.Set($"{NamingPrefix}.{adapterId}", installed);

            return memoryCache.Set($"{NamingPrefix}.{adapterId}", installed,
                TimeSpan.FromMinutes(options.AdapterMetadataCacheDuration));
        }
    }

    /// <summary>
    /// The extraction directories running adapters were started from, so pruning an older version
    /// never deletes one out from under a live process. Counted, because several instances of one
    /// adapter version share a directory.
    /// </summary>
    public static class AdapterDirectoryLeases
    {
        static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> leases = new(StringComparer.Ordinal);

        static string Normalize(string directory) =>
            Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar);

        /// <summary>Holds <paramref name="directory"/> until the returned handle is disposed.</summary>
        public static IDisposable Hold(string directory)
        {
            if (string.IsNullOrEmpty(directory)) return Released.Instance;
            var key = Normalize(directory);
            leases.AddOrUpdate(key, 1, (_, n) => n + 1);
            return new Lease(key);
        }

        public static bool InUse(string directory) =>
            leases.TryGetValue(Normalize(directory), out var n) && n > 0;

        sealed class Lease(string key) : IDisposable
        {
            int disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) == 1) return;
                var remaining = leases.AddOrUpdate(key, 0, (_, n) => n - 1);
                if (remaining <= 0) leases.TryRemove(new System.Collections.Generic.KeyValuePair<string, int>(key, remaining));
            }
        }

        sealed class Released : IDisposable
        {
            public static readonly Released Instance = new();
            public void Dispose() { }
        }
    }

    public class InstalledAdapter
    {
        public string AdapterId { get; set; }

        /// <summary>The storage key the package was read from.</summary>
        public string RemoteKey { get; set; }
        public string Hash { get; set; }

        /// <summary>The digest of the zip its metadata records, lowercase hex; null for a package published without one.</summary>
        public string Sha256 { get; set; }
        public string EntryAssembly { get; set; }
        public string LocalPath { get; set; }

        /// <summary>The extraction directory the package was unpacked into.</summary>
        public string Directory { get; set; }

        /// <summary>The package's own description, once installed. Null for a package without one.</summary>
        public AdapterManifest Manifest { get; set; }

        /// <summary>The runtime it runs on: the manifest's, or dotnet for a package without one.</summary>
        public string Runtime => string.IsNullOrWhiteSpace(Manifest?.Runtime) ? AdapterManifest.DotnetRuntime : Manifest.Runtime;

        public IDictionary<string, string> AdapterValues { get; set; } = new Dictionary<string, string>();
    }
}
