using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private static WebApplicationFactory<Program> _application = new();
    private static FakeMaxio _maxio = new();

    [TestInitialize]
    public void Initialize()
    {
        _maxio = new FakeMaxio();
        _application = CreateApplication(options =>
        {
            options.ApiKey = "test-key";
            options.Subdomain = "test-site";
            options.ProductFamilyHandle = "test-family";
            options.BaseUrl = null;
        });
    }

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    // Overrides the settings completely, so that credentials in the developer's user secrets are never used.
    private static WebApplicationFactory<Program> CreateApplication(Action<MaxioOptions> configure)
        => new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.PostConfigure(configure);
            services.ConfigureHttpClientDefaults(client => client.ConfigurePrimaryHttpMessageHandler(() => _maxio));
        }));

    private static HttpClient CreateClient(string? token)
    {
        // Over https, because a redirect to it would drop the token.
        var client = _application.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return client;
    }

    private static HttpClient ShopperClient() => CreateClient(ApiTokenHelper.GetNormalUserToken());

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string? planHandle)
        => client.PostAsJsonAsync("api/subscriptions", new { planHandle });

    [DataTestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresToken(string method, string path)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST")
        {
            request.Content = JsonContent.Create(new { planHandle = "pro" });
        }

        var response = await CreateClient(null).SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsPlans()
    {
        var response = await ShopperClient().GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        CollectionAssert.AreEqual(new[] { "card-only", "basic", "pro" }, response!.SubscriptionPlans.Select(p => p.Handle).ToArray());
        Assert.AreEqual(299m, response.SubscriptionPlans.Last().Price);
        Assert.AreEqual("USD", response.SubscriptionPlans.Last().Currency);
    }

    [TestMethod]
    public async Task SubscribesAndShowsSubscriptionInAccount()
    {
        var client = ShopperClient();
        var before = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(0, before!.Subscriptions.Count);

        var response = await Subscribe(client, "pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<CreateSubscriptionResponse>();
        Assert.IsFalse(created!.AlreadySubscribed);
        Assert.AreEqual("The pro plan", created.Subscription!.PlanName);
        Assert.AreEqual(299m, created.Subscription.Price);
        Assert.AreEqual("active", created.Subscription.State);
        Assert.AreEqual(new DateTimeOffset(2030, 2, 1, 0, 0, 0, TimeSpan.Zero), created.Subscription.NextBillingDate);

        var after = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(created.Subscription.Id, after!.Subscriptions.Single().Id);
    }

    [TestMethod]
    public async Task ConcurrentRequestsCreateOneCustomerAndOneSubscription()
    {
        var client = ShopperClient();

        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Subscribe(client, "pro")));

        Assert.AreEqual(1, _maxio.Customers.Count);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(9, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
    }

    [TestMethod]
    public async Task ShowsShoppersOnlyTheirOwnSubscriptions()
    {
        await Subscribe(ShopperClient(), "pro");

        var other = await CreateClient(ApiTokenHelper.GetAdminUserToken()).GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");

        Assert.AreEqual(0, other!.Subscriptions.Count);
    }

    [DataTestMethod]
    [DataRow("", HttpStatusCode.BadRequest)]
    [DataRow(null, HttpStatusCode.BadRequest)]
    [DataRow("no-such-plan", HttpStatusCode.NotFound)]
    [DataRow("card-only", HttpStatusCode.UnprocessableEntity)]
    public async Task RefusesUnusablePlan(string? planHandle, HttpStatusCode expected)
    {
        var response = await Subscribe(ShopperClient(), planHandle);

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(0, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ReturnsBadRequestGivenMalformedBody()
    {
        var response = await ShopperClient().PostAsync("api/subscriptions", new StringContent("{", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ReturnsServiceUnavailableWhenMaxioIsDown()
    {
        _maxio.IsDown = true;

        var response = await Subscribe(ShopperClient(), "pro");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [TestMethod]
    public async Task OnlyBillingIsUnavailableWhenNotConfigured()
    {
        _application.Dispose();
        _application = CreateApplication(options => options.ApiKey = null);
        var client = ShopperClient();

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync("api/catalog-brands")).StatusCode);
    }
}
