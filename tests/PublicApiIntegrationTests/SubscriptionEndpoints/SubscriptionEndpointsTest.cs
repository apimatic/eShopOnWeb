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
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeMaxio _maxio = new();
    private readonly List<WebApplicationFactory<Program>> _hosts = new();

    [TestCleanup]
    public void Cleanup() => _hosts.ForEach(h => h.Dispose());

    // Every setting is overridden, so these tests never reach a real site even when user secrets are present.
    private HttpClient CreateClient(string? token = null, string apiKey = FakeMaxio.ApiKey, string family = FakeMaxio.Family)
    {
        var host = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Maxio:ApiKey"] = apiKey,
                ["Maxio:Subdomain"] = "",
                ["Maxio:ProductFamilyHandle"] = family,
                ["Maxio:BaseUrl"] = FakeMaxio.BaseUrl
            }));
            builder.ConfigureServices(services =>
                services.AddHttpClient(nameof(IBillingGateway)).ConfigurePrimaryHttpMessageHandler(() => _maxio));
        });
        _hosts.Add(host);

        // https, because a redirect from http would drop the Authorization header.
        var client = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token ?? ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string? planHandle) =>
        client.PostAsJsonAsync("api/subscriptions", new { planHandle });

    private static async Task<T> Read<T>(HttpResponseMessage response) => (await response.Content.ReadAsStringAsync()).FromJson<T>()!;

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresToken(string method, string path)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = null;

        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path)
        {
            Content = method == "POST" ? JsonContent.Create(new { planHandle = "gold" }) : null
        });

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsPlansOfConfiguredFamilyAcrossPages()
    {
        for (var i = 0; i < 200; i++) _maxio.AddProduct($"extra-{i}", 100);

        var response = await CreateClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var plans = (await Read<ListSubscriptionPlansResponse>(response)).SubscriptionPlans;
        Assert.AreEqual(203, plans.Count, "all but the archived product");
        var gold = plans.Single(p => p.Handle == "gold");
        Assert.AreEqual(299.00m, gold.Price);
        Assert.AreEqual("EUR", gold.Currency);
        Assert.AreEqual(1, gold.Interval);
        Assert.AreEqual("month", gold.IntervalUnit);
        Assert.IsFalse(gold.RequiresPaymentMethod);
        Assert.IsTrue(plans.Single(p => p.Handle == "card-only").RequiresPaymentMethod);
    }

    [TestMethod]
    public async Task SubscribesAndShowsSubscriptionInAccount()
    {
        var client = CreateClient();
        Assert.AreEqual(0, (await Read<ListMySubscriptionsResponse>(await client.GetAsync("api/my-subscriptions"))).Subscriptions.Count);
        Assert.AreEqual(0, _maxio.Customers.Count, "looking must not create a customer");

        var response = await Subscribe(client, "gold");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var created = await Read<CreateSubscriptionResponse>(response);
        Assert.IsFalse(created.AlreadySubscribed);
        Assert.AreEqual("gold", created.Subscription.PlanHandle);
        Assert.AreEqual("The gold plan", created.Subscription.PlanName);
        Assert.AreEqual(299.00m, created.Subscription.Price);
        Assert.AreEqual("active", created.Subscription.State);
        Assert.AreEqual(DateTimeOffset.Parse("2027-01-31T12:40:18+05:00"), created.Subscription.NextBillingDate);
        Assert.AreEqual("demouser@microsoft.com", (string?)_maxio.Customers.Single()["email"]);

        var mine = await Read<ListMySubscriptionsResponse>(await client.GetAsync("api/my-subscriptions"));
        Assert.AreEqual(created.Subscription.Id, mine.Subscriptions.Single().Id);

        var othersClient = CreateClient(ApiTokenHelper.GetAdminUserToken());
        var others = await Read<ListMySubscriptionsResponse>(await othersClient.GetAsync("api/my-subscriptions"));
        Assert.AreEqual(0, others.Subscriptions.Count);
    }

    [TestMethod]
    [DataRow(1, DisplayName = "One instance")]
    [DataRow(3, DisplayName = "Several instances")]
    public async Task ConcurrentRequestsCreateOneCustomerAndSubscription(int instances)
    {
        var clients = Enumerable.Range(0, instances).Select(_ => CreateClient()).ToList();

        var responses = await Task.WhenAll(Enumerable.Range(0, 9).Select(i => Subscribe(clients[i % instances], "gold")));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(8, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, _maxio.Customers.Count);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
        var ids = await Task.WhenAll(responses.Select(async r => (await Read<CreateSubscriptionResponse>(r)).Subscription.Id));
        Assert.AreEqual(1, ids.Distinct().Count());
    }

    [TestMethod]
    public async Task CanSubscribeAgainAfterCancellation()
    {
        var client = CreateClient();
        await Subscribe(client, "gold");
        _maxio.Subscriptions.Single()["state"] = "canceled";

        var response = await Subscribe(client, "gold");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var mine = (await Read<ListMySubscriptionsResponse>(await client.GetAsync("api/my-subscriptions"))).Subscriptions;
        CollectionAssert.AreEqual(new[] { "active", "canceled" }, mine.Select(s => s.State).ToArray());
        Assert.IsNull(mine.Last().NextBillingDate);
    }

    [TestMethod]
    public async Task RecoversSubscriptionWhenResponseIsLost()
    {
        _maxio.LoseNextCreateResponse = true;

        var response = await Subscribe(CreateClient(), "gold");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    [DataRow("no-such-plan", HttpStatusCode.NotFound)]
    [DataRow("retired", HttpStatusCode.NotFound)]
    [DataRow("card-only", HttpStatusCode.UnprocessableEntity)]
    [DataRow("", HttpStatusCode.BadRequest)]
    [DataRow(null, HttpStatusCode.BadRequest)]
    public async Task RefusesPlanThatCannotBeSubscribedTo(string? planHandle, HttpStatusCode expected)
    {
        var response = await Subscribe(CreateClient(), planHandle);

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(0, _maxio.Customers.Count);
    }

    [TestMethod]
    public async Task RefusesMalformedBody()
    {
        var response = await CreateClient().PostAsync("api/subscriptions", new StringContent("{ nope", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task RetriesReadsAfterTransientFailure()
    {
        _maxio.Failures.Enqueue(HttpStatusCode.ServiceUnavailable);
        _maxio.Failures.Enqueue(HttpStatusCode.TooManyRequests);

        var response = await CreateClient().GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(3, _maxio.Requests.Count);
    }

    [TestMethod]
    [DataRow("wrong-key", FakeMaxio.Family, DisplayName = "Rejected API key")]
    [DataRow("", FakeMaxio.Family, DisplayName = "No API key")]
    [DataRow(FakeMaxio.ApiKey, "no-such-family", DisplayName = "Unknown product family")]
    public async Task ReportsServiceUnavailableWhenMisconfigured(string apiKey, string family)
    {
        var response = await CreateClient(apiKey: apiKey, family: family).GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "Subscription billing is");
    }
}
