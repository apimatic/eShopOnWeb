using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private const string Reference = "eshop-user:demouser@microsoft.com";
    private const int CustomerId = 7;
    private const int SubscriptionId = 555;

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static HttpClient Client(WebApplicationFactory<Program> host, string? token = null)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token ?? ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    /// <summary>A site with two plans and the demo user's customer; no subscriptions yet.</summary>
    private static MaxioStub Site() => new MaxioStub()
        .On(HttpMethod.Get, MaxioStub.Family, HttpStatusCode.OK, MaxioStub.Products(("pro", 29900), ("basic", 2900)))
        .On(HttpMethod.Get, "/customers/lookup.json", HttpStatusCode.OK, MaxioStub.Customer(CustomerId, Reference))
        .On(HttpMethod.Get, "/subscriptions.json", HttpStatusCode.OK, "[]")
        .On(HttpMethod.Get, "/site.json", HttpStatusCode.OK, """{"site":{"id":1,"relationship_invoicing_enabled":true}}""");

    private static async Task<JsonElement> Body(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>(Web);

    [TestMethod]
    public async Task EndpointsRequireAToken()
    {
        using var host = Site().CreateHost();
        var client = host.CreateClient();

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync($"api/subscriptions/{SubscriptionId}/cancel", null)).StatusCode);
    }

    [TestMethod]
    public async Task ListsThePlansOfTheConfiguredFamily()
    {
        var stub = Site();
        using var host = stub.CreateHost();

        var response = await Client(host).GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await Body(response);
        Assert.IsTrue(body.GetProperty("isComplete").GetBoolean());
        CollectionAssert.AreEqual(new[] { "pro", "basic" },
            body.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString()).ToArray());
        Assert.AreEqual(299m, body.GetProperty("plans")[0].GetProperty("price").GetDecimal());
        Assert.IsTrue(stub.Requests.Single(r => r.Path == MaxioStub.Family).Query.Contains("per_page=200"));
    }

    [TestMethod]
    public async Task SubscribeCreatesTheCustomerAndOneInvoicedSubscription()
    {
        var stub = Site()
            .On(HttpMethod.Get, "/customers/lookup.json", HttpStatusCode.NotFound, "")
            .On(HttpMethod.Post, "/customers.json", HttpStatusCode.Created, MaxioStub.Customer(CustomerId, Reference))
            .On(HttpMethod.Post, "/subscriptions.json", HttpStatusCode.Created, MaxioStub.SubscriptionJson(SubscriptionId, CustomerId, "pro", "active"));
        using var host = stub.CreateHost();

        var response = await Client(host).PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" });

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var subscription = (await Body(response)).GetProperty("subscription");
        Assert.AreEqual(SubscriptionId, subscription.GetProperty("id").GetInt32());
        Assert.AreEqual("pro", subscription.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual(299m, subscription.GetProperty("price").GetDecimal());
        Assert.AreEqual(DateTimeOffset.Parse("2027-01-30T10:00:00-05:00"), subscription.GetProperty("nextBillingAt").GetDateTimeOffset());

        Assert.AreEqual(1, stub.Count(HttpMethod.Post, "/customers.json"));
        StringAssert.Contains(stub.Requests.Single(r => r.Path == "/customers.json").Body, $"\"reference\":\"{Reference}\"");
        Assert.AreEqual(1, stub.Count(HttpMethod.Post, "/subscriptions.json"));
        var sent = stub.Requests.Single(r => r.Method == HttpMethod.Post && r.Path == "/subscriptions.json").Body!;
        StringAssert.Contains(sent, "\"product_handle\":\"pro\"");
        StringAssert.Contains(sent, $"\"customer_id\":{CustomerId}");
        StringAssert.Contains(sent, "\"payment_collection_method\":\"remittance\"");
    }

    [TestMethod]
    public async Task RepeatedSubscribeReturnsTheLiveSubscriptionWithoutCreating()
    {
        var stub = Site()
            .On(HttpMethod.Get, "/subscriptions.json", HttpStatusCode.OK,
                MaxioStub.SubscriptionList(MaxioStub.SubscriptionJson(SubscriptionId, CustomerId, "pro", "active")));
        using var host = stub.CreateHost();
        var client = Client(host);

        var responses = await Task.WhenAll(
            client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" }),
            client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" }));

        Assert.IsTrue(responses.All(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(0, stub.Count(HttpMethod.Post, "/subscriptions.json"));
        Assert.AreEqual(0, stub.Count(HttpMethod.Post, "/customers.json"));
    }

    [TestMethod]
    public async Task SubscribeToAPlanOutsideTheFamilyIsRejectedBeforeAnyWrite()
    {
        var stub = Site();
        using var host = stub.CreateHost();

        var response = await Client(host).PostAsJsonAsync("api/subscriptions", new { planHandle = "not-offered" });

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.IsFalse(stub.Requests.Any(r => r.Method != HttpMethod.Get));
    }

    [TestMethod]
    public async Task SubscribeWhoseConnectionDropsIsConfirmedByTheFollowUpRead()
    {
        var listCalls = 0;
        var stub = Site()
            .On(HttpMethod.Post, "/subscriptions.json", _ => throw new HttpRequestException("connection reset"))
            .On(HttpMethod.Get, "/subscriptions.json", _ => MaxioStub.Json(HttpStatusCode.OK, ++listCalls == 1
                ? "[]"
                : MaxioStub.SubscriptionList(MaxioStub.SubscriptionJson(SubscriptionId, CustomerId, "pro", "active"))));
        using var host = stub.CreateHost();

        var response = await Client(host).PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" });

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, stub.Count(HttpMethod.Post, "/subscriptions.json"), "a write is never resent");
    }

    [TestMethod]
    public async Task SubscribeWithAnUnconfirmedOutcomeAnswers504()
    {
        var stub = Site()
            .On(HttpMethod.Post, "/subscriptions.json", _ => throw new HttpRequestException("connection reset"));
        using var host = stub.CreateHost();

        var response = await Client(host).PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" });

        Assert.AreEqual(HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.AreEqual(1, stub.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task ProviderRefusalStandsAsA422WithItsReasons()
    {
        var stub = Site()
            .On(HttpMethod.Post, "/subscriptions.json", HttpStatusCode.UnprocessableEntity, """{"errors":["Product is archived"]}""");
        using var host = stub.CreateHost();

        var response = await Client(host).PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" });

        Assert.AreEqual((HttpStatusCode)422, response.StatusCode);
        Assert.AreEqual("Product is archived", (await Body(response)).GetProperty("errors")[0].GetString());
        Assert.AreEqual(1, stub.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task SwitchMovesAnOwnedSubscriptionOnce()
    {
        var stub = Site()
            .On(HttpMethod.Get, "/subscriptions.json", HttpStatusCode.OK,
                MaxioStub.SubscriptionList(MaxioStub.SubscriptionJson(SubscriptionId, CustomerId, "pro", "active")))
            .On(HttpMethod.Put, $"/subscriptions/{SubscriptionId}.json", HttpStatusCode.OK,
                MaxioStub.SubscriptionJson(SubscriptionId, CustomerId, "basic", "active", 2900));
        using var host = stub.CreateHost();

        var response = await Client(host).PostAsJsonAsync($"api/subscriptions/{SubscriptionId}/switch", new { planHandle = "basic" });

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("basic", (await Body(response)).GetProperty("subscription").GetProperty("planHandle").GetString());
        Assert.AreEqual(1, stub.Count(HttpMethod.Put, $"/subscriptions/{SubscriptionId}.json"));
        var sent = stub.Requests.Single(r => r.Method == HttpMethod.Put).Body!;
        StringAssert.Contains(sent, "\"product_handle\":\"basic\"");
        Assert.IsFalse(sent.Contains("product_change_delayed"));
    }

    [TestMethod]
    public async Task SwitchOrCancelOfASubscriptionTheCallerDoesNotOwnIs404()
    {
        var stub = Site()
            .On(HttpMethod.Get, "/subscriptions.json", HttpStatusCode.OK,
                MaxioStub.SubscriptionList(MaxioStub.SubscriptionJson(SubscriptionId, CustomerId, "pro", "active")));
        using var host = stub.CreateHost();
        var client = Client(host);

        var switched = await client.PostAsJsonAsync("api/subscriptions/999/switch", new { planHandle = "basic" });
        var canceled = await client.PostAsync("api/subscriptions/999/cancel", null);

        Assert.AreEqual(HttpStatusCode.NotFound, switched.StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, canceled.StatusCode);
        Assert.IsFalse(stub.Requests.Any(r => r.Method != HttpMethod.Get));
    }

    [TestMethod]
    public async Task CancelOfAnAlreadyCanceledSubscriptionSendsNothing()
    {
        var stub = Site()
            .On(HttpMethod.Get, "/subscriptions.json", HttpStatusCode.OK,
                MaxioStub.SubscriptionList(MaxioStub.SubscriptionJson(SubscriptionId, CustomerId, "pro", "canceled")));
        using var host = stub.CreateHost();

        var response = await Client(host).PostAsync($"api/subscriptions/{SubscriptionId}/cancel", null);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsFalse((await Body(response)).GetProperty("changed").GetBoolean());
        Assert.AreEqual(0, stub.Count(HttpMethod.Delete, $"/subscriptions/{SubscriptionId}.json"));
    }

    [TestMethod]
    public async Task CancelRefusedAsAlreadyCanceledIsConfirmedByARead()
    {
        var stub = Site()
            .On(HttpMethod.Get, "/subscriptions.json", HttpStatusCode.OK,
                MaxioStub.SubscriptionList(MaxioStub.SubscriptionJson(SubscriptionId, CustomerId, "pro", "active")))
            .On(HttpMethod.Delete, $"/subscriptions/{SubscriptionId}.json", HttpStatusCode.UnprocessableEntity,
                """{"errors":["The subscription is already canceled"]}""")
            .On(HttpMethod.Get, $"/subscriptions/{SubscriptionId}.json", HttpStatusCode.OK,
                MaxioStub.SubscriptionJson(SubscriptionId, CustomerId, "pro", "canceled"));
        using var host = stub.CreateHost();

        var response = await Client(host).PostAsync($"api/subscriptions/{SubscriptionId}/cancel", null);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("canceled", (await Body(response)).GetProperty("subscription").GetProperty("state").GetString());
        Assert.AreEqual(1, stub.Count(HttpMethod.Delete, $"/subscriptions/{SubscriptionId}.json"));
    }

    [TestMethod]
    public async Task MySubscriptionsIsEmptyForAShopperWithoutACustomer()
    {
        var stub = Site().On(HttpMethod.Get, "/customers/lookup.json", HttpStatusCode.NotFound, "");
        using var host = stub.CreateHost();

        var response = await Client(host).GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(0, (await Body(response)).GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(0, stub.Count(HttpMethod.Post, "/customers.json"), "reads never create a customer");
    }

    [TestMethod]
    public void SettingsValidationNamesEveryMissingKey()
    {
        var result = new MaxioSettingsValidator().Validate(null, new MaxioSettings());

        Assert.IsTrue(result.Failed);
        StringAssert.Contains(result.FailureMessage, "Maxio:ApiKey");
        StringAssert.Contains(result.FailureMessage, "Maxio:ProductFamilyHandle");
        StringAssert.Contains(result.FailureMessage, "Maxio:Subdomain");
    }

    [TestMethod]
    public void SettingsValidationAcceptsABaseUrlInsteadOfASubdomainAndRejectsAMalformedOne()
    {
        var validator = new MaxioSettingsValidator();

        Assert.IsTrue(validator.Validate(null, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "https://proxy.example" }).Succeeded);
        Assert.IsTrue(validator.Validate(null, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "not a url" }).Failed);
        Assert.IsTrue(validator.Validate(null, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", Subdomain = "https://x.chargify.com" }).Failed);
    }

    [TestMethod]
    public void HostRefusesToStartWithoutAnApiKey()
    {
        using var host = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(b => b.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?> { ["Maxio:ApiKey"] = " " })));

        var ex = Assert.ThrowsException<OptionsValidationException>(() => host.CreateClient());
        StringAssert.Contains(ex.Message, "Maxio:ApiKey");
    }
}
