using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SW.PrimitiveTypes;
using SW.Serverless.UnitTests.Fixtures;
using System.Threading.Tasks;

namespace SW.Serverless.UnitTests
{
    [TestClass]
    public class UnitTest1
    {
        static TestServer server;


        [ClassInitialize]
        public static async Task ClassInitialize(TestContext tcontext)
        {
            server = new TestServer(WebHost.CreateDefaultBuilder()
                .UseDefaultServiceProvider((context, options) => { options.ValidateScopes = true; })
                .UseEnvironment(Environments.Development)
                .UseStartup<TestStartup>());

            // Publish the test adapter into the local store under both ids the tests use, so
            // installation is exercised rather than assumed.
            var cloudFiles = server.Host.Services.GetRequiredService<ICloudFilesService>();
            foreach (var adapterId in new[] { "unittests.adapter.5", "unittests.adapter.test" })
                await TestStore.PublishAsync(cloudFiles, adapterId, "SW.Serverless.UnitTests.Adapter");
        }

        [ClassCleanup]
        public static void ClassCleanup()
        {
            server.Host.Services.GetRequiredService<SW.CloudFiles.LocalTests.CloudFilesService>().Cleanup();
            server.Dispose();
        }

        //static readonly 

        [TestMethod]
        async public Task TestParameterless()
        {
            var serverless = server.Host.Services.GetService<IServerlessService>();

            await serverless.StartAsync("unittests.adapter.5", "123");

            await serverless.InvokeAsync("TestParameterless", null);

            //Assert.AreEqual("test", result);
        }

        [TestMethod]
        async public Task TestString()
        {
            var serverless = server.Host.Services.GetService<IServerlessService>();

            await serverless.StartAsync("unittests.adapter.5", null);

            var result = await serverless.InvokeAsync<string>("TestString", "test1");

            Assert.AreEqual("test1", result);
        }

        [TestMethod]
        async public Task TestInt()
        {
            var serverless = server.Host.Services.GetService<IServerlessService>();

            await serverless.StartAsync("unittests.adapter.5", null);

            var result = await serverless.InvokeAsync<int>("TestInt", 12);

            Assert.AreEqual(12, result);
        }

        [TestMethod]
        async public Task TestObject()
        {
            var serverless = server.Host.Services.GetService<IServerlessService>();

            await serverless.StartAsync("unittests.adapter.5", null);

            var result = await serverless.InvokeAsync<RemoteBlob>("TestObject", new RemoteBlob
            {
                Location = "loc",
                MimeType = "test",
                Name = "name1",
                Size = 55
            });

            Assert.AreEqual("name1", result.Name);
        }

        /// <summary>
        /// The adapter reads one command per line. A carriage return in a text argument ended the
        /// line, and what followed was run as a command of its own; the delimiter made the line
        /// unreadable. Neither is sent, and the adapter goes on answering the calls that are.
        /// </summary>
        [TestMethod]
        async public Task A_text_argument_that_would_split_the_line_is_refused_and_nothing_is_sent()
        {
            var serverless = server.Host.Services.GetService<IServerlessService>();

            await serverless.StartAsync("unittests.adapter.5", null);

            await Assert.ThrowsExceptionAsync<System.ArgumentException>(() =>
                serverless.InvokeAsync<string>("TestString", "report.csv\r#!#TestException#!#x"));
            await Assert.ThrowsExceptionAsync<System.ArgumentException>(() =>
                serverless.InvokeAsync<string>("TestString", "one\r\ntwo"));
            await Assert.ThrowsExceptionAsync<System.ArgumentException>(() =>
                serverless.InvokeAsync<string>("TestString", "a#!#b"));

            Assert.AreEqual("still here", await serverless.InvokeAsync<string>("TestString", "still here"));
        }

        /// <summary>In an object the same characters are data: they arrive as written, and come back as written.</summary>
        [TestMethod]
        async public Task An_object_holding_the_delimiter_and_line_breaks_arrives_and_returns_as_written()
        {
            var serverless = server.Host.Services.GetService<IServerlessService>();

            await serverless.StartAsync("unittests.adapter.5", null);

            // No carriage return here: the adapter drops those from what it answers, so one can't be read back.
            const string name = "a#!#b#!#!#c\nsecond line";
            var result = await serverless.InvokeAsync<RemoteBlob>("TestObject", new RemoteBlob { Name = name, Location = "loc" });

            Assert.AreEqual(name, result.Name);
        }

        [TestMethod]
        async public Task TestNull()
        {
            var serverless = server.Host.Services.GetService<IServerlessService>();

            await serverless.StartAsync("unittests.adapter.5", null);

            var result = await serverless.InvokeAsync<RemoteBlob>("TestObject", null);

            Assert.IsNull(result);
        }

        [TestMethod]
        async public Task TestGetExpectedStartupValues()
        {
            var serverless = server.Host.Services.GetService<IServerlessService>();

            await serverless.StartAsync("unittests.adapter.test", null);

            var result = await serverless.GetExpectedStartupValues();

            Assert.IsNotNull(result);
        }

        [TestMethod]
        async public Task TestGetExpectedStartupValues_PrivateValues()
        {
            var serverless = server.Host.Services.GetService<IServerlessService>();

            await serverless.StartAsync("unittests.adapter.test", null);

            var result = await serverless.GetExpectedStartupValues();

            Assert.IsNotNull(result);
        }
    }
}