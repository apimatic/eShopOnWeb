using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private static WebApplicationFactory<Program> CreateFactory(FakeMaxioClient maxio) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                services.Configure<MaxioOptions>(options =>
                {
                    options.ApiKey = "test-key";
                    options.Subdomain = "test-site";
                    options.ProductFamilyHandle = "test-family";
                });
                services.AddSingleton<IMaxioClient>(maxio);
            });
        });

    private static HttpClient Client(WebApplicationFactory<Program> factory)
    {
        // Use an HTTPS base address: the app redirects HTTP, and a cross-scheme redirect
        // drops the Authorization header from the test client.
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private static StringContent JsonBody(string json) => new(json, Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task PlansRequireAuthentication()
    {
        using var factory = CreateFactory(new FakeMaxioClient());
        var client = factory.CreateClient();

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task PlansAreReturnedFromMaxio()
    {
        using var factory = CreateFactory(new FakeMaxioClient());
        var client = Client(factory);

        var response = await client.GetAsync("api/subscription-plans");
        response.EnsureSuccessStatusCode();
        var model = JsonSerializer.Deserialize<ListSubscriptionPlansResponse>(
            await response.Content.ReadAsStringAsync(), Json);

        Assert.IsNotNull(model);
        Assert.AreEqual(2, model.SubscriptionPlans.Count);
        var pro = model.SubscriptionPlans.Find(plan => plan.Handle == "eshop-pro");
        Assert.IsNotNull(pro);
        Assert.AreEqual("Pro Plan", pro.Name);
        Assert.AreEqual(299m, pro.Price);
    }

    [TestMethod]
    public async Task SubscribeIsIdempotentAndAppearsInAccount()
    {
        var maxio = new FakeMaxioClient();
        using var factory = CreateFactory(maxio);
        var client = Client(factory);

        var first = await client.PostAsync("api/subscriptions", JsonBody("{\"planHandle\":\"eshop-pro\"}"));
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        var created = JsonSerializer.Deserialize<CreateSubscriptionResponse>(
            await first.Content.ReadAsStringAsync(), Json);
        Assert.IsNotNull(created);
        Assert.IsFalse(created.AlreadySubscribed);
        Assert.AreEqual("Pro Plan", created.Subscription.PlanName);
        Assert.AreEqual(299m, created.Subscription.Price);
        Assert.AreEqual("active", created.Subscription.State);
        Assert.IsNotNull(created.Subscription.NextBillingDate);
        Assert.AreEqual(1, maxio.CreatedCustomers);
        Assert.AreEqual(1, maxio.CreatedSubscriptions);

        var repeat = await client.PostAsync("api/subscriptions", JsonBody("{\"planHandle\":\"eshop-pro\"}"));
        Assert.AreEqual(HttpStatusCode.OK, repeat.StatusCode);
        var repeated = JsonSerializer.Deserialize<CreateSubscriptionResponse>(
            await repeat.Content.ReadAsStringAsync(), Json);
        Assert.IsNotNull(repeated);
        Assert.IsTrue(repeated.AlreadySubscribed);
        Assert.AreEqual(created.Subscription.Id, repeated.Subscription.Id);
        Assert.AreEqual(1, maxio.CreatedCustomers);
        Assert.AreEqual(1, maxio.CreatedSubscriptions);

        var mine = await client.GetAsync("api/my-subscriptions");
        mine.EnsureSuccessStatusCode();
        var list = JsonSerializer.Deserialize<ListMySubscriptionsResponse>(
            await mine.Content.ReadAsStringAsync(), Json);
        Assert.IsNotNull(list);
        Assert.AreEqual(1, list.Subscriptions.Count);
        Assert.AreEqual(created.Subscription.Id, list.Subscriptions[0].Id);
    }

    [TestMethod]
    public async Task SubscribeToUnknownPlanReturnsNotFound()
    {
        var maxio = new FakeMaxioClient();
        using var factory = CreateFactory(maxio);
        var client = Client(factory);

        var response = await client.PostAsync("api/subscriptions", JsonBody("{\"planHandle\":\"no-such-plan\"}"));

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.AreEqual(0, maxio.CreatedSubscriptions);
    }

    [TestMethod]
    public async Task SubscribeToDifferentPlanIsRejected()
    {
        var maxio = new FakeMaxioClient();
        using var factory = CreateFactory(maxio);
        var client = Client(factory);

        await client.PostAsync("api/subscriptions", JsonBody("{\"planHandle\":\"eshop-pro\"}"));
        var response = await client.PostAsync("api/subscriptions", JsonBody("{\"planHandle\":\"basic-plan\"}"));

        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
        Assert.AreEqual(1, maxio.CreatedSubscriptions);
    }

    [TestMethod]
    public async Task MaxioFailureIsMappedToBadGateway()
    {
        var maxio = new FakeMaxioClient { ThrowApiError = true };
        using var factory = CreateFactory(maxio);
        var client = Client(factory);

        var response = await client.PostAsync("api/subscriptions", JsonBody("{\"planHandle\":\"eshop-pro\"}"));

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "No payment method was on file.");
    }

    [TestMethod]
    public async Task AccountIsEmptyForUserWithoutSubscriptions()
    {
        using var factory = CreateFactory(new FakeMaxioClient());
        var client = Client(factory);

        var response = await client.GetAsync("api/my-subscriptions");
        response.EnsureSuccessStatusCode();
        var model = JsonSerializer.Deserialize<ListMySubscriptionsResponse>(
            await response.Content.ReadAsStringAsync(), Json);

        Assert.IsNotNull(model);
        Assert.AreEqual(0, model.Subscriptions.Count);
    }
}
