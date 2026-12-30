using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>The subscription HTTP endpoints end to end, with Maxio replaced by <see cref="FakeMaxio"/> at the SDK's HttpClient.</summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static (HttpClient Client, FakeMaxio Maxio, WebApplicationFactory<Program> Factory) Create(string? token = null)
    {
        var maxio = new FakeMaxio();
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => maxio)));
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token ?? ApiTokenHelper.GetNormalUserToken());
        return (client, maxio, factory);
    }

    private static StringContent Body(object value) => new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    private static async Task<T> Read<T>(HttpResponseMessage response) =>
        JsonSerializer.Deserialize<T>(await response.Content.ReadAsStringAsync(), Json)!;

    [TestMethod]
    public async Task EndpointsRequireAToken()
    {
        var (client, _, factory) = Create();
        using var _f = factory;
        client.DefaultRequestHeaders.Authorization = null;

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/subscriptions", Body(new { planHandle = "eshop-pro" }))).StatusCode);
    }

    [TestMethod]
    public async Task ListsPlans()
    {
        var (client, _, factory) = Create();
        using var _f = factory;

        var response = await client.GetAsync("api/subscription-plans");

        response.EnsureSuccessStatusCode();
        var model = await Read<ListSubscriptionPlansResponse>(response);
        CollectionAssert.AreEquivalent(new[] { "eshop-pro", "basic-plan" }, model.Plans.Select(p => p.Handle).ToArray());
        Assert.AreEqual(299m, model.Plans.Single(p => p.Handle == "eshop-pro").Price);
        Assert.IsFalse(model.Truncated);
    }

    [TestMethod]
    public async Task SubscribeSwitchCancelHappyPath()
    {
        var (client, maxio, factory) = Create();
        using var _f = factory;

        var created = await client.PostAsync("api/subscriptions", Body(new { planHandle = "eshop-pro" }));
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var sub = (await Read<SubscriptionWriteResponse>(created)).Subscription;
        Assert.AreEqual("eshop-pro", sub.PlanHandle);
        Assert.AreEqual(299m, sub.Price);
        Assert.AreEqual("active", sub.State);
        Assert.IsNotNull(sub.NextBillingAt);
        Assert.AreEqual("demouser@microsoft.com", maxio.Customers.Keys.Single());

        var repeat = await client.PostAsync("api/subscriptions", Body(new { planHandle = "eshop-pro" }));
        Assert.AreEqual(HttpStatusCode.OK, repeat.StatusCode);
        Assert.AreEqual("AlreadyInEffect", (await Read<SubscriptionWriteResponse>(repeat)).Outcome);

        var mine = await Read<ListMySubscriptionsResponse>(await client.GetAsync("api/my-subscriptions"));
        Assert.AreEqual(sub.SubscriptionId, mine.Subscriptions.Single().SubscriptionId);

        var switched = await client.PostAsync($"api/subscriptions/{sub.SubscriptionId}/switch", Body(new { planHandle = "basic-plan" }));
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode);
        Assert.AreEqual("basic-plan", (await Read<SubscriptionWriteResponse>(switched)).Subscription.PlanHandle);

        var canceled = await client.PostAsync($"api/subscriptions/{sub.SubscriptionId}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, canceled.StatusCode);
        var canceledSub = (await Read<SubscriptionWriteResponse>(canceled)).Subscription;
        Assert.AreEqual("canceled", canceledSub.State);
        Assert.IsFalse(canceledSub.IsActive);

        Assert.AreEqual(1, maxio.Count("POST", "/subscriptions.json"));
        Assert.AreEqual(1, maxio.Count("POST", "/customers.json"));
    }

    [TestMethod]
    public async Task UnknownPlanIsABadRequest()
    {
        var (client, maxio, factory) = Create();
        using var _f = factory;

        var response = await client.PostAsync("api/subscriptions", Body(new { planHandle = "no-such-plan" }));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, maxio.Requests.Count(r => r.Method != HttpMethod.Get));
    }

    [TestMethod]
    public async Task MissingPlanIsABadRequest()
    {
        var (client, _, factory) = Create();
        using var _f = factory;

        var response = await client.PostAsync("api/subscriptions", Body(new { }));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task NonNumericSubscriptionIdIsABadRequest()
    {
        var (client, maxio, factory) = Create();
        using var _f = factory;

        var response = await client.PostAsync("api/subscriptions/abc/cancel", null);

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, maxio.Requests.Count);
    }

    [TestMethod]
    public async Task SomeoneElsesSubscriptionIsNotFound()
    {
        var (client, maxio, factory) = Create();
        using var _f = factory;
        var otherCustomer = maxio.AddCustomer("admin@microsoft.com");
        var otherSubscription = maxio.AddSubscription(otherCustomer, "eshop-pro", "active");

        var cancel = await client.PostAsync($"api/subscriptions/{otherSubscription}/cancel", null);
        var change = await client.PostAsync($"api/subscriptions/{otherSubscription}/switch", Body(new { planHandle = "basic-plan" }));

        Assert.AreEqual(HttpStatusCode.NotFound, cancel.StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, change.StatusCode);
        Assert.AreEqual("active", maxio.Subscriptions[otherSubscription].State);
        Assert.AreEqual("eshop-pro", maxio.Subscriptions[otherSubscription].ProductHandle);
    }

    [TestMethod]
    public async Task ProviderRejectionIsReturnedAs422WithItsErrors()
    {
        var (client, maxio, factory) = Create();
        using var _f = factory;
        maxio.Failures["POST /subscriptions.json"] = FakeMaxio.Failure.Reject422;

        var response = await client.PostAsync("api/subscriptions", Body(new { planHandle = "eshop-pro" }));

        Assert.AreEqual((HttpStatusCode)422, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "Rejected by fake Maxio");
    }

    [TestMethod]
    public async Task UnknownOutcomeIsA503()
    {
        var (client, maxio, factory) = Create();
        using var _f = factory;
        maxio.Failures["POST /subscriptions.json"] = FakeMaxio.Failure.DropWithoutActing;

        var response = await client.PostAsync("api/subscriptions", Body(new { planHandle = "eshop-pro" }));

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "outcome is unknown");
    }
}
