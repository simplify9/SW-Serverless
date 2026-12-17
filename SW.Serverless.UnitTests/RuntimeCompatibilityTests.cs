using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SW.Serverless.Resident;
using SW.Serverless.Runtimes;

namespace SW.Serverless.UnitTests
{
    /// <summary>
    /// Adapters that can't run on this host are refused before they start, saying why: a .NET
    /// adapter built for a framework that isn't installed, and Python or Node on Windows.
    /// </summary>
    [TestClass]
    public class RuntimeCompatibilityTests
    {
        const string ListRuntimes = """
            Microsoft.AspNetCore.App 10.0.4 [C:\Program Files\dotnet\shared\Microsoft.AspNetCore.App]
            Microsoft.NETCore.App 10.0.4 [C:\Program Files\dotnet\shared\Microsoft.NETCore.App]
            Microsoft.WindowsDesktop.App 10.0.4 [C:\Program Files\dotnet\shared\Microsoft.WindowsDesktop.App]
            """;

        static readonly DotnetFramework[] Net10Only = DotnetFrameworks.ParseListRuntimes(ListRuntimes).ToArray();

        [TestMethod]
        public void List_runtimes_output_is_read_into_name_and_version()
        {
            var listed = DotnetFrameworks.ParseListRuntimes(ListRuntimes + "\nMicrosoft.NETCore.App 11.0.0-preview.1.26101.5 [/usr/share/dotnet]\n");

            CollectionAssert.AreEqual(new[]
            {
                new DotnetFramework("Microsoft.AspNetCore.App", "10.0.4"),
                new DotnetFramework("Microsoft.NETCore.App", "10.0.4"),
                new DotnetFramework("Microsoft.WindowsDesktop.App", "10.0.4"),
                new DotnetFramework("Microsoft.NETCore.App", "11.0.0-preview.1.26101.5"),
            }, listed.ToArray());
        }

        [TestMethod]
        public void A_runtimeconfig_with_one_framework_is_read_with_the_default_roll_forward()
        {
            var required = DotnetFrameworks.ParseRuntimeConfig("""
                {
                  "runtimeOptions": {
                    "tfm": "net8.0",
                    "framework": { "name": "Microsoft.NETCore.App", "version": "8.0.0" },
                    "configProperties": { "System.GC.Server": false }
                  }
                }
                """);

            CollectionAssert.AreEqual(new[] { new FrameworkRequirement("Microsoft.NETCore.App", "8.0.0", "Minor") }, required.ToArray());
        }

        [TestMethod]
        public void A_runtimeconfig_with_several_frameworks_keeps_each_and_its_roll_forward()
        {
            var required = DotnetFrameworks.ParseRuntimeConfig("""
                {
                  // comments and trailing commas are accepted, as the .NET host accepts them
                  "runtimeOptions": {
                    "rollForward": "LatestPatch",
                    "frameworks": [
                      { "name": "Microsoft.NETCore.App", "version": "8.0.0" },
                      { "name": "Microsoft.AspNetCore.App", "version": "8.0.0", "rollForward": "Major" },
                    ]
                  }
                }
                """);

            CollectionAssert.AreEqual(new[]
            {
                new FrameworkRequirement("Microsoft.NETCore.App", "8.0.0", "LatestPatch"),
                new FrameworkRequirement("Microsoft.AspNetCore.App", "8.0.0", "Major"),
            }, required.ToArray());
        }

        [TestMethod]
        public void A_self_contained_runtimeconfig_needs_no_framework_installed()
        {
            var required = DotnetFrameworks.ParseRuntimeConfig("""
                { "runtimeOptions": { "tfm": "net8.0", "includedFrameworks": [ { "name": "Microsoft.NETCore.App", "version": "8.0.12" } ] } }
                """);

            Assert.AreEqual(0, required.Count);
        }

        [TestMethod]
        public void The_legacy_roll_forward_setting_is_honoured()
        {
            var required = DotnetFrameworks.ParseRuntimeConfig("""
                { "runtimeOptions": { "rollForwardOnNoCandidateFx": 2, "framework": { "name": "Microsoft.NETCore.App", "version": "3.1.0" } } }
                """);

            Assert.AreEqual("Major", required.Single().RollForward);
        }

        [DataTestMethod]
        // Minor, the default: a later minor or patch of the same major, never another major.
        [DataRow("8.0.0", "8.0.12", "Minor", true)]
        [DataRow("8.0.0", "8.2.1", "Minor", true)]
        [DataRow("8.0.0", "10.0.4", "Minor", false)]
        [DataRow("8.0.5", "8.0.3", "Minor", false)]
        [DataRow("8.0.0", "8.0.12", null, true)]
        [DataRow("8.0.0", "8.0.12", "LatestMinor", true)]
        [DataRow("8.0.0", "8.1.0", "LatestPatch", false)]
        [DataRow("8.0.0", "8.0.12", "LatestPatch", true)]
        [DataRow("8.0.0", "10.0.4", "Major", true)]
        [DataRow("8.0.0", "10.0.4", "LatestMajor", true)]
        [DataRow("10.0.0", "8.0.12", "Major", false)]
        [DataRow("8.0.12", "8.0.12", "Disable", true)]
        [DataRow("8.0.0", "8.0.12", "Disable", false)]
        [DataRow("10.0.0-rc.1.25451.107", "10.0.4", "Minor", true)]
        [DataRow("10.0.0", "10.0.0-rc.1.25451.107", "Minor", false)]
        public void A_framework_fits_as_the_dotnet_host_rolls_forward(string requested, string installed, string rollForward, bool fits) =>
            Assert.AreEqual(fits, DotnetFrameworks.Fits(requested, installed, rollForward),
                $"{requested} on {installed} with {rollForward ?? "(default)"}");

