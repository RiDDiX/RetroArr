using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using RetroArr.Api.V3.Webhooks;
using RetroArr.Core.Data;
using RetroArr.Core.Notifications;

namespace RetroArr.Core.Test.Security
{
    [TestFixture]
    public class WebhookControllerTest
    {
        private const string Stored = "{\"Authorization\":\"Bearer hunter2\",\"X-Topic\":\"games\"}";
        private SqliteConnection _connection = null!;
        private RetroArrDbContext _db = null!;
        private RecordingHandler _http = null!;
        private WebhookController _controller = null!;

        private sealed class RecordingHandler : HttpMessageHandler
        {
            public string Body = "";
            public HttpRequestMessage? Request;
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                Request = request;
                Body = await request.Content!.ReadAsStringAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
        }

        [SetUp]
        public void SetUp()
        {
            _connection = new SqliteConnection("DataSource=:memory:");
            _connection.Open();
            _db = new RetroArrDbContext(new DbContextOptionsBuilder<RetroArrDbContext>().UseSqlite(_connection).Options);
            _db.Database.EnsureCreated();
            _db.Webhooks.Add(new Webhook { Id = 1, Name = "hook", Url = "http://example.com/hook", Headers = Stored, PayloadTemplate = "custom {event}" });
            _db.SaveChanges();
            _http = new RecordingHandler();
            _controller = new WebhookController(_db, new WebhookService(_db, new HttpClient(_http)));
        }

        [TearDown]
        public void TearDown()
        {
            _db.Dispose();
            _http.Dispose();
            _connection.Dispose();
        }

        private static JObject Body(ActionResult<object> result) => JObject.FromObject(((ObjectResult)result.Result!).Value!);

        private async Task<string> ShownHeaders() => (string)Body(await _controller.GetById(1))["Headers"]!;

        private Dictionary<string, string> StoredHeaders() =>
            JsonSerializer.Deserialize<Dictionary<string, string>>(_db.Webhooks.AsNoTracking().SingleAsync(w => w.Id == 1).Result.Headers!)!;

        [Test]
        public async Task NoAnswer_HoldsAHeaderValue()
        {
            var shown = await ShownHeaders();
            Assert.That(JsonSerializer.Deserialize<Dictionary<string, string>>(shown)!["Authorization"], Is.EqualTo("Be••••••••r2"));

            Assert.That(Body(await _controller.Update(1, new UpdateWebhookRequest { Name = "renamed" })).ToString(), Does.Not.Contain("hunter2"));
            Assert.That(Body(await _controller.Create(new CreateWebhookRequest { Name = "new", Url = "http://x", Headers = Stored })).ToString(), Does.Not.Contain("hunter2"));
        }

        [Test]
        public async Task HeadersThatAreNoJson_AreMaskedAsAWhole_AndComeBack()
        {
            await _controller.Update(1, new UpdateWebhookRequest { Headers = "Authorization: hunter2" });
            var shown = await ShownHeaders();
            Assert.That(shown, Does.Not.Contain("hunter"));

            await _controller.Update(1, new UpdateWebhookRequest { Headers = shown });
            Assert.That((await _db.Webhooks.AsNoTracking().SingleAsync(w => w.Id == 1)).Headers, Is.EqualTo("Authorization: hunter2"));
        }

        [Test]
        public async Task MaskedValue_KeepsTheStoredOne_NextToAnEditedOne()
        {
            var headers = JsonSerializer.Deserialize<Dictionary<string, string>>(await ShownHeaders())!;
            headers["X-Topic"] = "movies";
            Assert.That((await _controller.Update(1, new UpdateWebhookRequest { Headers = JsonSerializer.Serialize(headers) })).Result, Is.InstanceOf<OkObjectResult>());

            Assert.That(StoredHeaders(), Is.EqualTo(new Dictionary<string, string> { ["Authorization"] = "Bearer hunter2", ["X-Topic"] = "movies" }));
        }

        [Test]
        public async Task MaskedValue_WithoutAStoredOne_IsRefused()
        {
            const string unknown = "{\"X-Other\":\"Be••••••••r2\"}";
            Assert.That((await _controller.Update(1, new UpdateWebhookRequest { Headers = unknown })).Result, Is.InstanceOf<BadRequestObjectResult>());
            Assert.That((await _controller.Create(new CreateWebhookRequest { Name = "new", Url = "http://x", Headers = unknown })).Result, Is.InstanceOf<BadRequestObjectResult>());
            Assert.That(StoredHeaders()["Authorization"], Is.EqualTo("Bearer hunter2"));
        }

        [Test]
        public async Task EmptyHeaders_ClearThem_AndNoHeadersKeepThem()
        {
            await _controller.Update(1, new UpdateWebhookRequest { Name = "renamed" });
            Assert.That(StoredHeaders()["Authorization"], Is.EqualTo("Bearer hunter2"));

            await _controller.Update(1, new UpdateWebhookRequest { Headers = "" });
            Assert.That((await _db.Webhooks.AsNoTracking().SingleAsync(w => w.Id == 1)).Headers, Is.Null.Or.Empty);
        }

        [TestCase("")]
        [TestCase("  \n")]
        public async Task EmptyTemplate_ClearsIt_AndTheDefaultPayloadIsSent(string template)
        {
            await _controller.Update(1, new UpdateWebhookRequest { PayloadTemplate = template });
            await _controller.Test(1);

            Assert.That((string?)JObject.Parse(_http.Body)["event"], Is.EqualTo("OnScanCompleted"));
            Assert.That(string.Join(",", _http.Request!.Headers.GetValues("Authorization")), Is.EqualTo("Bearer hunter2"));
        }
    }
}
