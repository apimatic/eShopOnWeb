using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeMaxio _maxio = new FakeMaxio().AddProduct("gold", 29900).AddProduct("silver", 2950);
    private readonly List<IDisposable> _applications = new();

    [TestCleanup]
    public void Cleanup() => _applications.ForEach(a => a.Dispose());

    private HttpClient NewClient(bool authenticated = true, Action<MaxioOptions>? configure = null)
    {
        var application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            // Applied last, so that credentials configured on this machine are never used by tests.
            services.PostConfigure<MaxioOptions>(options =>
            {
                options.ApiKey = "test-key";
                options.Subdomain = "not-used";
                options.ProductFamilyHandle = "test-family";
                options.BaseUrl = "https://maxio.test/api";
                configure?.Invoke(options);
            });
            services.AddHttpClient(MaxioServiceCollectionExtensions.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => _maxio);
        }));
        _applications.Add(application);

        var client = application.CreateClient();
        if (authenticated)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        }
        return client;
    }

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string body) =>
        client.PostAsync("api/subscriptions", new StringContent(body, Encoding.UTF8, "application/json"));

    private static async Task<JsonNode> ReadJson(HttpResponseMessage response) => JsonNode.Parse(await response.Content.ReadAsStringAsync())!;

    [TestMethod]
    public async Task RequiresAuthentication()
    {
        var client = NewClient(authenticated: false);

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe(client, "{\"planHandle\":\"gold\"}")).StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsPlansFromAllPagesWithoutArchivedOnes()
    {
        _maxio.AddProduct("old", 1, archivedAt: "2026-01-01T00:00:00Z");
        for (var i = 0; i < 250; i++)
        {
            _maxio.AddProduct($"bulk-{i}", 100000);
        }

        var response = await NewClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var plans = (await ReadJson(response))["subscriptionPlans"]!.AsArray();
        Assert.AreEqual(252, plans.Count);
        Assert.AreEqual("silver", (string?)plans[0]!["handle"]);
        Assert.AreEqual(29.50m, (decimal)plans[0]!["price"]!);
        Assert.AreEqual("EUR", (string?)plans[0]!["currency"]);
        Assert.AreEqual("month", (string?)plans[0]!["intervalUnit"]);
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsSubscription()
    {
        var client = NewClient();
        Assert.AreEqual(0, (await ReadJson(await client.GetAsync("api/my-subscriptions")))["subscriptions"]!.AsArray().Count);

        var first = await Subscribe(client, "{\"planHandle\":\"gold\"}");
        var second = await Subscribe(client, "{\"planHandle\":\"gold\"}");

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        var created = (await ReadJson(first))["subscription"]!;
        Assert.AreEqual("gold", (string?)created["planHandle"]);
        Assert.AreEqual(299m, (decimal)created["price"]!);
        Assert.AreEqual("active", (string?)created["state"]);
        Assert.AreEqual(DateTimeOffset.Parse("2026-02-28T10:00:00+05:00"), (DateTimeOffset)created["nextBillingDate"]!);

        var mine = (await ReadJson(await client.GetAsync("api/my-subscriptions")))["subscriptions"]!.AsArray();
        Assert.AreEqual((long)created["id"]!, (long)mine.Single()!["id"]!);
        Assert.AreEqual("demouser@microsoft.com", (string?)_maxio.Customers.Single()["email"]);
    }

    [TestMethod]
    public async Task ConcurrentRequestsToSeveralInstancesCreateOneSubscription()
    {
        var clients = new[] { NewClient(), NewClient() };

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Subscribe(clients[i % 2], "{\"planHandle\":\"gold\"}")));

        Assert.AreEqual(1, _maxio.Customers.Count);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(7, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
    }

    [TestMethod]
    public async Task RecoversWhenMaxioCreatesRecordsButAnswersWithError()
    {
        _maxio.Interfere = request => request.Method == HttpMethod.Post ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : null;

        var response = await Subscribe(NewClient(), "{\"planHandle\":\"gold\"}");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(1, _maxio.Customers.Count);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task RefusesInvalidRequests()
    {
        _maxio.AddProduct("card-only", 100, requireCreditCard: true);
        var client = NewClient();

        Assert.AreEqual(HttpStatusCode.BadRequest, (await Subscribe(client, "{}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Subscribe(client, "{not json")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Subscribe(client, "{\"planHandle\":\"nope\"}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await Subscribe(client, "{\"planHandle\":\"card-only\"}")).StatusCode);
        Assert.AreEqual(0, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task PassesOnReasonWhenMaxioRejectsSubscription()
    {
        _maxio.Interfere = request =>
        {
            if (request.RequestUri!.AbsolutePath != "/api/subscriptions.json") return null;
            _maxio.Subscriptions.Clear();
            return FakeMaxio.Errors(HttpStatusCode.UnprocessableEntity, "Some reason.");
        };

        var response = await Subscribe(NewClient(), "{\"planHandle\":\"gold\"}");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.AreEqual("Some reason.", (string?)(await ReadJson(response))["Message"]);
    }

    [TestMethod]
    public async Task RetriesReadsAndReportsThrottlingAsUnavailable()
    {
        var failures = 1;
        _maxio.Interfere = _ => failures-- > 0 ? new HttpResponseMessage(HttpStatusCode.BadGateway) : null;
        var client = NewClient();
        Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync("api/subscription-plans")).StatusCode);

        _maxio.Interfere = _ => new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        _maxio.Requests.Clear();
        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsNotNull(response.Headers.RetryAfter);
        Assert.AreEqual(1, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task HidesConfigurationProblemsFromCaller()
    {
        foreach (var configure in new Action<MaxioOptions>[] { o => o.ApiKey = null, o => o.ApiKey = "wrong", o => o.ProductFamilyHandle = "missing-family" })
        {
            var response = await NewClient(configure: configure).GetAsync("api/subscription-plans");

            Assert.AreEqual(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.AreEqual("Subscription billing is not available.", (string?)(await ReadJson(response))["Message"]);
        }
    }

    [TestMethod]
    public void DerivesBaseAddressFromSubdomainUnlessOverridden()
    {
        Assert.AreEqual("https://acme.chargify.com/", new MaxioOptions { Subdomain = "acme" }.GetBaseAddress().AbsoluteUri);
        Assert.AreEqual("http://localhost:1234/v1/", new MaxioOptions { Subdomain = "acme", BaseUrl = "http://localhost:1234/v1" }.GetBaseAddress().AbsoluteUri);
    }
}
