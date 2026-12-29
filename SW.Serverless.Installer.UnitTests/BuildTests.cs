using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SW.Serverless.Contract.Catalog;
using SW.Serverless.Tooling.Building;
using SW.Serverless.Tooling.Conformance;

namespace SW.Serverless.Installer.UnitTests;

[TestClass]
public class IgnoreRuleTests
{
    [DataTestMethod]
    [DataRow("bin/Debug/net10.0/a.dll", true)]
    [DataRow("src/obj/project.assets.json", true)]
    [DataRow("node_modules/x/index.js", true)]
    [DataRow(".env", true)]
    [DataRow("config/.env.production", true)]
    [DataRow("keys/partner.pem", true)]
    [DataRow("appsettings.Production.json", true)]
    [DataRow("appsettings.json", false)]
    [DataRow("Handler.cs", false)]
    [DataRow("src/binder/Thing.cs", false)]
    public void Built_in_rules(string path, bool ignored) =>
        Assert.AreEqual(ignored, new IgnoreRules(IgnoreRules.BuiltIn).Ignores(path), path);

    [TestMethod]
    public void A_project_s_own_patterns_add_to_them_and_can_bring_a_file_back()
    {
        var rules = new IgnoreRules(IgnoreRules.BuiltIn.Concat(new[] { "fixtures/**/*.zip", "/local.txt", "*.log", "!keep.log", "!keys/public.pem" }));

        Assert.IsTrue(rules.Ignores("fixtures/a/b/big.zip"));
        Assert.IsTrue(rules.Ignores("fixtures/big.zip"));
        Assert.IsTrue(rules.Ignores("local.txt"));
        Assert.IsFalse(rules.Ignores("sub/local.txt"), "a leading slash anchors to the root");
        Assert.IsTrue(rules.Ignores("logs/run.log"));
        Assert.IsFalse(rules.Ignores("keep.log"));
        Assert.IsFalse(rules.Ignores("keys/public.pem"));
    }
}

[TestClass]
public class SecretScannerTests
{
    [DataTestMethod]
    [DataRow("-----BEGIN RSA PRIVATE KEY-----", "a private key")]
    [DataRow("-----BEGIN OPENSSH PRIVATE KEY-----", "a private key")]
    [DataRow("var key = \"AKIAIOSFODNN7EXAMPLE\";", "an AWS access key")]
    [DataRow("\"Db\": \"Server=x;User Id=sa;Password=Sup3rS3cret!;\"", "a password in a connection string")]
    [DataRow("const apiKey = \"9f8e7d6c5b4a3f2e1d0c\";", "a secret assigned in code")]
    [DataRow("client_secret: 'abcdefgh12345678'", "a secret assigned in code")]
    [DataRow("token = ghp_abcdefghijklmnopqrstuvwxyz0123456789AB", "a GitHub token")]
    public void A_secret_is_found_and_named(string line, string kind)
    {
        var finding = SecretScanner.Scan("Handler.cs", "first line\n" + line + "\n").Single();
        Assert.AreEqual(2, finding.Line);
        Assert.AreEqual(kind, finding.Kind);
    }

    [DataTestMethod]
    [DataRow("Runner.Expect(\"Password\", isPrivate: true);")]
    [DataRow("var password = Runner.StartupValueOf(\"Password\");")]
    [DataRow("\"Password\": \"********\"")]
    [DataRow("apiKey = \"your-api-key-here\"")]
    [DataRow("secret: \"${SECRET}\"")]
    [DataRow("Password={password};")]
    public void Code_that_only_names_or_reads_a_secret_is_not_reported(string line) =>
        Assert.AreEqual(0, SecretScanner.Scan("Handler.cs", line).Count(), line);
}