        [TestMethod]
        public void A_net8_adapter_on_a_net10_only_host_is_refused_naming_both_versions()
        {
            var mismatch = DotnetFrameworks.Mismatch("carrier",
                new[] { new FrameworkRequirement("Microsoft.NETCore.App", "8.0.0", "Minor") }, Net10Only);

            Assert.AreEqual(
                "Adapter 'carrier' was built for Microsoft.NETCore.App 8.0; this host has 10.0.4. Rebuild it for a version installed here.",
                mismatch);
        }

        [TestMethod]
        public void A_net10_adapter_on_a_net10_host_passes()
        {
            Assert.IsNull(DotnetFrameworks.Mismatch("carrier", new[]
            {
                new FrameworkRequirement("Microsoft.NETCore.App", "10.0.0", "Minor"),
                new FrameworkRequirement("Microsoft.AspNetCore.App", "10.0.0", "Minor"),
            }, Net10Only));
        }

        [TestMethod]
        public void A_framework_missing_altogether_is_named_and_a_non_default_policy_is_shown()
        {
            var mismatch = DotnetFrameworks.Mismatch("ui",
                new[] { new FrameworkRequirement("Microsoft.Contoso.App", "10.0.0", "LatestPatch") }, Net10Only);

            Assert.AreEqual(
                "Adapter 'ui' was built for Microsoft.Contoso.App 10.0 (rollForward: LatestPatch); this host has no Microsoft.Contoso.App installed. Rebuild it for a version installed here.",
                mismatch);
        }

        [TestMethod]
        public void A_roll_forward_set_in_the_environment_lets_an_older_adapter_through()
        {
            var required = new[] { new FrameworkRequirement("Microsoft.NETCore.App", "8.0.0", "Minor") };

            Assert.IsNull(DotnetFrameworks.Mismatch("carrier", required, Net10Only, rollForwardOverride: "Major"));
        }

        [DataTestMethod]
        [DataRow("python", "Python")]
        [DataRow("node", "Node")]
        public async Task Python_and_node_are_reported_missing_on_windows(string runtime, string display)
        {
            var status = await new AdapterRuntimes(null, windows: true).StatusAsync(runtime);

            Assert.IsFalse(status.Available);
            StringAssert.StartsWith(status.Reason, $"{display} adapters are not supported on Windows");
            StringAssert.Contains(status.Reason, "Unix domain sockets");
        }

        [DataTestMethod]
        [DataRow("dotnet")]
        [DataRow("exec")]
        public void Dotnet_and_exec_are_not_refused_on_windows(string runtime) =>
            Assert.IsNull(new AdapterRuntimes(null, windows: true).UnsupportedReason(runtime));

        [DataTestMethod]
        [DataRow("python")]
        [DataRow("node")]
        public void Python_and_node_are_not_refused_elsewhere(string runtime) =>
            Assert.IsNull(new AdapterRuntimes(null, windows: false).UnsupportedReason(runtime));

        [DataTestMethod]
        [DataRow("python")]
        [DataRow("node")]
        public async Task The_launcher_refuses_python_and_node_on_windows_before_starting_anything(string runtime)
        {
            using var directory = new TempDirectory();
            var entry = directory.Write("adapter.entry", "");
            var launcher = new AdapterProcessLauncher(new ResidentOptions(), NullLogger.Instance,
                new AdapterRuntimes(new AdapterRuntimeOptions { PythonExecutable = "no-such-python", NodeExecutable = "no-such-node" }, windows: true));

            var error = await Assert.ThrowsExceptionAsync<NotSupportedException>(() =>
                launcher.LaunchAsync(new AdapterSpec { AdapterId = "orders", Runtime = runtime, EntryAssemblyPath = entry }, null));

            StringAssert.StartsWith(error.Message, "Adapter 'orders' cannot run here.");
            StringAssert.Contains(error.Message, "not supported on Windows");
        }

        [TestMethod]
        public async Task The_launcher_refuses_a_dotnet_adapter_whose_framework_is_not_installed()
        {
            using var directory = new TempDirectory();
            var entry = directory.Write("Orders.dll", "");
            directory.Write("Orders.runtimeconfig.json", """
                { "runtimeOptions": { "framework": { "name": "SW.NotInstalled.App", "version": "1.0.0" } } }
                """);
            var launcher = new AdapterProcessLauncher(new ResidentOptions(), NullLogger.Instance, new AdapterRuntimes(null));

            var error = await Assert.ThrowsExceptionAsync<NotSupportedException>(() =>
                launcher.LaunchAsync(new AdapterSpec { AdapterId = "orders", Runtime = "dotnet", EntryAssemblyPath = entry }, null));

            StringAssert.StartsWith(error.Message,
                "Adapter 'orders' was built for SW.NotInstalled.App 1.0; this host has no SW.NotInstalled.App installed.");
        }

        [TestMethod]
        public async Task A_dotnet_adapter_with_no_runtimeconfig_or_an_unreadable_one_is_not_checked()
        {
            using var directory = new TempDirectory();
            var runtimes = new AdapterRuntimes(null);

            await runtimes.EnsureDotnetFrameworksAsync("bare", directory.Write("Bare.dll", ""));

            directory.Write("Broken.runtimeconfig.json", "{ not json");
            await runtimes.EnsureDotnetFrameworksAsync("broken", directory.Write("Broken.dll", ""));
        }

        sealed class TempDirectory : IDisposable
        {
            readonly string path = Directory.CreateTempSubdirectory("sw-runtime-compat-").FullName;

            public string Write(string name, string content)
            {
                var file = Path.Combine(path, name);
                File.WriteAllText(file, content);
                return file;
            }

            public void Dispose()
            {
                try { Directory.Delete(path, true); } catch { }
            }
        }
    }
}
