using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeMaxio _maxio = new();
    private readonly WebApplicationFactory<Program> _application;

    // Every key is set, so that a developer's own user secrets can never lead these tests to a real site.
    private readonly Dictionary<string, string?> _settings = new()
    {
        ["Maxio:ApiKey"] = "test-key",
        ["Maxio:Subdomain"] = "",
        ["Maxio:BaseUrl"] = "https://maxio.invalid",
        ["Maxio:ProductFamilyHandle"] = "test-family"
    };

    public SubscriptionEndpointsTest()
    {
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(_settings));
            builder.ConfigureServices(services => services.ConfigureAll<HttpClientFactoryOptions>(options =>
                options.HttpMessageHandlerBuilderActions.Add(b => b.PrimaryHandler = _maxio)));
        });
    }

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    private HttpClient CreateClient(string? token)
    {
        // An http address could be redirected to https, depending on the environment, which drops the token.
        var client = _application.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return client;
    }

    private HttpClient CreateShopperClient() => CreateClient(ApiTokenHelper.GetNormalUserToken());

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string? planHandle) =>
        client.PostAsJsonAsync("api/subscriptions", new CreateSubscriptionRequest { PlanHandle = planHandle });

    [TestMethod]
    public async Task ReturnsUnauthorizedWithoutToken()
    {
        var client = CreateClient(token: null);

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe(client, "gold")).StatusCode);
    }

    [TestMethod]
    public async Task ShopperCanBrowseSubscribeAndSeeSubscription()
    {
        var client = CreateShopperClient();

        var plans = await client.GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");
        var plan = plans!.SubscriptionPlans.Single(p => p.Handle == "gold");
        Assert.AreEqual(10.50m, plan.Price);
        Assert.AreEqual("USD", plan.Currency);

        var before = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(0, before!.Subscriptions.Count);

        var response = await Subscribe(client, plan.Handle);
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var created = (await response.Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!.Subscription!;
        Assert.AreEqual("gold", created.PlanHandle);
        Assert.AreEqual(10.50m, created.Price);
        Assert.AreEqual("active", created.State);
        Assert.AreEqual(DateTimeOffset.Parse("2027-01-01T00:00:00Z"), created.NextBillingDate);

        var after = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(created.Id, after!.Subscriptions.Single().Id);
        Assert.AreEqual("demouser@microsoft.com", (string?)_maxio.Customers.Single()["email"]);
    }

    [TestMethod]
    public async Task ConcurrentRequestsCreateOneCustomerAndOneSubscription()
    {
        var client = CreateShopperClient();

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Subscribe(client, "gold")));

        Assert.IsTrue(responses.All(r => r.IsSuccessStatusCode));
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(1, _maxio.Customers.Count);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ShoppersOnlySeeTheirOwnSubscriptions()
    {
        await Subscribe(CreateShopperClient(), "gold");

        var others = await CreateClient(ApiTokenHelper.GetAdminUserToken())
            .GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");

        Assert.AreEqual(0, others!.Subscriptions.Count);
    }

    [DataTestMethod]
    [DataRow(null, HttpStatusCode.BadRequest)]
    [DataRow("  ", HttpStatusCode.BadRequest)]
    [DataRow("unknown", HttpStatusCode.NotFound)]
    [DataRow("card-only", HttpStatusCode.UnprocessableEntity)]
    public async Task RejectsPlansThatCannotBeSubscribedTo(string? planHandle, HttpStatusCode expected)
    {
        var response = await Subscribe(CreateShopperClient(), planHandle);

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(0, _maxio.Customers.Count);
    }

    [TestMethod]
    public async Task ReturnsBadRequestForMalformedBody()
    {
        var response = await CreateShopperClient().PostAsync("api/subscriptions",
            new StringContent("{oops", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ReturnsServiceUnavailableWhenMaxioIsDown()
    {
        _maxio.IsDown = true;

        var response = await Subscribe(CreateShopperClient(), "gold");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [TestMethod]
    public async Task MissingConfigurationOnlyAffectsSubscriptions()
    {
        _settings["Maxio:ApiKey"] = "";
        var client = CreateShopperClient();

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync("api/catalog-types")).StatusCode);
    }
}
