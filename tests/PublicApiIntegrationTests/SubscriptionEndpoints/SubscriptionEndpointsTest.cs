using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed class Harness : IDisposable
    {
        private readonly WebApplicationFactory<Program> _factory;

        public Harness(FakeMaxio maxio, IDictionary<string, string?>? settings = null)
        {
            Maxio = maxio;
            var config = new Dictionary<string, string?>
            {
                ["Maxio:ApiKey"] = "test-key",
                ["Maxio:Subdomain"] = "test-site",
                ["Maxio:ProductFamilyHandle"] = maxio.FamilyHandle,
                ["Maxio:BaseUrl"] = "",
            };
            foreach (var pair in settings ?? new Dictionary<string, string?>())
            {
                config[pair.Key] = pair.Value;
            }

            _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(config));
                builder.ConfigureTestServices(services =>
                    services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                        .ConfigurePrimaryHttpMessageHandler(() => maxio));
            });
        }

        public FakeMaxio Maxio { get; }

        public HttpClient ClientFor(string userName)
        {
            var client = _factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetUserToken(userName));
            return client;
        }

        public HttpClient Anonymous() => _factory.CreateClient();

        public void Dispose() => _factory.Dispose();
    }

    private static StringContent Body(object value) =>
        new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    private static async Task<JsonElement> ReadJson(HttpResponseMessage response) =>
        JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync(), Json);

    private static async Task<int> Subscribe(HttpClient client, string plan)
    {
        var response = await client.PostAsync("api/subscriptions", Body(new { planHandle = plan }));
        Assert.IsTrue(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await ReadJson(response)).GetProperty("subscription").GetProperty("id").GetInt32();
    }

    [TestMethod]
    public async Task RequiresAToken()
    {
        using var h = new Harness(new FakeMaxio());
        var client = h.Anonymous();

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/subscriptions", Body(new { planHandle = "pro" }))).StatusCode);
        Assert.AreEqual(0, h.Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsActivePlansOfTheConfiguredFamily()
    {
        using var h = new Harness(new FakeMaxio());
        var response = await h.ClientFor("shopper@example.com").GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var json = await ReadJson(response);
        var handles = json.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString()).ToList();
        CollectionAssert.AreEquivalent(new[] { "pro", "basic" }, handles);
        Assert.IsTrue(json.GetProperty("isComplete").GetBoolean());
        Assert.IsTrue(h.Maxio.Hosts.All(host => host == "test-site.chargify.com"), "host derived from Maxio:Subdomain");
        var pro = json.GetProperty("plans").EnumerateArray().Single(p => p.GetProperty("handle").GetString() == "pro");
        Assert.AreEqual(299m, pro.GetProperty("price").GetDecimal());
    }

    [TestMethod]
    public async Task MisconfiguredFamilyIsReportedAs503()
    {
        using var h = new Harness(new FakeMaxio(), new Dictionary<string, string?> { ["Maxio:ProductFamilyHandle"] = "no-such-family" });
        var response = await h.ClientFor("shopper@example.com").GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribeCreatesCustomerAndSubscriptionOnce_EvenWhenRequestsRace()
    {
        using var h = new Harness(new FakeMaxio());
        var client = h.ClientFor("racer@example.com");

        var responses = await Task.WhenAll(Enumerable.Range(0, 3)
            .Select(_ => client.PostAsync("api/subscriptions", Body(new { planHandle = "pro" }))));

        CollectionAssert.AreEquivalent(
            new[] { HttpStatusCode.Created, HttpStatusCode.OK, HttpStatusCode.OK },
            responses.Select(r => r.StatusCode).ToArray());
        var ids = new HashSet<int>();
        foreach (var r in responses)
        {
            var sub = (await ReadJson(r)).GetProperty("subscription");
            ids.Add(sub.GetProperty("id").GetInt32());
            Assert.AreEqual("pro", sub.GetProperty("planHandle").GetString());
            Assert.AreEqual("active", sub.GetProperty("state").GetString());
            Assert.AreEqual(299m, sub.GetProperty("price").GetDecimal());
            Assert.AreNotEqual(JsonValueKind.Null, sub.GetProperty("nextBillingAt").ValueKind);
        }

        Assert.AreEqual(1, ids.Count);
        Assert.AreEqual(1, h.Maxio.CustomerCount);
        Assert.AreEqual(1, h.Maxio.Count(HttpMethod.Post, "^/customers.json$"));
        Assert.AreEqual(1, h.Maxio.Count(HttpMethod.Post, "^/subscriptions.json$"));
        Assert.AreEqual(1, h.Maxio.SubscriptionsFor("racer@example.com").Count);

        var sent = h.Maxio.Requests.Single(r => r.Method == HttpMethod.Post && r.Path == "/subscriptions.json").Body!;
        StringAssert.Contains(sent, "\"payment_collection_method\":\"remittance\"");
        StringAssert.Contains(sent, "\"product_handle\":\"pro\"");
    }

    [TestMethod]
    public async Task StatementBasedSiteSubscribesWithInvoiceCollection()
    {
        using var h = new Harness(new FakeMaxio(relationshipInvoicing: false));
        await Subscribe(h.ClientFor("statement@example.com"), "basic");

        var sent = h.Maxio.Requests.Single(r => r.Method == HttpMethod.Post && r.Path == "/subscriptions.json").Body!;
        StringAssert.Contains(sent, "\"payment_collection_method\":\"invoice\"");
    }

    [TestMethod]
    public async Task SubscribeToAnUnknownPlanIs400AndWritesNothing()
    {
        using var h = new Harness(new FakeMaxio());
        var client = h.ClientFor("shopper@example.com");

        var unknown = await client.PostAsync("api/subscriptions", Body(new { planHandle = "retired" }));
        var missing = await client.PostAsync("api/subscriptions", Body(new { }));

        Assert.AreEqual(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.AreEqual(0, h.Maxio.Requests.Count(r => r.Method != HttpMethod.Get));
    }

    [TestMethod]
    public async Task SubscribeAfterADroppedConnectionWhereMaxioActed_ReconcilesToSuccess()
    {
        using var h = new Harness(new FakeMaxio());
        var client = h.ClientFor("dropped@example.com");
        h.Maxio.FailNext("POST /subscriptions.json", FakeMaxio.Fault.DropAfterActing);

        var response = await client.PostAsync("api/subscriptions", Body(new { planHandle = "pro" }));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        Assert.AreEqual(1, h.Maxio.Count(HttpMethod.Post, "^/subscriptions.json$"), "the write must not be re-sent");
        Assert.AreEqual(1, h.Maxio.SubscriptionsFor("dropped@example.com").Count);
    }

    [TestMethod]
    public async Task SubscribeAfterADroppedConnectionWhereMaxioDidNotAct_Is504OutcomeUnknown_AndARetrySucceeds()
    {
        using var h = new Harness(new FakeMaxio());
        var client = h.ClientFor("lost@example.com");
        h.Maxio.FailNext("POST /subscriptions.json", FakeMaxio.Fault.DropBeforeActing);

        var response = await client.PostAsync("api/subscriptions", Body(new { planHandle = "pro" }));

        Assert.AreEqual(HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.IsTrue((await ReadJson(response)).GetProperty("outcomeUnknown").GetBoolean());
        Assert.AreEqual(1, h.Maxio.Count(HttpMethod.Post, "^/subscriptions.json$"), "the write must not be re-sent");
        Assert.AreEqual(0, h.Maxio.SubscriptionsFor("lost@example.com").Count);

        await Subscribe(client, "pro");
        Assert.AreEqual(1, h.Maxio.SubscriptionsFor("lost@example.com").Count);
    }

    [TestMethod]
    public async Task WritesAreNeverResentOnProviderErrors()
    {
        using var h = new Harness(new FakeMaxio());
        var client = h.ClientFor("errors@example.com");

        h.Maxio.FailNext("POST /subscriptions.json", FakeMaxio.Fault.ServiceUnavailable);
        var create = await client.PostAsync("api/subscriptions", Body(new { planHandle = "pro" }));
        Assert.AreEqual(HttpStatusCode.BadGateway, create.StatusCode);
        Assert.AreEqual(1, h.Maxio.Count(HttpMethod.Post, "^/subscriptions.json$"), "a 503 on POST is not retried");

        var id = await Subscribe(client, "pro");

        h.Maxio.FailNext($"DELETE /subscriptions/{id}.json", FakeMaxio.Fault.InternalServerError);
        var cancel = await client.PostAsync($"api/subscriptions/{id}/cancel", null);
        Assert.AreEqual(HttpStatusCode.BadGateway, cancel.StatusCode);
        Assert.AreEqual(1, h.Maxio.Count(HttpMethod.Delete, $"^/subscriptions/{id}.json$"), "a 500 on DELETE is not retried");
    }

    [TestMethod]
    public async Task MaxioRefusalIs422WithItsErrors()
    {
        using var h = new Harness(new FakeMaxio());
        var client = h.ClientFor("refused@example.com");
        h.Maxio.FailNext("POST /subscriptions.json", FakeMaxio.Fault.Unprocessable);

        var response = await client.PostAsync("api/subscriptions", Body(new { planHandle = "pro" }));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var errors = (await ReadJson(response)).GetProperty("errors").EnumerateArray().Select(e => e.GetString()).ToList();
        CollectionAssert.Contains(errors, "Injected refusal");
    }

    [TestMethod]
    public async Task MySubscriptionsForANewShopperIsEmptyAndCreatesNoCustomer()
    {
        using var h = new Harness(new FakeMaxio());
        var response = await h.ClientFor("newbie@example.com").GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(0, (await ReadJson(response)).GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(0, h.Maxio.CustomerCount);
    }

    [TestMethod]
    public async Task SwitchMovesThePlan_AndARepeatChangesNothing()
    {
        using var h = new Harness(new FakeMaxio());
        var client = h.ClientFor("switcher@example.com");
        var id = await Subscribe(client, "pro");

        var responses = await Task.WhenAll(Enumerable.Range(0, 2)
            .Select(_ => client.PostAsync($"api/subscriptions/{id}/switch", Body(new { planHandle = "basic" }))));

        foreach (var r in responses)
        {
            Assert.AreEqual(HttpStatusCode.OK, r.StatusCode);
            Assert.AreEqual("basic", (await ReadJson(r)).GetProperty("subscription").GetProperty("planHandle").GetString());
        }

        CollectionAssert.AreEquivalent(new[] { true, false },
            await Task.WhenAll(responses.Select(async r => (await ReadJson(r)).GetProperty("changed").GetBoolean())));
        Assert.AreEqual(1, h.Maxio.Count(HttpMethod.Post, $"^/subscriptions/{id}/migrations.json$"));

        var mine = await ReadJson(await client.GetAsync("api/my-subscriptions"));
        Assert.AreEqual("basic", mine.GetProperty("subscriptions")[0].GetProperty("planHandle").GetString());
    }

    [TestMethod]
    public async Task SwitchAfterADroppedConnectionWhereMaxioActed_ReconcilesToSuccess()
    {
        using var h = new Harness(new FakeMaxio());
        var client = h.ClientFor("switchdrop@example.com");
        var id = await Subscribe(client, "pro");
        h.Maxio.FailNext($"POST /subscriptions/{id}/migrations.json", FakeMaxio.Fault.DropAfterActing);

        var response = await client.PostAsync($"api/subscriptions/{id}/switch", Body(new { planHandle = "basic" }));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        Assert.AreEqual(1, h.Maxio.Count(HttpMethod.Post, $"^/subscriptions/{id}/migrations.json$"));
    }

    [TestMethod]
    public async Task CancelEndsTheSubscription_RepeatChangesNothing_AndResubscribeCreatesANewOne()
    {
        using var h = new Harness(new FakeMaxio());
        var client = h.ClientFor("canceler@example.com");
        var id = await Subscribe(client, "pro");

        var responses = await Task.WhenAll(Enumerable.Range(0, 2)
            .Select(_ => client.PostAsync($"api/subscriptions/{id}/cancel", null)));

        foreach (var r in responses)
        {
            Assert.AreEqual(HttpStatusCode.OK, r.StatusCode);
            var sub = (await ReadJson(r)).GetProperty("subscription");
            Assert.AreEqual("canceled", sub.GetProperty("state").GetString());
            Assert.IsFalse(sub.GetProperty("isActive").GetBoolean());
        }

        Assert.AreEqual(1, h.Maxio.Count(HttpMethod.Delete, $"^/subscriptions/{id}.json$"));

        var switchCanceled = await client.PostAsync($"api/subscriptions/{id}/switch", Body(new { planHandle = "basic" }));
        Assert.AreEqual(HttpStatusCode.Conflict, switchCanceled.StatusCode);

        var newId = await Subscribe(client, "pro");
        Assert.AreNotEqual(id, newId);
        Assert.AreEqual(2, h.Maxio.SubscriptionsFor("canceler@example.com").Count);
    }

    [TestMethod]
    public async Task AnotherShoppersSubscriptionIsNotFound_AndUntouched()
    {
        using var h = new Harness(new FakeMaxio());
        var id = await Subscribe(h.ClientFor("owner@example.com"), "pro");
        var intruder = h.ClientFor("intruder@example.com");
        await Subscribe(intruder, "basic");

        var cancel = await intruder.PostAsync($"api/subscriptions/{id}/cancel", null);
        var change = await intruder.PostAsync($"api/subscriptions/{id}/switch", Body(new { planHandle = "basic" }));

        Assert.AreEqual(HttpStatusCode.NotFound, cancel.StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, change.StatusCode);
        Assert.AreEqual(0, h.Maxio.Count(HttpMethod.Delete, ".*"));
        Assert.AreEqual(0, h.Maxio.Count(HttpMethod.Post, "migrations"));
    }

    [TestMethod]
    public async Task BaseUrlOverrideIsUsedVerbatim()
    {
        using var h = new Harness(new FakeMaxio(),
            new Dictionary<string, string?> { ["Maxio:BaseUrl"] = "https://billing-proxy.example.test", ["Maxio:Subdomain"] = "" });
        var response = await h.ClientFor("proxy@example.com").GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsTrue(h.Maxio.Hosts.Count > 0);
        Assert.IsTrue(h.Maxio.Hosts.All(host => host == "billing-proxy.example.test"));
    }

    [TestMethod]
    public void HostRefusesToStartWithoutAnApiKey()
    {
        using var h = new Harness(new FakeMaxio(), new Dictionary<string, string?> { ["Maxio:ApiKey"] = "" });

        var ex = Assert.ThrowsException<Microsoft.Extensions.Options.OptionsValidationException>(() => h.Anonymous());
        StringAssert.Contains(ex.Message, "Maxio:ApiKey");
    }
}
