using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private const string DemoUserReference = "demouser@microsoft.com";

    private static (HttpClient Client, FakeMaxio Maxio, WebApplicationFactory<Program> Factory) CreateApp(bool authenticated = true)
    {
        var maxio = new FakeMaxio();
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => maxio)));

        var client = factory.CreateClient();
        if (authenticated)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return (client, maxio, factory);
    }

    private static StringContent Body(object value) =>
        new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    private static async Task<JsonElement> ReadJson(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [TestMethod]
    public async Task PlansRequireAuthentication()
    {
        var (client, maxio, factory) = CreateApp(authenticated: false);
        using var _ = factory;

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, maxio.Calls.Count);
    }

    [TestMethod]
    public async Task PlansListsNonArchivedProductsOfConfiguredFamily()
    {
        var (client, maxio, factory) = CreateApp();
        using var _ = factory;

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var json = await ReadJson(response);
        var handles = json.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString()).ToArray();
        CollectionAssert.AreEquivalent(new[] { "pro-plan", "basic-plan" }, handles);
        Assert.AreEqual(299m, json.GetProperty("plans")[0].GetProperty("price").GetDecimal());
        Assert.IsFalse(json.GetProperty("truncated").GetBoolean());
        Assert.AreEqual(1, maxio.Count("GET /product_families/handle%3Atest-family/products.json"));
    }

    [TestMethod]
    public async Task SubscribeDoubleClickCreatesOneCustomerAndOneSubscription()
    {
        var (client, maxio, factory) = CreateApp();
        using var _ = factory;

        var first = client.PostAsync("api/subscriptions", Body(new { planHandle = "pro-plan" }));
        var second = client.PostAsync("api/subscriptions", Body(new { planHandle = "pro-plan" }));
        var responses = await Task.WhenAll(first, second);

        var statuses = responses.Select(r => r.StatusCode).OrderBy(s => s).ToArray();
        CollectionAssert.AreEqual(new[] { HttpStatusCode.OK, HttpStatusCode.Created }, statuses);
        Assert.AreEqual(1, maxio.Count("POST /customers.json"));
        Assert.AreEqual(1, maxio.Count("POST /subscriptions.json"));
        Assert.AreEqual(DemoUserReference, maxio.CustomerReference);
        Assert.AreEqual("remittance", maxio.LastCollectionMethod);

        var created = await ReadJson(responses.Single(r => r.StatusCode == HttpStatusCode.Created));
        var subscription = created.GetProperty("subscription");
        Assert.AreEqual("pro-plan", subscription.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual(299m, subscription.GetProperty("price").GetDecimal());
        Assert.AreNotEqual(JsonValueKind.Null, subscription.GetProperty("nextBillingAt").ValueKind);

        // A later repeat is answered from what is already there.
        var third = await client.PostAsync("api/subscriptions", Body(new { planHandle = "pro-plan" }));
        Assert.AreEqual(HttpStatusCode.OK, third.StatusCode);
        Assert.AreEqual(1, maxio.Count("POST /subscriptions.json"));

        var mine = await ReadJson(await client.GetAsync("api/my-subscriptions"));
        Assert.AreEqual(1, mine.GetProperty("subscriptions").GetArrayLength());
    }

    [TestMethod]
    public async Task SubscribeAfterCancelCreatesNewSubscription()
    {
        var (client, maxio, factory) = CreateApp();
        using var _ = factory;
        maxio.CustomerReference = DemoUserReference;
        var oldId = maxio.AddSubscription("pro-plan", state: "canceled");

        var response = await client.PostAsync("api/subscriptions", Body(new { planHandle = "pro-plan" }));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var id = (await ReadJson(response)).GetProperty("subscription").GetProperty("id").GetInt32();
        Assert.AreNotEqual(oldId, id);
        Assert.AreEqual(0, maxio.Count("POST /customers.json"));
    }

    [TestMethod]
    public async Task SubscribeRejectsPlanOutsideTheFamilyWithoutWriting()
    {
        var (client, maxio, factory) = CreateApp();
        using var _ = factory;

        var unknown = await client.PostAsync("api/subscriptions", Body(new { planHandle = "not-offered" }));
        var archived = await client.PostAsync("api/subscriptions", Body(new { planHandle = "old-plan" }));
        var missing = await client.PostAsync("api/subscriptions", Body(new { }));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, unknown.StatusCode);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, archived.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.AreEqual(0, maxio.Calls.Count(c => c.StartsWith("POST") || c.StartsWith("DELETE")));
    }

    [TestMethod]
    public async Task SubscribeDroppedConnectionAfterCreateReconcilesToSuccessWithoutResending()
    {
        var (client, maxio, factory) = CreateApp();
        using var _ = factory;
        maxio.DropNextCreateAfterApplying = true;

        var response = await client.PostAsync("api/subscriptions", Body(new { planHandle = "basic-plan" }));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, maxio.Count("POST /subscriptions.json"));
    }

    [TestMethod]
    public async Task SubscribeDroppedConnectionWithNothingCreatedReportsUnknownOutcome()
    {
        var (client, maxio, factory) = CreateApp();
        using var _ = factory;
        maxio.DropNextCreateBeforeApplying = true;

        var response = await client.PostAsync("api/subscriptions", Body(new { planHandle = "basic-plan" }));

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "could not be verified");
        Assert.AreEqual(1, maxio.Count("POST /subscriptions.json"));
    }

    [TestMethod]
    public async Task SubscribeProviderRefusalIsPassedThroughAsUnprocessable()
    {
        var (client, maxio, factory) = CreateApp();
        using var _ = factory;
        maxio.RejectNextCreateWith = "No payment method was on file for the $29.00 balance";

        var response = await client.PostAsync("api/subscriptions", Body(new { planHandle = "basic-plan" }));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "No payment method was on file");
        Assert.AreEqual(1, maxio.Count("POST /subscriptions.json"));
    }

    [TestMethod]
    public async Task MySubscriptionsForShopperWithoutCustomerIsEmptyAndCreatesNothing()
    {
        var (client, maxio, factory) = CreateApp();
        using var _ = factory;

        var response = await client.GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(0, (await ReadJson(response)).GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(0, maxio.Count("POST /customers.json"));
    }

    [TestMethod]
    public async Task SwitchMovesSubscriptionToNewPlanAndRepeatIsNoOp()
    {
        var (client, maxio, factory) = CreateApp();
        using var _ = factory;
        maxio.CustomerReference = DemoUserReference;
        var id = maxio.AddSubscription("pro-plan");

        var responses = await Task.WhenAll(
            client.PostAsync($"api/subscriptions/{id}/switch", Body(new { planHandle = "basic-plan" })),
            client.PostAsync($"api/subscriptions/{id}/switch", Body(new { planHandle = "basic-plan" })));

        Assert.IsTrue(responses.All(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, maxio.Count($"POST /subscriptions/{id}/migrations.json"));
        foreach (var r in responses)
            Assert.AreEqual("basic-plan", (await ReadJson(r)).GetProperty("subscription").GetProperty("planHandle").GetString());
    }

    [TestMethod]
    public async Task SwitchOrCancelOfSubscriptionNotOwnedByCallerIsNotFound()
    {
        var (client, maxio, factory) = CreateApp();
        using var _ = factory;
        maxio.CustomerReference = DemoUserReference;
        maxio.AddSubscription("pro-plan");

        var switched = await client.PostAsync("api/subscriptions/123456/switch", Body(new { planHandle = "basic-plan" }));
        var canceled = await client.PostAsync("api/subscriptions/123456/cancel", null);

        Assert.AreEqual(HttpStatusCode.NotFound, switched.StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, canceled.StatusCode);
        Assert.AreEqual(0, maxio.Calls.Count(c => c.StartsWith("POST /subscriptions/") || c.StartsWith("DELETE")));
    }

    [TestMethod]
    public async Task CancelEndsSubscriptionOnceAndRepeatReturnsCanceled()
    {
        var (client, maxio, factory) = CreateApp();
        using var _ = factory;
        maxio.CustomerReference = DemoUserReference;
        var id = maxio.AddSubscription("pro-plan");

        var responses = await Task.WhenAll(
            client.PostAsync($"api/subscriptions/{id}/cancel", null),
            client.PostAsync($"api/subscriptions/{id}/cancel", null));
        var again = await client.PostAsync($"api/subscriptions/{id}/cancel", null);

        Assert.IsTrue(responses.Append(again).All(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, maxio.Count($"DELETE /subscriptions/{id}.json"));
        var json = await ReadJson(again);
        Assert.AreEqual("canceled", json.GetProperty("subscription").GetProperty("state").GetString());
        Assert.IsFalse(json.GetProperty("subscription").GetProperty("isActive").GetBoolean());
    }
}
