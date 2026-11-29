using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using RetroArr.Core.Jackett;
using RetroArr.Core.Prowlarr;

namespace RetroArr.Core.Test.Indexers
{
    [TestFixture]
    public class IndexerCategoryQueryTest
    {
        // Records the query string of every request and answers with an empty result list
        private sealed class FakeIndexer : IDisposable
        {
            private readonly HttpListener _listener = new();
            private readonly string _body;

            public string Url { get; }
            public List<string> Queries { get; } = new();

            public FakeIndexer(string body)
            {
                _body = body;
                var probe = new TcpListener(IPAddress.Loopback, 0);
                probe.Start();
                var port = ((IPEndPoint)probe.LocalEndpoint).Port;
                probe.Stop();
                Url = $"http://127.0.0.1:{port}";
                _listener.Prefixes.Add(Url + "/");
                _listener.Start();
                _ = Task.Run(Serve);
            }

            private async Task Serve()
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext ctx;
                    try { ctx = await _listener.GetContextAsync(); }
                    catch { return; }

                    lock (Queries) Queries.Add(Uri.UnescapeDataString(ctx.Request.Url!.Query));
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(_body));
                    ctx.Response.Close();
                }
            }

            public void Dispose() => _listener.Close();
        }

        [Test]
        public async Task Prowlarr_SendsEachCategory()
        {
            using var fake = new FakeIndexer("[]");

            await new ProwlarrClient(fake.Url, "key").SearchAsync("Mario", categories: new[] { 1000, 4000 });

            Assert.That(fake.Queries[0], Does.Contain("&categories=1000&categories=4000"));
        }

        [Test]
        public async Task Prowlarr_WithoutCategories_SendsNoFilter()
        {
            using var fake = new FakeIndexer("[]");

            await new ProwlarrClient(fake.Url, "key").SearchAsync("Mario", categories: null);

            Assert.That(fake.Queries[0], Does.Not.Contain("categories="));
        }

        // Jackett applies only the Category[] key and ignores a plain Category=
        [Test]
        public async Task Jackett_SendsCategoryArrayKey()
        {
            using var fake = new FakeIndexer("{\"Results\":[]}");

            await new JackettClient(fake.Url, "key").SearchAsync("Mario", new[] { 1000, 4000 });

            Assert.That(fake.Queries[0], Does.Contain("&Category[]=1000,4000"));
            Assert.That(fake.Queries[0], Does.Not.Contain("Category="));
        }

        [Test]
        public async Task Jackett_WithoutCategories_SendsNoFilter()
        {
            using var fake = new FakeIndexer("{\"Results\":[]}");

            await new JackettClient(fake.Url, "key").SearchAsync("Mario", null);

            Assert.That(fake.Queries[0], Does.Not.Contain("Category"));
        }
    }
}
