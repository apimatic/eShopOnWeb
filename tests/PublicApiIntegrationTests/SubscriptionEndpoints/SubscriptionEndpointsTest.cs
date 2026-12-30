using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.eShopWeb.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Drives the subscription endpoints through the real PublicApi host (JWT auth, routing, the Maxio SDK)
/// with Maxio itself replaced by an in-memory fake at the SDK's HttpClient seam.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static (HttpClient Client, FakeMaxioHandler Fake) NewClient(string? token)
    {
        var fake = new FakeMaxioHandler("test-family")
            .WithProduct("pro", "Pro Plan", 29900)
            .WithProduct("basic", "Basic Plan", 2900);

        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => fake)));

        var client = factory.CreateClient();
        if (token is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return (client, fake);
    }

    [DataTestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    [DataRow("POST", "api/subscriptions/1/switch")]
    [DataRow("POST", "api/subscriptions/1/cancel")]
    public async Task RequiresAJwt(string method, string url)
    {
        var (client, fake) = NewClient(token: null);

        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), url)
        {
            Content = method == "POST" ? JsonContent.Create(new { planHandle = "pro" }) : null,
        });

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, fake.Requests.Count);
    }

    [TestMethod]
    public async Task ListsPlans()
    {
        var (client, _) = NewClient(ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("api/subscription-plans");

        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<ListSubscriptionPlansResponse>(Json);
        CollectionAssert.AreEqual(new[] { "pro", "basic" }, body!.Plans.Select(p => p.Handle).ToArray());
        Assert.AreEqual(299.00m, body.Plans[0].Price);
        Assert.IsFalse(body.Truncated);
    }

    [TestMethod]
    public async Task SubscribeSwitchAndCancelFlow()
    {
        var (client, fake) = NewClient(ApiTokenHelper.GetNormalUserToken());

        // Subscribe — twice: the repeat returns the same subscription.
        var first = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" });
        var repeat = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" });
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, repeat.StatusCode);
        var subscribed = (await first.Content.ReadFromJsonAsync<SubscribeResponse>(Json))!;
        var repeated = (await repeat.Content.ReadFromJsonAsync<SubscribeResponse>(Json))!;
        Assert.IsTrue(subscribed.Created);
        Assert.IsFalse(repeated.Created);
        Assert.AreEqual(subscribed.Subscription.Id, repeated.Subscription.Id);
        Assert.AreEqual("pro", subscribed.Subscription.PlanHandle);
        Assert.AreEqual("active", subscribed.Subscription.State);
        Assert.AreEqual(299.00m, subscribed.Subscription.Price);
        Assert.IsNotNull(subscribed.Subscription.NextBillingAt);
        Assert.AreEqual(1, fake.Customers.Count);
        Assert.AreEqual(1, fake.Subscriptions.Count);
        Assert.AreEqual("eshop:demouser@microsoft.com", fake.Customers[0].Reference);

        var id = subscribed.Subscription.Id;

        // My subscriptions.
        var mine = (await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions", Json))!;
        Assert.AreEqual(id, mine.Subscriptions.Single().Id);

        // Switch.
        var switched = await client.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = "basic" });
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode);
        Assert.AreEqual("basic", (await switched.Content.ReadFromJsonAsync<SwitchSubscriptionPlanResponse>(Json))!.Subscription.PlanHandle);

        // Cancel — twice: the repeat still succeeds.
        var canceled = await client.PostAsync($"api/subscriptions/{id}/cancel", null);
        var canceledAgain = await client.PostAsync($"api/subscriptions/{id}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, canceled.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, canceledAgain.StatusCode);
        var cancelBody = (await canceled.Content.ReadFromJsonAsync<CancelSubscriptionResponse>(Json))!;
        Assert.AreEqual("canceled", cancelBody.Subscription.State);
        Assert.IsFalse(cancelBody.Subscription.IsActive);
    }

    [TestMethod]
    public async Task MapsFailuresToDistinctStatuses()
    {
        var (client, fake) = NewClient(ApiTokenHelper.GetNormalUserToken());

        var unknownPlan = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "nope" });
        var missingPlan = await client.PostAsJsonAsync("api/subscriptions", new { });
        var notMine = await client.PostAsync("api/subscriptions/424242/cancel", null);

        Assert.AreEqual(HttpStatusCode.BadRequest, unknownPlan.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, missingPlan.StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, notMine.StatusCode);
        Assert.AreEqual(0, fake.Count("POST /subscriptions.json"));

        fake.Override = _ => throw new HttpRequestException("connection refused");
        var down = await client.GetAsync("api/my-subscriptions"); // plans may be served from the catalog cache
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, down.StatusCode);
        StringAssert.DoesNotMatch(await down.Content.ReadAsStringAsync(), new System.Text.RegularExpressions.Regex("maxio\\.invalid|SdkConnectionException"));
    }
}
