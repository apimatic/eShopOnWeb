using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>Plays Maxio: records every request and answers from a small in-memory model.</summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    public List<string> Calls { get; } = new();
    public bool CustomerExists { get; set; }
    public bool SubscriptionExists { get; set; }
    /// <summary>When set, POST /subscriptions.json fails like a dropped connection (after "acting" if SubscriptionActsBeforeFailing).</summary>
    public bool FailSubscriptionCreate { get; set; }
    public bool SubscriptionActsBeforeFailing { get; set; }
    public HttpStatusCode? RejectSubscriptionWith { get; set; }

    public int Count(string prefix) { lock (Calls) return Calls.FindAll(c => c.StartsWith(prefix)).Count; }

    private const string Sub = """{"subscription":{"id":99,"state":"active","product_price_in_cents":29900,"next_assessment_at":"2030-01-01T00:00:00Z","reference":"r","product":{"id":1,"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900}}}""";
    private const string Cust = """{"customer":{"id":10,"reference":"x","email":"a@b.c","first_name":"a","last_name":"b"}}""";

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, System.Threading.CancellationToken ct)
    {
        var key = request.Method + " " + request.RequestUri!.AbsolutePath;
        lock (Calls) Calls.Add(key);
        HttpResponseMessage Json(HttpStatusCode s, string body) =>
            new(s) { Content = new StringContent(body, Encoding.UTF8, "application/json"), RequestMessage = request };

        if (key.EndsWith("/products.json"))
            return Task.FromResult(Json(HttpStatusCode.OK,
                """[{"product":{"id":1,"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month"}},{"product":{"id":2,"handle":"basic-plan","name":"Basic Plan","price_in_cents":2900,"interval":1,"interval_unit":"month"}}]"""));
        if (key == "GET /customers/lookup.json")
            return Task.FromResult(CustomerExists ? Json(HttpStatusCode.OK, Cust) : Json(HttpStatusCode.NotFound, "{}"));
        if (key == "POST /customers.json")
        {
            CustomerExists = true;
            return Task.FromResult(Json(HttpStatusCode.Created, Cust));
        }
        if (key == "POST /subscriptions.json")
        {
            if (RejectSubscriptionWith is { } status)
                return Task.FromResult(Json(status, """{"errors":["bad plan"]}"""));
            if (SubscriptionActsBeforeFailing) SubscriptionExists = true;
            if (FailSubscriptionCreate) throw new HttpRequestException("connection reset");
            SubscriptionExists = true;
            return Task.FromResult(Json(HttpStatusCode.Created, Sub));
        }
        if (key == "GET /subscriptions/lookup.json")
            return Task.FromResult(SubscriptionExists ? Json(HttpStatusCode.OK, Sub) : Json(HttpStatusCode.NotFound, "{}"));
        if (key == "GET /subscriptions/99.json")
            return Task.FromResult(Json(HttpStatusCode.OK, Sub));
        return Task.FromResult(Json(HttpStatusCode.NotFound, "{}"));
    }
}

