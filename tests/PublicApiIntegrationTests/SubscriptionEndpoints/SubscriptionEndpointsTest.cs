using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static HttpClient ClientFor(SubscriptionApiFactory factory, string? token)
    {
        var client = factory.CreateClient();
        if (token is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent Body(object value) =>
        new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task EndpointsRequireAToken()
    {
        using var factory = new SubscriptionApiFactory();
        var client = ClientFor(factory, null);

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/subscriptions", Body(new { planHandle = "eshop-pro" }))).StatusCode);
    }

    [TestMethod]
    public async Task ListsPlans()
    {
        using var factory = new SubscriptionApiFactory();
        var client = ClientFor(factory, ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("api/subscription-plans");
        response.EnsureSuccessStatusCode();
        var model = JsonSerializer.Deserialize<ListSubscriptionPlansResponse>(await response.Content.ReadAsStringAsync(), Json)!;

        Assert.IsTrue(model.IsComplete);
        Assert.AreEqual(299m, model.Plans.Single(p => p.Handle == "eshop-pro").Price);
    }

    [TestMethod]
    public async Task SubscribeThenRepeatThenListMine()
    {
        using var factory = new SubscriptionApiFactory();
        var client = ClientFor(factory, ApiTokenHelper.GetNormalUserToken());

        var first = await client.PostAsync("api/subscriptions", Body(new { planHandle = "eshop-pro" }));
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        var created = JsonSerializer.Deserialize<CreateSubscriptionResponse>(await first.Content.ReadAsStringAsync(), Json)!;
        Assert.IsTrue(created.Created);
        Assert.AreEqual("active", created.Subscription.State);
        Assert.AreEqual(299m, created.Subscription.Price);
        Assert.IsNotNull(created.Subscription.NextBillingAt);

        var again = await client.PostAsync("api/subscriptions", Body(new { planHandle = "eshop-pro" }));
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        var repeated = JsonSerializer.Deserialize<CreateSubscriptionResponse>(await again.Content.ReadAsStringAsync(), Json)!;
        Assert.IsFalse(repeated.Created);
        Assert.AreEqual(created.Subscription.Id, repeated.Subscription.Id);

        var mine = await client.GetAsync("api/my-subscriptions");
        mine.EnsureSuccessStatusCode();
        var list = JsonSerializer.Deserialize<ListMySubscriptionsResponse>(await mine.Content.ReadAsStringAsync(), Json)!;
        Assert.AreEqual(created.Subscription.Id, list.Subscriptions.Single().Id);

        Assert.AreEqual(1, factory.Maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task DoubleClickCreatesOneSubscription()
    {
        using var factory = new SubscriptionApiFactory();
        var client = ClientFor(factory, ApiTokenHelper.GetNormalUserToken());

        var responses = await Task.WhenAll(
            client.PostAsync("api/subscriptions", Body(new { planHandle = "basic-plan" })),
            client.PostAsync("api/subscriptions", Body(new { planHandle = "basic-plan" })));

        Assert.IsTrue(responses.All(r => r.IsSuccessStatusCode), string.Join(",", responses.Select(r => r.StatusCode)));
        Assert.AreEqual(1, factory.Maxio.CustomerPosts);
        Assert.AreEqual(1, factory.Maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task UnknownPlanIsABadRequest()
    {
        using var factory = new SubscriptionApiFactory();
        var client = ClientFor(factory, ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", Body(new { planHandle = "api-call" }));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, factory.Maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ProviderRefusalIsUnprocessableWithItsMessage()
    {
        using var factory = new SubscriptionApiFactory();
        factory.Maxio.RejectSubscriptionsWith = "No payment method was on file for the $299.00 balance";
        var client = ClientFor(factory, ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", Body(new { planHandle = "eshop-pro" }));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "No payment method");
    }
}
