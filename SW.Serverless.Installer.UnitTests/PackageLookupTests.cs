using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SW.PrimitiveTypes;
using SW.Serverless.Contract.Catalog;

namespace SW.Serverless.Installer.UnitTests;

/// <summary>
/// How a host finds a package in storage: it asks for the object by its key, and lists — which takes
/// seconds on a large bucket — only when that fails, to tell a missing object from a failed read.
/// Run against every way a provider answers a missing key.
/// </summary>
[TestClass]
public class PackageLookupTests
{
    /// <summary>What the providers do when asked for a key that isn't there.</summary>
    public enum Missing
    {
        /// <summary>The filesystem provider.</summary>
        ThrowsFileNotFound,

        /// <summary>The network providers, each with its own SDK's exception type.</summary>
        ThrowsItsOwnException,

        /// <summary>The local-tests provider, for metadata.</summary>
        AnswersEmptyMetadata
    }

    sealed class StoreException(string message) : Exception(message);

    /// <summary>Records every request, in order, and can fail the reads of one key.</summary>
    sealed class RecordingStore(ObjectStore inner, Missing missing) : ICloudFilesService
    {
        public List<string> Requests { get; } = new();
        public string? Unreadable { get; set; }

        public int Listings => Requests.Count(r => r.StartsWith("list ", StringComparison.Ordinal));

        void Answer(string key)
        {
            if (key == Unreadable) throw new TimeoutException($"reading {key}");
            if (missing == Missing.ThrowsItsOwnException && !inner.Keys.Contains(key))
                throw new StoreException($"404 {key}");
        }

        public Task<IEnumerable<CloudFileInfo>> ListAsync(string prefix)
        {
            Requests.Add($"list {prefix}");
            return inner.ListAsync(prefix);
        }

        public Task<IReadOnlyDictionary<string, string>> GetMetadataAsync(string key)
        {
            Requests.Add($"metadata {key}");
            Answer(key);
            return missing == Missing.AnswersEmptyMetadata && !inner.Keys.Contains(key)
                ? Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>())
                : inner.GetMetadataAsync(key);
        }

        public Task<Stream> OpenReadAsync(string key)
        {
            Requests.Add($"open {key}");
            Answer(key);
            return inner.OpenReadAsync(key);
        }