[TestClass]
public class SubscriptionEndpointsTest
{
    private static (HttpClient Client, FakeMaxio Maxio) NewClient()
    {
        var fake = new FakeMaxio();
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.ConfigureServices(s =>
            {
                s.AddHttpClient(nameof(MaxioAdvancedBillingClient)).ConfigurePrimaryHttpMessageHandler(() => fake);
                // in-memory stores are shared by name inside the process: give every test its own subscription store
                var dbName = Guid.NewGuid().ToString();
                s.RemoveAll<DbContextOptions<Microsoft.eShopWeb.Infrastructure.Data.SubscriptionContext>>();
                s.AddDbContext<Microsoft.eShopWeb.Infrastructure.Data.SubscriptionContext>(
                    o => o.UseInMemoryDatabase(dbName), ServiceLifetime.Scoped, ServiceLifetime.Scoped);
            }));
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return (client, fake);
    }

    private static Task<HttpResponseMessage> Subscribe(HttpClient c, string plan) =>
        c.PostAsJsonAsync("api/subscriptions", new { planHandle = plan });

    [TestMethod]
    public async Task EndpointsRequireAuthentication()
    {
        var (client, _) = NewClient();
        client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe(client, "eshop-pro")).StatusCode);
    }

    [TestMethod]
    public async Task ListsPlansFromTheFamily()
    {
        var (client, _) = NewClient();
        var doc = JsonDocument.Parse(await client.GetStringAsync("api/subscription-plans"));
        Assert.AreEqual(2, doc.RootElement.GetProperty("plans").GetArrayLength());
        Assert.IsFalse(doc.RootElement.GetProperty("truncated").GetBoolean());
    }

    [TestMethod]
    public async Task SubscribeCreatesCustomerAndSubscriptionOnceAndIsIdempotent()
    {
        var (client, maxio) = NewClient();

        var first = await Subscribe(client, "eshop-pro");
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        var body = JsonDocument.Parse(await first.Content.ReadAsStringAsync()).RootElement;
        Assert.AreEqual("eshop-pro", body.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", body.GetProperty("state").GetString());
        Assert.AreEqual(299m, body.GetProperty("price").GetDecimal());
        Assert.IsTrue(body.TryGetProperty("nextBillingDate", out var nb) && nb.ValueKind == JsonValueKind.String);

        var second = await Subscribe(client, "eshop-pro");
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);

        Assert.AreEqual(1, maxio.Count("POST /customers.json"));
        Assert.AreEqual(1, maxio.Count("POST /subscriptions.json"));

        var mine = JsonDocument.Parse(await client.GetStringAsync("api/my-subscriptions")).RootElement;
        Assert.AreEqual(1, mine.GetArrayLength());
        Assert.IsTrue(mine[0].GetProperty("liveStateAvailable").GetBoolean());
    }

    [TestMethod]
    public async Task ConcurrentSubscribeNeverCreatesTwoSubscriptions()
    {
        var (client, maxio) = NewClient();
        var results = await Task.WhenAll(Subscribe(client, "eshop-pro"), Subscribe(client, "eshop-pro"), Subscribe(client, "eshop-pro"));
        Assert.AreEqual(1, maxio.Count("POST /subscriptions.json"));
        Assert.AreEqual(1, Array.FindAll(results, r => r.StatusCode == HttpStatusCode.Created).Length);
    }

    [TestMethod]
    public async Task UnknownPlanIsRejectedBeforeAnyMaxioWrite()
    {
        var (client, maxio) = NewClient();
        var r = await Subscribe(client, "not-a-plan");
        Assert.AreEqual(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.AreEqual(0, maxio.Count("POST "));
    }

    [TestMethod]
    public async Task MaxioRefusalIsSurfacedAndReleasesTheClaim()
    {
        var (client, maxio) = NewClient();
        maxio.RejectSubscriptionWith = HttpStatusCode.UnprocessableEntity;
        var r = await Subscribe(client, "eshop-pro");
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, r.StatusCode);

        maxio.RejectSubscriptionWith = null;
        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe(client, "eshop-pro")).StatusCode);
    }

    [TestMethod]
    public async Task DroppedConnectionAfterMaxioActedIsReconciledByReference()
    {
        var (client, maxio) = NewClient();
        maxio.FailSubscriptionCreate = true;
        maxio.SubscriptionActsBeforeFailing = true;

        var r = await Subscribe(client, "eshop-pro");

        Assert.AreEqual(HttpStatusCode.Created, r.StatusCode);
        Assert.AreEqual(1, maxio.Count("POST /subscriptions.json")); // never resent
        Assert.AreEqual(1, maxio.Count("GET /subscriptions/lookup.json"));
    }

    [TestMethod]
    public async Task DroppedConnectionWithNothingFoundLeavesAnUnknownClaimSettledLater()
    {
        var (client, maxio) = NewClient();
        maxio.FailSubscriptionCreate = true;

        var r = await Subscribe(client, "eshop-pro");
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, r.StatusCode);
        Assert.AreEqual(1, maxio.Count("POST /subscriptions.json"));

        // Maxio did act after all: the next request settles the pending claim without a second create.
        maxio.SubscriptionExists = true;
        var again = await Subscribe(client, "eshop-pro");
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        Assert.AreEqual(1, maxio.Count("POST /subscriptions.json"));
    }
}
