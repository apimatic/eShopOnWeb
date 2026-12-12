using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresAJwt(string method, string route)
    {
        var client = ProgramTest.NewClient;
        var request = new HttpRequestMessage(new HttpMethod(method), route);
        if (method == "POST")
        {
            request.Content = Json(new CreateSubscriptionRequest { ProductHandle = "fake-pro" });
        }

        var response = await client.SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsTheSubscribablePlans()
    {
        var client = AuthenticatedClient(ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("api/subscription-plans");
        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>();

        Assert.AreEqual("test-family", model!.ProductFamilyHandle);
        Assert.IsFalse(model.Truncated);
        CollectionAssert.AreEqual(new[] { "fake-basic", "fake-pro" }, model.Plans.Select(p => p.Handle).ToArray());
        Assert.AreEqual(299.00m, model.Plans[1].Price);
    }

    [TestMethod]
    public async Task RejectsAMissingPlanHandle()
    {
        var client = AuthenticatedClient(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", Json(new CreateSubscriptionRequest()));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task RejectsAPlanTheCatalogDoesNotOffer()
    {
        var client = AuthenticatedClient(ApiTokenHelper.GetNormalUserToken());
        var before = ProgramTest.Maxio.Count("POST", "/");

        var response = await client.PostAsync("api/subscriptions", Json(new CreateSubscriptionRequest { ProductHandle = "fake-archived" }));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        var error = (await response.Content.ReadAsStringAsync()).FromJson<ErrorDetails>();
        StringAssert.Contains(error!.Message, "fake-archived");
        Assert.AreEqual(before, ProgramTest.Maxio.Count("POST", "/"));
    }

    [TestMethod]
    public async Task Subscribe_IsIdempotent_AndShowsUpInMySubscriptions()
    {
        // The admin account is used only by this test, so its state is not shared with other tests.
        var client = AuthenticatedClient(ApiTokenHelper.GetAdminUserToken());
        var createsBefore = ProgramTest.Maxio.Count("POST", "/subscriptions.json");

        var first = await client.PostAsync("api/subscriptions", Json(new CreateSubscriptionRequest { ProductHandle = "fake-pro" }));
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        var created = (await first.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>();
        Assert.AreEqual("Created", created!.Outcome);
        Assert.AreEqual("fake-pro", created.Subscription!.PlanHandle);
        Assert.AreEqual("active", created.Subscription.State);
        Assert.AreEqual(299.00m, created.Subscription.Price);
        Assert.IsNotNull(created.Subscription.NextBillingAt);

        var second = await client.PostAsync("api/subscriptions", Json(new CreateSubscriptionRequest { ProductHandle = "fake-pro" }));
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        var repeated = (await second.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>();
        Assert.AreEqual("AlreadySubscribed", repeated!.Outcome);
        Assert.AreEqual(created.Subscription.Id, repeated.Subscription!.Id);
        Assert.AreEqual(createsBefore + 1, ProgramTest.Maxio.Count("POST", "/subscriptions.json"));

        var mine = await client.GetAsync("api/my-subscriptions");
        mine.EnsureSuccessStatusCode();
        var list = (await mine.Content.ReadAsStringAsync()).FromJson<MySubscriptionsResponse>();
        var subscription = list!.Subscriptions.Single(s => s.Id == created.Subscription.Id);
        Assert.AreEqual("fake-pro", subscription.PlanHandle);
        Assert.AreEqual(29900, subscription.PriceInCents);
        Assert.IsNotNull(subscription.NextBillingAt);
    }

    private static HttpClient AuthenticatedClient(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent Json(object value) =>
        new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");
}
