using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Drives the subscription endpoints through the real PublicApi host, with Maxio replaced by <see cref="FakeMaxio"/>
/// at the SDK's HttpClient seam (Maxio settings come from appsettings.test.json).
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private static (HttpClient Client, FakeMaxio Fake) CreateClient(string? token)
    {
        var fake = FakeMaxio.WithCatalog();
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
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
    public async Task RequiresAToken(string method, string url)
    {
        var (client, fake) = CreateClient(token: null);

        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), url)
        {
            Content = method == "POST" ? JsonContent.Create(new { planHandle = "eshop-pro" }) : null,
        });

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, fake.Calls.Count);
    }

    [TestMethod]
    public async Task ListsPlans()
    {
        var (client, _) = CreateClient(ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        Assert.IsNotNull(response);
        CollectionAssert.Contains(response.Plans.Select(p => p.Handle).ToList(), "eshop-pro");
        Assert.AreEqual(299m, response.Plans.Single(p => p.Handle == "eshop-pro").Price);
    }

    [TestMethod]
    public async Task SubscribeSwitchCancelRoundTrip()
    {
        var (client, fake) = CreateClient(ApiTokenHelper.GetNormalUserToken());

        var subscribe = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "eshop-pro" });
        Assert.AreEqual(HttpStatusCode.Created, subscribe.StatusCode);
        var created = (await subscribe.Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!.Subscription;
        Assert.AreEqual("eshop-pro", created.PlanHandle);
        Assert.IsTrue(created.IsActive);
        Assert.IsNotNull(created.NextBillingAt);

        var repeat = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "eshop-pro" });
        Assert.AreEqual(HttpStatusCode.OK, repeat.StatusCode);
        Assert.AreEqual(created.Id, (await repeat.Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!.Subscription.Id);

        var mine = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(created.Id, mine!.Subscriptions.Single().Id);

        var switched = await client.PostAsJsonAsync($"api/subscriptions/{created.Id}/switch", new { planHandle = "basic-plan" });
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode);
        Assert.AreEqual("basic-plan", (await switched.Content.ReadFromJsonAsync<SwitchSubscriptionPlanResponse>())!.Subscription.PlanHandle);

        var canceled = await client.PostAsync($"api/subscriptions/{created.Id}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, canceled.StatusCode);
        var final = (await canceled.Content.ReadFromJsonAsync<CancelSubscriptionResponse>())!.Subscription;
        Assert.AreEqual("canceled", final.State);
        Assert.IsFalse(final.IsActive);

        Assert.AreEqual(1, fake.Count("POST", "/subscriptions.json"));
    }

    [TestMethod]
    public async Task UnknownPlanIsABadRequest()
    {
        var (client, _) = CreateClient(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "no-such-plan" });

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task CancelingAnotherShoppersSubscriptionIsNotFound()
    {
        var (client, fake) = CreateClient(ApiTokenHelper.GetNormalUserToken());
        var someone = fake.AddCustomer("eshop-user-someone-else");
        var theirs = fake.AddSubscription(someone, "eshop-pro");

        var response = await client.PostAsync($"api/subscriptions/{theirs.Id}/cancel", null);

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.AreEqual("active", theirs.State);
    }
}
