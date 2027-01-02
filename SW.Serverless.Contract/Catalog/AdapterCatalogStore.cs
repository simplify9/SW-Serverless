using SW.PrimitiveTypes;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace SW.Serverless.Contract.Catalog
{
    /// <summary>Reads and writes catalog entries in the same storage as the packages.</summary>
    public class AdapterCatalogStore
    {
        readonly ICloudFilesService files;
        readonly string root;

        /// <param name="root">The adapters root, "adapters" unless a host configured another.</param>
        public AdapterCatalogStore(ICloudFilesService files, string root = "adapters")
        {
            this.files = files ?? throw new ArgumentNullException(nameof(files));
            this.root = string.IsNullOrWhiteSpace(root) ? "adapters" : root.TrimEnd('/');
        }

        public string Root => root;

        /// <summary>The adapter's entry, or null when it has none — every adapter published before the catalog.</summary>
        public async Task<AdapterCatalogEntry> GetAsync(string adapterId)
        {
            var key = AdapterCatalogPaths.Catalog(root, adapterId);

            string json;
            try
            {
                using var stream = await files.OpenReadAsync(key);
                using var reader = new StreamReader(stream);
                json = await reader.ReadToEndAsync();
            }
            catch
            {
                // Listed only now, to tell an adapter without an entry from an entry that couldn't be
                // read: what a missing key throws differs by storage provider, and a listing answers
                // the same way on all of them. Listing first would cost every read a search of the
                // bucket, which takes seconds on a large one.
                var exists = (await files.ListAsync(key)).Any(f => string.Equals(f.Key, key, StringComparison.Ordinal));
                if (!exists) return null;
                throw;
            }

            return AdapterCatalogEntry.Parse(json);
        }

        /// <summary>Every adapter with a catalog entry. An entry that cannot be read is skipped, not fatal.</summary>
        public async Task<IReadOnlyList<AdapterCatalogEntry>> ListAsync()
        {
            var entries = new List<AdapterCatalogEntry>();
            foreach (var file in await files.ListAsync(AdapterCatalogPaths.CatalogRoot(root)))
            {
                if (!file.Key.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    using var stream = await files.OpenReadAsync(file.Key);
                    using var reader = new StreamReader(stream);
                    entries.Add(AdapterCatalogEntry.Parse(await reader.ReadToEndAsync()));
                }
                catch
                {
                    // One damaged entry must not empty the whole catalog.
                }
            }
            return entries;
        }

        public async Task SaveAsync(AdapterCatalogEntry entry)
        {
            if (string.IsNullOrWhiteSpace(entry?.Id)) throw new ArgumentException("A catalog entry needs an id.", nameof(entry));
            entry.UpdatedOn = DateTimeOffset.UtcNow;
            await files.WriteTextAsync(entry.ToJson(), new WriteFileSettings
            {
                Key = AdapterCatalogPaths.Catalog(root, entry.Id),
                ContentType = "application/json"
            });
        }
    }
}