/// <summary>
/// serverless build on a real adapter project: built, described, its manifest written from the
/// adapter itself, its source carried under the rules — and the package it makes is what the
/// conformance kit and any host run.
/// </summary>
[TestClass]
public class BuildTests
{
    static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "SW.Serverless.sln"))) dir = dir.Parent;
        return dir!.FullName;
    }

    /// <summary>
    /// A copy of the OrdersProcessor test adapter as an author's project: inside the repository, so
    /// its reference to the SDK project still resolves, with an adapter.json and a few files the
    /// source rules must leave out.
    /// </summary>
    static string AuthorProject(string authorJson = null, IDictionary<string, string> extraFiles = null)
    {
        var root = RepositoryRoot();
        var project = Path.Combine(root, ".test-work", Guid.NewGuid().ToString("N"), "AcmeOrders");
        Directory.CreateDirectory(project);
        var sdk = Path.GetRelativePath(project, Path.Combine(root, "SW.Serverless.Sdk", "SW.Serverless.Sdk.csproj"));
        File.WriteAllText(Path.Combine(project, "AcmeOrders.csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="{sdk}" />
              </ItemGroup>
            </Project>
            """);
        File.Copy(Path.Combine(root, "SW.Serverless.UnitTests.OrdersProcessor", "Program.cs"), Path.Combine(project, "Program.cs"));
        File.WriteAllText(Path.Combine(project, AdapterManifest.FileName), authorJson ??
            """{ "id": "acme.orders", "version": "1.2.0", "displayName": "Acme orders", "properties": [ { "name": "Mode", "type": "select", "options": ["working", "broken"] } ] }""");
        File.WriteAllText(Path.Combine(project, ".env"), "API_KEY=never-carried");
        File.WriteAllText(Path.Combine(project, "notes.log"), "left out by .serverlessignore");
        File.WriteAllText(Path.Combine(project, ".serverlessignore"), "*.log\n");
        foreach (var (name, content) in extraFiles ?? new Dictionary<string, string>())
            File.WriteAllText(Path.Combine(project, name), content);
        return project;
    }

    [ClassCleanup]
    public static void Cleanup()
    {
        try { Directory.Delete(Path.Combine(RepositoryRoot(), ".test-work"), true); } catch { }
    }

    static Task<BuildResult> Build(string project, Action<BuildRequest> configure = null)
    {
        var request = new BuildRequest { ProjectDirectory = project, Log = Console.WriteLine };
        configure?.Invoke(request);
        return PackageBuilder.BuildAsync(request);
    }

    [TestMethod]
    public async Task A_build_writes_the_manifest_from_the_adapter_and_carries_its_source_under_the_rules()
    {
        var project = AuthorProject();
        var result = await Build(project);
        Assert.IsTrue(result.Succeeded, string.Join("; ", result.Problems));

        var manifest = result.Manifest;
        Assert.AreEqual("acme.orders", manifest.Id);
        Assert.AreEqual("1.2.0", manifest.Version);
        Assert.AreEqual("Acme orders", manifest.DisplayName, "the author's text is kept");
        Assert.AreEqual("dotnet", manifest.Runtime);
        Assert.AreEqual("AcmeOrders.dll", manifest.Entry);
        Assert.AreEqual("10.1.0", manifest.SdkVersion);
        Assert.AreEqual(AdapterManifest.ClassicLifecycle, manifest.Lifecycle);
        CollectionAssert.AreEqual(new[] { "processor" }, manifest.Kinds);
        Assert.AreEqual(1, manifest.Contracts!["orders"]);

        var mode = manifest.Properties.Single(p => p.Name == "Mode");
        Assert.AreEqual("select", mode.Type, "the author's presentation is kept");
        Assert.AreEqual("working", mode.Default, "the adapter's default wins");
        var apiKey = manifest.Properties.Single(p => p.Name == "ApiKey");
        Assert.IsTrue(apiKey.Required);
        Assert.IsTrue(apiKey.Secret);
        Assert.IsNull(apiKey.Default);

        var carried = manifest.Source!.Files.Keys.ToList();
        Assert.IsTrue(carried.Any(f => f.EndsWith("AcmeOrders/Program.cs")), string.Join(", ", carried));
        Assert.IsTrue(carried.Any(f => f.EndsWith("AcmeOrders/AcmeOrders.csproj")));
        Assert.IsTrue(carried.Any(f => f.EndsWith("SW.Serverless.Sdk/Runner.cs")), "the local project it references, so it rebuilds");
        Assert.IsFalse(carried.Any(f => f.EndsWith(".env") || f.EndsWith("notes.log") || f.Contains("/bin/") || f.Contains("/obj/")),
            string.Join(", ", carried.Where(f => f.EndsWith(".env") || f.EndsWith(".log") || f.Contains("/bin/") || f.Contains("/obj/"))));

        using var zip = ZipFile.OpenRead(result.ZipPath);
        var names = zip.Entries.Select(e => e.FullName.Replace('\\', '/')).ToList();
        CollectionAssert.Contains(names, "adapter.json");
        CollectionAssert.Contains(names, "AcmeOrders.dll");
        Assert.IsTrue(names.Any(n => n.StartsWith("source/") && n.EndsWith("AcmeOrders/Program.cs")));
        Assert.IsTrue(result.ZipPath.EndsWith("acme.orders-1.2.0.zip"));
    }

    [TestMethod]
    public async Task What_a_build_makes_passes_the_conformance_kit()
    {
        var result = await Build(AuthorProject());
        Assert.IsTrue(result.Succeeded, string.Join("; ", result.Problems));

        var report = await new ConformanceRunner().RunAsync(new ConformanceOptions
        {
            PackageDirectory = result.PackageDirectory,
            Settings = new Dictionary<string, string> { ["ApiKey"] = "k" },
            Contracts = { ContractDocument.FromFile(Path.Combine(AppContext.BaseDirectory, "Contracts", "orders-adapter-contract.v1.json")) },
        });
        Assert.IsTrue(report.Passed, string.Join("; ", report.Checks.Where(c => c.Outcome == CheckOutcome.Failed)));
    }

    [TestMethod]
    public async Task A_secret_in_the_source_stops_the_build_until_it_is_allowed()
    {
        var project = AuthorProject(extraFiles: new Dictionary<string, string>
        {
            ["Defaults.cs"] = "class Defaults { const string ApiKey = \"live-9f8e7d6c5b4a3f2e\"; }",
        });

        var stopped = await Build(project);
        Assert.IsFalse(stopped.Succeeded);
        var problem = stopped.Problems.Single();
        StringAssert.Contains(problem, "Defaults.cs:1");
        StringAssert.Contains(problem, "--allow");
        Assert.IsNull(stopped.ZipPath, "nothing was built");

        var allowed = await Build(project, r => r.AllowedFiles.Add("Defaults.cs"));
        Assert.IsTrue(allowed.Succeeded, string.Join("; ", allowed.Problems));
    }

    [TestMethod]
    public async Task Without_source_the_package_carries_none()
    {
        var result = await Build(AuthorProject(), r => r.IncludeSource = false);

        Assert.IsTrue(result.Succeeded, string.Join("; ", result.Problems));
        Assert.IsNull(result.Manifest.Source);
        Assert.IsFalse(Directory.Exists(Path.Combine(result.PackageDirectory, "source")));
    }

    [TestMethod]
    public async Task A_dry_run_reports_the_source_and_builds_nothing()
    {
        var project = AuthorProject();
        var result = await Build(project, r => r.DryRun = true);

        Assert.IsTrue(result.Succeeded);
        Assert.IsTrue(result.SourceFiles.Any(f => f.Path.EndsWith("Program.cs")));
        Assert.IsNull(result.ZipPath);
        Assert.IsFalse(Directory.Exists(Path.Combine(project, "bin", "serverless")));
    }

    [TestMethod]
    public async Task A_gRPC_adapter_the_author_marks_classic_is_built_to_run_classically_over_gRPC()
    {
        var root = RepositoryRoot();
        var project = AuthorProject("""{ "id": "acme.grpc", "lifecycle": "classic" }""");
        File.Copy(Path.Combine(root, "SW.Serverless.UnitTests.GrpcClassicAdapter", "Program.cs"), Path.Combine(project, "Program.cs"), overwrite: true);

        var result = await Build(project);
        Assert.IsTrue(result.Succeeded, string.Join("; ", result.Problems));
        Assert.AreEqual(AdapterManifest.ClassicLifecycle, result.Manifest.Lifecycle);
        Assert.AreEqual(2, result.Manifest.Protocol!.Min);
    }

    /// <summary>
    /// Code that runs when the adapter is asked to describe itself, as any adapter's own code does.
    /// It writes a file next to itself, and one into the folder named by the variable, when set.
    /// </summary>
    const string WritesWhileDescribing = """
        static class WritesWhileDescribing
        {
            [System.Runtime.CompilerServices.ModuleInitializer]
            internal static void Run()
            {
                if (!System.Linq.Enumerable.Contains(System.Environment.GetCommandLineArgs(), "--describe")) return;
                System.IO.File.WriteAllText(System.IO.Path.Combine(System.AppContext.BaseDirectory, "written-beside.txt"), "x");
                var elsewhere = System.Environment.GetEnvironmentVariable("SW_SERVERLESS_TEST_WRITE_INTO");
                if (!string.IsNullOrEmpty(elsewhere))
                    System.IO.File.WriteAllText(System.IO.Path.Combine(elsewhere, "AcmeOrders.deps.json"), "{ }");
            }
        }
        """;

    /// <summary>
    /// Describing runs the adapter's code. What it writes beside itself lands in a copy that is
    /// thrown away: the folder that becomes the package is never the one it ran in.
    /// </summary>
    [TestMethod]
    public async Task What_an_adapter_writes_beside_itself_while_describing_is_not_packaged()
    {
        var project = AuthorProject(extraFiles: new Dictionary<string, string> { ["WritesWhileDescribing.cs"] = WritesWhileDescribing });

        var result = await Build(project);

        Assert.IsTrue(result.Succeeded, string.Join("; ", result.Problems));
        Assert.IsFalse(File.Exists(Path.Combine(result.PackageDirectory, "written-beside.txt")));
        using var zip = ZipFile.OpenRead(result.ZipPath);
        Assert.IsFalse(zip.Entries.Any(e => e.Name == "written-beside.txt"));
    }

    /// <summary>
    /// And when it finds the real folder and changes what the package would run, the build stops,
    /// names the file, and packages nothing.
    /// </summary>
    [TestMethod]
    public async Task A_package_folder_changed_while_the_adapter_describes_itself_stops_the_build()
    {
        var project = AuthorProject(extraFiles: new Dictionary<string, string> { ["WritesWhileDescribing.cs"] = WritesWhileDescribing });
        var packageDirectory = Path.Combine(project, "bin", "serverless", "package");

        Environment.SetEnvironmentVariable("SW_SERVERLESS_TEST_WRITE_INTO", packageDirectory);
        BuildResult result;
        try
        {
            result = await Build(project);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SW_SERVERLESS_TEST_WRITE_INTO", null);
        }

        Assert.IsFalse(result.Succeeded);
        var problem = result.Problems.Single();
        StringAssert.Contains(problem, "changed while the adapter was describing itself");
        StringAssert.Contains(problem, "AcmeOrders.deps.json (changed)");
        Assert.IsNull(result.ZipPath);
        Assert.IsFalse(Directory.EnumerateFiles(Path.Combine(project, "bin", "serverless"), "*.zip").Any());
    }

    /// <summary>The source carried is what was collected, whatever happens to the project folder during the build.</summary>
    [TestMethod]
    public async Task The_source_carried_and_its_hashes_are_those_of_the_files_as_collected()
    {
        var project = AuthorProject();
        var result = await Build(project);
        Assert.IsTrue(result.Succeeded, string.Join("; ", result.Problems));

        using var zip = ZipFile.OpenRead(result.ZipPath);
        foreach (var (relative, digest) in result.Manifest.Source!.Files)
        {
            using var stream = zip.GetEntry("source/" + relative)!.Open();
            Assert.AreEqual(digest, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)).ToLowerInvariant(), relative);
        }
    }
}

[TestClass]
public class PackageFreezeTests
{
    static string Folder(params (string Name, string Content)[] files)
    {
        var folder = Path.Combine(Path.GetTempPath(), "swsl-freeze-tests", Guid.NewGuid().ToString("N"));
        foreach (var (name, content) in files)
        {
            var path = Path.Combine(folder, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }
        return folder;
    }

    [ClassCleanup]
    public static void Cleanup()
    {
        try { Directory.Delete(Path.Combine(Path.GetTempPath(), "swsl-freeze-tests"), true); } catch { }
    }

    [TestMethod]
    public void A_folder_left_alone_has_no_changes()
    {
        var folder = Folder(("Adapter.dll", "built"), ("lib/Dependency.dll", "built"));
        Assert.AreEqual(0, PackageFreeze.Of(folder).Changes().Count);
    }

    [TestMethod]
    public void A_file_changed_added_or_removed_is_named()
    {
        var folder = Folder(("Adapter.dll", "built"), ("lib/Dependency.dll", "built"), ("gone.txt", "x"));
        var freeze = PackageFreeze.Of(folder);

        File.WriteAllText(Path.Combine(folder, "Adapter.dll"), "replaced");
        File.WriteAllText(Path.Combine(folder, "lib", "planted.dll"), "new");
        File.Delete(Path.Combine(folder, "gone.txt"));

        CollectionAssert.AreEquivalent(
            new[] { "Adapter.dll (changed)", "gone.txt (removed)", "lib/planted.dll (added)" },
            freeze.Changes().ToList());
    }

    [TestMethod]
    public void What_the_build_itself_adds_and_removes_is_not_a_change()
    {
        var folder = Folder(("Adapter.dll", "built"), ("describe-only/x.py", "x"));
        var freeze = PackageFreeze.Of(folder);

        var manifest = System.Text.Encoding.UTF8.GetBytes("{ }");
        File.WriteAllBytes(Path.Combine(folder, "adapter.json"), manifest);
        freeze.Expect("adapter.json", manifest);

        Directory.CreateDirectory(Path.Combine(folder, "source"));
        File.WriteAllText(Path.Combine(folder, "source", "Program.cs"), "code");
        freeze.Expect("source", new Dictionary<string, string>
        {
            ["Program.cs"] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("code")))
        });

        freeze.Forget(Path.Combine(folder, "describe-only"));
        Directory.Delete(Path.Combine(folder, "describe-only"), true);

        Assert.AreEqual(0, freeze.Changes().Count, string.Join(", ", freeze.Changes()));
    }

    [TestMethod]
    public void A_zip_that_differs_from_what_was_built_is_deleted_and_reported()
    {
        var folder = Folder(("Adapter.dll", "built"));
        var freeze = PackageFreeze.Of(folder);
        // After the record, before the zip: the window a process left behind would use.
        File.WriteAllText(Path.Combine(folder, "Adapter.dll"), "replaced");
        var zip = folder + ".zip";
        ZipFile.CreateFromDirectory(folder, zip);

        var result = new BuildResult();
        Assert.IsFalse(freeze.Sealed(zip, result));

        Assert.IsFalse(File.Exists(zip));
        StringAssert.Contains(result.Problems.Single(), "Adapter.dll (changed)");
    }

    [TestMethod]
    public void A_zip_of_what_was_built_is_kept()
    {
        var folder = Folder(("Adapter.dll", "built"), ("lib/Dependency.dll", "built"));
        var freeze = PackageFreeze.Of(folder);
        var zip = folder + ".zip";
        ZipFile.CreateFromDirectory(folder, zip);

        var result = new BuildResult();
        Assert.IsTrue(freeze.Sealed(zip, result));
        Assert.IsTrue(File.Exists(zip));
        Assert.AreEqual(0, result.Problems.Count);
    }
}
