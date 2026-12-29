using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SW.PrimitiveTypes;
using SW.Serverless.Runtimes;
using SW.Serverless.UnitTests.Fixtures;
using System;
using System.Diagnostics;
using System.Threading.Tasks;

namespace SW.Serverless.UnitTests
{
    /// <summary>
    /// What an adapter process is started with. A host's environment holds its own settings; under
    /// Minimal an adapter gets what a process needs to run and what the host names, and no more.
    /// </summary>
    [TestClass]
    public class AdapterEnvironmentTests
    {
        const string AdapterId = "unittests.adapter.environment";
        const string HostOnly = "SWSL_TEST_HOST_ONLY_SETTING";
        const string Named = "SWSL_TEST_NAMED_SETTING";
        const string Family = "SWSL_TEST_FAMILY_ONE";

        static TestServer Server(Action<AdapterRuntimeOptions> runtimes) =>
            new(WebHost.CreateDefaultBuilder()
                .UseDefaultServiceProvider((_, o) => o.ValidateScopes = true)
                .UseEnvironment(Environments.Development)
                .ConfigureServices(services => { if (runtimes != null) services.AddAdapterRuntimes(runtimes); })
                .UseStartup<TestStartup>());

        [ClassInitialize]
        public static void ClassInitialize(TestContext context)
        {
            Environment.SetEnvironmentVariable(HostOnly, "the host's own");
            Environment.SetEnvironmentVariable(Named, "named by the host");
            Environment.SetEnvironmentVariable(Family, "one of a family");
        }

        [ClassCleanup]
        public static void ClassCleanup()
        {
            Environment.SetEnvironmentVariable(HostOnly, null);
            Environment.SetEnvironmentVariable(Named, null);
            Environment.SetEnvironmentVariable(Family, null);
        }

        static async Task<IServerlessService> StartAsync(TestServer server)
        {
            await TestStore.PublishAsync(server.Host.Services.GetRequiredService<ICloudFilesService>(),
                AdapterId, "SW.Serverless.UnitTests.Adapter");
            var serverless = server.Host.Services.GetRequiredService<IServerlessService>();
            await serverless.StartAsync(AdapterId, Guid.NewGuid().ToString("N"));
            return serverless;
        }

        [TestMethod]
        public async Task Unless_set_an_adapter_inherits_the_host_s_environment_as_it_always_has()
        {
            using var server = Server(null);
            var serverless = await StartAsync(server);

            Assert.AreEqual("the host's own", await serverless.InvokeAsync<string>("TestEnvironment", HostOnly));
        }

        [TestMethod]
        public async Task Under_minimal_it_runs_without_the_host_s_own_settings()
        {
            using var server = Server(o =>
            {
                o.Environment = AdapterEnvironmentMode.Minimal;
                o.EnvironmentAllow.Add(Named);
                o.EnvironmentAllow.Add("SWSL_TEST_FAMILY_*");
            });
            var serverless = await StartAsync(server);

            Assert.AreEqual("(unset)", await serverless.InvokeAsync<string>("TestEnvironment", HostOnly));
            Assert.AreEqual("named by the host", await serverless.InvokeAsync<string>("TestEnvironment", Named));
            Assert.AreEqual("one of a family", await serverless.InvokeAsync<string>("TestEnvironment", Family));
            // It started and answered, so the runtime found what it needs; and the path is there.
            Assert.AreNotEqual("(unset)", await serverless.InvokeAsync<string>("TestEnvironment", "PATH"));
        }

        [TestMethod]
        public void What_a_process_needs_passes_and_a_host_s_settings_do_not()
        {
            foreach (var name in new[] { "PATH", "Path", "HOME", "TMPDIR", "LANG", "LC_ALL", "TZ", "SSL_CERT_FILE", "HTTPS_PROXY",
                         "DOTNET_ROOT", "DOTNET_gcServer", "DOTNET_GCHeapHardLimit", "PYTHONUNBUFFERED",
                         AdapterRuntimes.MemoryLimitVariable, "SystemRoot", "USERPROFILE" })
                Assert.IsTrue(AdapterEnvironment.Passes(name), name);

            foreach (var name in new[] { "ConnectionStrings__Default", "Token__Key", "CloudFiles__SecretAccessKey", "AWS_SECRET_ACCESS_KEY",
                         "AZURE_CLIENT_SECRET", "RabbitMq__Password", "ASPNETCORE_ENVIRONMENT", "KUBERNETES_SERVICE_HOST", "PATHOLOGY", "" })
                Assert.IsFalse(AdapterEnvironment.Passes(name), name);
        }

        [TestMethod]
        public void What_a_launch_sets_itself_is_kept()
        {
            var start = new ProcessStartInfo("dotnet");
            start.Environment["DOTNET_gcServer"] = "0";
            start.Environment["PYTHONUNBUFFERED"] = "1";
            start.Environment[AdapterRuntimes.MemoryLimitVariable] = "1024";
            start.Environment["Token__Key"] = "not for an adapter";

            AdapterEnvironment.Minimal(start);

            Assert.AreEqual("0", start.Environment["DOTNET_gcServer"]);
            Assert.AreEqual("1", start.Environment["PYTHONUNBUFFERED"]);
            Assert.AreEqual("1024", start.Environment[AdapterRuntimes.MemoryLimitVariable]);
            Assert.IsFalse(start.Environment.ContainsKey("Token__Key"));
            Assert.IsFalse(start.Environment.ContainsKey(HostOnly));
        }

        [TestMethod]
        public void Inherit_leaves_a_launch_as_it_was()
        {
            var start = new ProcessStartInfo("dotnet");
            AdapterEnvironment.Apply(start, new AdapterRuntimeOptions());

            Assert.AreEqual("the host's own", start.Environment[HostOnly]);
        }
    }
}