        public Task<RemoteBlob> WriteAsync(Stream inputStream, WriteFileSettings settings) => inner.WriteAsync(inputStream, settings);
        public Task<RemoteBlob> WriteTextAsync(string text, WriteFileSettings settings) => inner.WriteTextAsync(text, settings);
        public Task<bool> DeleteAsync(string key) => inner.DeleteAsync(key);
        public string GetUrl(string key) => inner.GetUrl(key);
        public string GetSignedUrl(string key, TimeSpan expiry) => inner.GetSignedUrl(key, expiry);
        public WriteWrapper OpenWrite(WriteFileSettings settings) => inner.OpenWrite(settings);
    }

    const string Current = "adapters/acme.x";
    const string Version = "adapters-versions/acme.x/1.0.0";
    const string OlderLayout = "adapters/acme.x/1.0.0";
    const string Catalog = "adapters-catalog/acme.x.json";

    static async Task<RecordingStore> StoreWith(Missing missing, params string[] packages)
    {
        var store = new ObjectStore();
        foreach (var key in packages)
            await store.WriteAsync(new MemoryStream(Encoding.UTF8.GetBytes(key)), new WriteFileSettings
            {
                Key = key,
                Metadata = new Dictionary<string, string> { ["EntryAssembly"] = "Adapter.dll" }
            });
        return new RecordingStore(store, missing);
    }

    static Task<InstalledAdapter> Find(ICloudFilesService store, string adapterRef) =>
        new AdapterInstaller(new ServerlessOptions { AdapterRemotePath = "adapters" },
            new MemoryCache(new MemoryCacheOptions()), store).GetMetadataAsync(adapterRef);

    [DataTestMethod]
    [DataRow(Missing.ThrowsFileNotFound)]
    [DataRow(Missing.ThrowsItsOwnException)]
    [DataRow(Missing.AnswersEmptyMetadata)]
    public async Task A_pinned_version_is_found_in_one_request_without_a_listing(Missing missing)
    {
        // The older layout has the same version too: the one under the versions prefix wins.
        var store = await StoreWith(missing, Current, Version, OlderLayout);

        Assert.AreEqual(Version, (await Find(store, "acme.x/1.0.0")).RemoteKey);
        CollectionAssert.AreEqual(new[] { $"metadata {Version}" }, store.Requests);
    }

    [DataTestMethod]
    [DataRow(Missing.ThrowsFileNotFound)]
    [DataRow(Missing.ThrowsItsOwnException)]
    [DataRow(Missing.AnswersEmptyMetadata)]
    public async Task The_current_package_is_found_in_one_request_without_a_listing(Missing missing)
    {
        var store = await StoreWith(missing, Current, Version);

        Assert.AreEqual(Current, (await Find(store, "acme.x")).RemoteKey);
        CollectionAssert.AreEqual(new[] { $"metadata {Current}" }, store.Requests);
    }

    [DataTestMethod]
    [DataRow(Missing.ThrowsFileNotFound)]
    [DataRow(Missing.ThrowsItsOwnException)]
    [DataRow(Missing.AnswersEmptyMetadata)]
    public async Task A_version_an_older_installer_published_is_found_beside_the_current_package(Missing missing)
    {
        // 1.0.0-rc.1 shares the missing key's prefix, so a listing of it isn't empty.
        var store = await StoreWith(missing, Current, OlderLayout, Version + "-rc.1");

        Assert.AreEqual(OlderLayout, (await Find(store, "acme.x/1.0.0")).RemoteKey);
        Assert.AreEqual(1, store.Listings, string.Join("; ", store.Requests));
    }

    [DataTestMethod]
    [DataRow(Missing.ThrowsFileNotFound)]
    [DataRow(Missing.ThrowsItsOwnException)]
    [DataRow(Missing.AnswersEmptyMetadata)]
    public async Task An_adapter_without_a_current_package_is_found_through_its_catalog_entry(Missing missing)
    {
        var store = await StoreWith(missing, Version);
        await new AdapterCatalogStore(store).SaveAsync(new AdapterCatalogEntry { Id = "acme.x", Current = "1.0.0" });

        Assert.AreEqual(Version, (await Find(store, "acme.x")).RemoteKey);
        CollectionAssert.AreEqual(
            new[] { $"metadata {Current}", $"list {Current}", $"open {Catalog}", $"metadata {Version}" }, store.Requests);
    }

    [DataTestMethod]
    [DataRow("acme.x")]
    [DataRow("acme.x/1.0.0")]
    public async Task A_missing_adapter_fails_with_the_stores_own_error(string adapterRef)
    {
        var files = await StoreWith(Missing.ThrowsFileNotFound);
        await Assert.ThrowsExceptionAsync<FileNotFoundException>(() => Find(files, adapterRef));

        var network = await StoreWith(Missing.ThrowsItsOwnException);
        await Assert.ThrowsExceptionAsync<StoreException>(() => Find(network, adapterRef));

        var localTests = await StoreWith(Missing.AnswersEmptyMetadata);
        var refused = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => Find(localTests, adapterRef));
        StringAssert.Contains(refused.Message, "EntryAssembly");
    }

    [DataTestMethod]
    [DataRow("acme.x", Current)]
    [DataRow("acme.x/1.0.0", Version)]
    public async Task A_package_that_could_not_be_read_is_an_error_and_no_other_package_runs_in_its_place(
        string adapterRef, string unreadable)
    {
        var store = await StoreWith(Missing.ThrowsItsOwnException, Current, Version, OlderLayout);
        await new AdapterCatalogStore(store).SaveAsync(new AdapterCatalogEntry { Id = "acme.x", Current = "1.0.0" });
        store.Unreadable = unreadable;

        await Assert.ThrowsExceptionAsync<TimeoutException>(() => Find(store, adapterRef));
    }

    [DataTestMethod]
    [DataRow(Missing.ThrowsFileNotFound)]
    [DataRow(Missing.ThrowsItsOwnException)]
    public async Task A_catalog_entry_is_opened_without_a_listing_and_null_only_when_there_is_none(Missing missing)
    {
        var store = await StoreWith(missing);
        var catalog = new AdapterCatalogStore(store);

        Assert.IsNull(await catalog.GetAsync("acme.x"));

        await catalog.SaveAsync(new AdapterCatalogEntry { Id = "acme.x", Current = "1.0.0" });
        store.Requests.Clear();
        Assert.AreEqual("1.0.0", (await catalog.GetAsync("acme.x")).Current);
        CollectionAssert.AreEqual(new[] { $"open {Catalog}" }, store.Requests);

        store.Unreadable = Catalog;
        await Assert.ThrowsExceptionAsync<TimeoutException>(() => catalog.GetAsync("acme.x"),
            "an entry that is there but couldn't be read is not an adapter without one");
    }
}
