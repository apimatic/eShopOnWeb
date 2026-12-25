using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionTests
{
    [TestMethod]
    public async Task RequiresAuthentication()
    {
        var client = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/subscriptions", new StringContent("{}", Encoding.UTF8, "application/json"))).StatusCode);
    }

    [TestMethod]
    public async Task ConcurrentRequestsCreateOnlyOneSubscription()
    {
        var server = new FakeMaxio();
        var dbName = Guid.NewGuid().ToString();
        using var db1 = Database(dbName);
        using var db2 = Database(dbName);
        var user = User();
        var tasks = new[] { Service(server, db1).Subscribe(user, "plan", CancellationToken.None), Service(server, db2).Subscribe(user, "plan", CancellationToken.None) };
        var results = await Task.WhenAll(tasks);
        Assert.AreEqual(1, server.CreateCount);
        Assert.IsNull(results[0].Error);
        Assert.IsNull(results[1].Error);
        Assert.AreEqual(JsonSerializer.Serialize(results[0].Result), JsonSerializer.Serialize(results[1].Result));
        Assert.AreEqual("remittance", server.CollectionMethod);
    }

    [DataTestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task LostResponseIsReconciledOrBlockedWithoutAnotherPost(bool remotelyCreated)
    {
        var server = new FakeMaxio { LoseResponse = true, CreateBeforeFailure = remotelyCreated };
        var dbName = Guid.NewGuid().ToString();
        using var db1 = Database(dbName);
        using var db2 = Database(dbName);
        var user = User();
        await Assert.ThrowsExceptionAsync<HttpRequestException>(() => Service(server, db1).Subscribe(user, "plan", CancellationToken.None));
        var result = await Service(server, db2).Subscribe(user, "plan", CancellationToken.None);
        Assert.AreEqual(1, server.CreateCount);
        if (remotelyCreated) { Assert.IsNotNull(result.Result); Assert.IsNull(result.Error); }
        else { Assert.IsNull(result.Result); StringAssert.Contains(result.Error!, "reconciliation"); }
    }

    [TestMethod]
    public async Task UnprocessableSignupRemainsReserved()
    {
        var server = new FakeMaxio { RejectCreate = true };
        var dbName = Guid.NewGuid().ToString();
        using var db1 = Database(dbName);
        using var db2 = Database(dbName);
        var user = User();
        await Assert.ThrowsExceptionAsync<MaxioException>(() => Service(server, db1).Subscribe(user, "plan", CancellationToken.None));
        var result = await Service(server, db2).Subscribe(user, "plan", CancellationToken.None);
        Assert.AreEqual(1, server.CreateCount);
        StringAssert.Contains(result.Error!, "reconciliation");
    }

    private static ApplicationUser User() => new() { Id = Guid.NewGuid().ToString(), Email = "shopper@example.test" };
    private static CatalogContext Database(string name) => new(new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(name).Options);
    private static SubscriptionService Service(FakeMaxio fake, CatalogContext db)
    {
        var options = Options.Create(new MaxioOptions { ApiKey = "test-key", BaseUrl = "http://localhost/", ProductFamilyHandle = "family" });
        var client = new MaxioClient(new HttpClient(fake, false), options, new ConfigurationBuilder().Build());
        return new SubscriptionService(client, db, options);
    }

    private sealed class FakeMaxio : HttpMessageHandler
    {
        public int CreateCount;
        public bool LoseResponse;
        public bool CreateBeforeFailure;
        public bool RejectCreate;
        public string? CollectionMethod;
        private string? _subscription;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/products.json")) return Ok("[{\"product\":{\"id\":1,\"handle\":\"plan\",\"name\":\"Plan\",\"price_in_cents\":100,\"interval\":1,\"interval_unit\":\"month\"}}]");
            if (path == "/site.json") return Ok("{\"site\":{\"id\":42,\"currency\":\"USD\",\"relationship_invoicing_enabled\":true}}");
            if (path == "/customers/lookup.json") return Ok("{\"customer\":{\"id\":1}}");
            if (path == "/customers/1/subscriptions.json") return Ok(_subscription == null ? "[]" : "[" + _subscription + "]");
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref CreateCount);
                using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                var subscription = json.RootElement.GetProperty("subscription");
                var reference = subscription.GetProperty("reference").GetString();
                CollectionMethod = subscription.GetProperty("payment_collection_method").GetString();
                if (RejectCreate) return new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) { Content = new StringContent("{\"errors\":[\"Signup failed\"]}", Encoding.UTF8, "application/json") };
                var created = "{\"subscription\":{\"id\":123,\"reference\":\"" + reference + "\",\"state\":\"active\",\"product_price_in_cents\":100,\"product\":{\"handle\":\"plan\",\"name\":\"Plan\",\"interval\":1,\"interval_unit\":\"month\"}}}";
                await Task.Delay(40, cancellationToken);
                if (!LoseResponse || CreateBeforeFailure) _subscription = created;
                if (LoseResponse) throw new HttpRequestException("Simulated lost response");
                return Ok(created);
            }
            throw new InvalidOperationException("Unexpected request: " + path);
        }

        private static HttpResponseMessage Ok(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
