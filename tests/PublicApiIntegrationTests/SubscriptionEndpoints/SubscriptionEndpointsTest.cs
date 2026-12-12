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
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private static HttpClient AuthorizedClient()
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    [TestMethod]
    [DataRow("api/subscription-plans")]
    [DataRow("api/my-subscriptions")]
    public async Task ReadsRequireAToken(string route)
    {
        var response = await ProgramTest.NewClient.GetAsync(route);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribeRequiresAToken()
    {
        var response = await ProgramTest.NewClient.PostAsync("api/subscriptions", Body("{\"planHandle\":\"eshop-pro\"}"));

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsTheOfferedPlans()
    {
        var response = await AuthorizedClient().GetAsync("api/subscription-plans");
        response.EnsureSuccessStatusCode();

        var model = JsonSerializer.Deserialize<ListSubscriptionPlansResponse>(await response.Content.ReadAsStringAsync(), Json)!;

        Assert.IsFalse(model.IsPartial);
        Assert.IsTrue(model.Plans.Exists(p => p.Handle == "eshop-pro" && p.Price == 299m && p.IntervalUnit == "month"));
    }

    [TestMethod]
    public async Task SubscribeIsIdempotentAndShowsInMySubscriptions()
    {
        var client = AuthorizedClient();
        var postsBefore = ProgramTest.Maxio.SubscriptionPosts;

        var first = await client.PostAsync("api/subscriptions", Body("{\"planHandle\":\"basic-plan\"}"));
        var second = await client.PostAsync("api/subscriptions", Body("{\"planHandle\":\"basic-plan\"}"));

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        var a = JsonSerializer.Deserialize<SubscribeResponse>(await first.Content.ReadAsStringAsync(), Json)!;
        var b = JsonSerializer.Deserialize<SubscribeResponse>(await second.Content.ReadAsStringAsync(), Json)!;
        Assert.IsTrue(a.Created);
        Assert.IsFalse(b.Created);
        Assert.AreEqual(a.Subscription!.Id, b.Subscription!.Id);
        Assert.AreEqual("active", a.Subscription.State);
        Assert.IsNotNull(a.Subscription.NextBillingAt);
        Assert.AreEqual(postsBefore + 1, ProgramTest.Maxio.SubscriptionPosts);

        var mine = await client.GetAsync("api/my-subscriptions");
        mine.EnsureSuccessStatusCode();
        var list = JsonSerializer.Deserialize<ListMySubscriptionsResponse>(await mine.Content.ReadAsStringAsync(), Json)!;
        Assert.IsTrue(list.Subscriptions.Exists(s => s.Id == a.Subscription.Id && s.PlanHandle == "basic-plan"));
    }

    [TestMethod]
    public async Task UnknownPlanIsABadRequest()
    {
        var response = await AuthorizedClient().PostAsync("api/subscriptions", Body("{\"planHandle\":\"no-such-plan\"}"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task MissingPlanIsABadRequest()
    {
        var response = await AuthorizedClient().PostAsync("api/subscriptions", Body("{}"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
