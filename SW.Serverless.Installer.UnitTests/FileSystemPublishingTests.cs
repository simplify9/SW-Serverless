using System.IO.Compression;
using System.Security.Cryptography;
using SW.CloudFiles.FileSystem;
using SW.PrimitiveTypes;
using SW.Serverless.Tooling;

namespace SW.Serverless.Installer.UnitTests;

/// <summary>
/// <c>-p filesystem</c>: publishing into the folder a server reads with the production filesystem
/// provider (Bitween's StorageProvider=FileSystem, say). Each test reads what the CLI wrote back
/// through that provider's own <see cref="CloudFilesService"/>, as such a server does, so the layout
/// and metadata are the server's view of them rather than the CLI's.
/// </summary>
[TestClass]
public class FileSystemPublishingTests
{
    const string Sample = "SW.Serverless.Samples.Classic";
    const string Bucket = "adapters-fs";

    string root = null!;

    [TestInitialize]
    public void Init()
    {
        root = Path.Combine(Path.GetTempPath(), "swsl-installer-fs", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(root, true); } catch { }
    }

    string Store => Path.Combine(root, "store");

    static async Task<(int Exit, string Output)> Cli(params string[] args)
    {
        var original = Console.Out;
        using var output = new StringWriter();
        Console.SetOut(output);
        try
        {
            return (await Program.RunAsync(args, _ => null), output.ToString());
        }
        finally
        {
            Console.SetOut(original);
        }
    }

    /// <summary>A package zip of the real Classic sample's build output, as sw-serverless build leaves one.</summary>
    string SamplePackage(string id, string version)
    {
        var folder = Path.Combine(root, "package-" + Guid.NewGuid().ToString("N"));
        var source = CatalogPublishingTests.BuildOutput(Sample);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var to = Path.Combine(folder, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(file, to);
        }
        File.WriteAllText(Path.Combine(folder, "adapter.json"),
            $$"""{ "id": "{{id}}", "version": "{{version}}", "entry": "{{Sample}}.dll" }""");

        var zip = Path.Combine(root, $"{id}-{version}-{Guid.NewGuid():N}.zip");
        ZipFile.CreateFromDirectory(folder, zip);
        return zip;
    }

    /// <summary>The store as a server configured with this RootPath and BucketName reads it.</summary>
    CloudFilesService ServerView() =>
        new(new FileSystemCloudFilesOptions { RootPath = Store, BucketName = Bucket, DisableAutoLifecycle = true });

    static async Task<byte[]> ReadAll(ICloudFilesService files, string key)
    {
        await using var stream = await files.OpenReadAsync(key);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);
        return buffer.ToArray();
    }

    [TestMethod]
    public async Task Publish_writes_what_a_filesystem_server_reads_with_Hash_and_EntryAssembly()
    {
        var (exit, output) = await Cli("publish", SamplePackage("fs.classic", "1.0.0"), "-p", "filesystem", "-u", Store, "-b", Bucket);
        Assert.AreEqual(Program.Success, exit, output);
        StringAssert.Contains(output, "Published fs.classic 1.0.0");

        // Under {RootPath}/{BucketName}, in the provider's entry-file layout.
        Assert.IsTrue(File.Exists(Path.Combine(Store, Bucket, "adapters", "fs.classic~")), "the current package's entry");

        var server = ServerView();
        foreach (var key in new[] { "adapters/fs.classic", "adapters-versions/fs.classic/1.0.0" })
        {
            var metadata = await server.GetMetadataAsync(key);
            var content = await ReadAll(server, key);

            // What a host's AdapterInstaller requires: the entry file, and a Hash to name the unpacked
            // folder after. Like S3's ETag, the provider's Hash is its own MD5 of the content.
            Assert.AreEqual($"{Sample}.dll", metadata["EntryAssembly"], key);
            Assert.IsFalse(string.IsNullOrWhiteSpace(metadata["Hash"]), key);
            Assert.AreEqual(Convert.ToHexStringLower(MD5.HashData(content)), metadata["Hash"], key);
            Assert.AreEqual(Convert.ToHexStringLower(SHA256.HashData(content)), metadata["Sha256"], key);
            Assert.AreEqual("1.0.0", metadata["Version"], key);

            using var zip = new ZipArchive(new MemoryStream(content));
            Assert.IsNotNull(zip.GetEntry($"{Sample}.dll"), $"{key} holds the adapter");
        }

        // The catalog too, so the server lists it with its versions and settings.
        var entry = await new AdapterRepository(server, _ => { }).LoadEntryAsync("fs.classic");
        Assert.AreEqual("1.0.0", entry.Current);

        // Published again: a second version beside the first, and the current package replaced.
        var again = await Cli("publish", SamplePackage("fs.classic", "1.0.0"), "-v", "minor", "-p", "filesystem", "-u", Store, "-b", Bucket);
        Assert.AreEqual(Program.Success, again.Exit, again.Output);
        Assert.AreEqual("1.1.0", (await server.GetMetadataAsync("adapters/fs.classic"))["Version"]);
        CollectionAssert.AreEqual(
            new[] { "adapters-versions/fs.classic/1.0.0", "adapters-versions/fs.classic/1.1.0" },
            (await server.ListAsync("adapters-versions/")).Select(f => f.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray());
    }

    [TestMethod]
    public async Task Without_a_bucket_keys_go_straight_under_the_root()
    {
        var (exit, output) = await Cli("publish", SamplePackage("fs.nobucket", "2.0.0"), "-p", "filesystem", "-u", Store);
        Assert.AreEqual(Program.Success, exit, output);

        var server = new CloudFilesService(new FileSystemCloudFilesOptions { RootPath = Store });
        Assert.AreEqual($"{Sample}.dll", (await server.GetMetadataAsync("adapters/fs.nobucket"))["EntryAssembly"]);
    }

    [TestMethod]
    public async Task The_CLI_s_store_expires_nothing()
    {
        var files = CloudFilesFactory.Create(new ServerlessUploadOptions { Provider = "filesystem", ServiceUrl = Store, BucketName = Bucket });

        Assert.IsInstanceOfType<CloudFilesService>(files);
        var lifecycle = await ((ICloudFilesLifecycle)files).GetLifecycleAsync();
        Assert.AreEqual(0, lifecycle.Rules.Count(), "DisableAutoLifecycle: the server, not the CLI, decides what expires");
    }

    [TestMethod]
    public async Task A_missing_or_relative_folder_or_a_bad_bucket_is_a_clear_error()
    {
        var missing = await Cli("publish", SamplePackage("fs.bad", "1.0.0"), "-p", "filesystem");
        Assert.AreEqual(Program.Failure, missing.Exit);
        StringAssert.Contains(missing.Output, "needs the folder to publish to");

        var relative = await Cli("publish", SamplePackage("fs.bad", "1.0.0"), "-p", "filesystem", "-u", "store");
        Assert.AreEqual(Program.Failure, relative.Exit);
        StringAssert.Contains(relative.Output, "is relative");

        var bucket = await Cli("publish", SamplePackage("fs.bad", "1.0.0"), "-p", "filesystem", "-u", Store, "-b", "a/b");
        Assert.AreEqual(Program.Failure, bucket.Exit);
        StringAssert.Contains(bucket.Output, "BucketName 'a/b'");
        Assert.IsFalse(bucket.Output.Contains("   at "), "a message, not a stack trace");
    }
}
