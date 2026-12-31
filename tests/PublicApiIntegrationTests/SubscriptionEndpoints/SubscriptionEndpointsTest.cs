using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeMaxio _maxio = new();
    private readonly Dictionary<string, string?> _settings = new()
    {
        ["Maxio:ApiKey"] = "test-key",
        ["Maxio:Subdomain"] = "ignored-when-base-url-is-set",
        ["Maxio:ProductFamilyHandle"] = "my-family",
        ["Maxio:BaseUrl"] = "https://maxio.test/prefix"
    };
    private WebApplicationFactory<Program>? _application;

    [TestCleanup]
    public void Cleanup() => _application?.Dispose();

    private HttpClient CreateClient(string? token)
    {
        _application ??= new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(_settings));
            builder.ConfigureTestServices(services => services.AddHttpClient<IBillingGateway, MaxioBillingGateway>()
                .ConfigurePrimaryHttpMessageHandler(() => _maxio)
                .SetHandlerLifetime(System.Threading.Timeout.InfiniteTimeSpan));
        });

        // HTTPS, because a redirect to it would drop the Authorization header.
        var client = _application.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        if (token != null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    private HttpClient CreateShopperClient() => CreateClient(ApiTokenHelper.GetNormalUserToken());

    private static Task<HttpResponseMessage> SubscribeAsync(HttpClient client, string? planHandle)
        => client.PostAsJsonAsync("api/subscriptions", new { planHandle });

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response)
        => (await response.Content.ReadAsStringAsync()).FromJson<T>()!;

    [TestMethod]
    public async Task RejectsAnonymousCallers()
    {
        var client = CreateClient(token: null);

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync(client, "pro")).StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsPlansOfConfiguredFamilyFromConfiguredBaseUrl()
    {
        var response = await CreateShopperClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var plans = (await ReadAsync<ListSubscriptionPlansResponse>(response)).SubscriptionPlans;
        CollectionAssert.AreEqual(new[] { "card-only", "basic", "pro" }, plans.Select(p => p.Handle).ToArray());
        Assert.AreEqual(29.50m, plans[1].Price);
        Assert.AreEqual("EUR", plans[1].Currency);
        Assert.IsTrue(plans[0].RequiresPaymentMethod);

        var expectedCredentials = Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:x"));
        Assert.IsTrue(_maxio.Requests.All(r => r.RequestUri!.AbsoluteUri.StartsWith("https://maxio.test/prefix/")
            && r.Headers.Authorization!.ToString() == $"Basic {expectedCredentials}"));
    }

    [TestMethod]
    public async Task ListsEveryPageOfPlans()
    {
        var firstPage = string.Join(",", Enumerable.Range(0, 200).Select(i => FakeMaxio.Product($"plan-{i}", i).ToJsonString()));
        _maxio.Intercept = r => !r.RequestUri!.AbsolutePath.EndsWith("/products.json") ? null
            : r.RequestUri.Query.Contains("page=1&") ? FakeMaxio.Json(HttpStatusCode.OK, $"[{firstPage}]")
            : null;

        var response = await CreateShopperClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(203, (await ReadAsync<ListSubscriptionPlansResponse>(response)).SubscriptionPlans.Count);
    }

    [TestMethod]
    public async Task SubscribesAndReflectsSubscriptionInAccount()
    {
        var client = CreateShopperClient();
        var before = await ReadAsync<ListMySubscriptionsResponse>(await client.GetAsync("api/my-subscriptions"));
        Assert.AreEqual(0, before.Subscriptions.Count);
        Assert.AreEqual(0, _maxio.Customers.Count);

        var response = await SubscribeAsync(client, "pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var created = await ReadAsync<CreateSubscriptionResponse>(response);
        Assert.IsFalse(created.AlreadySubscribed);
        Assert.AreEqual("pro", created.Subscription.PlanHandle);
        Assert.AreEqual(299m, created.Subscription.Price);
        Assert.AreEqual("active", created.Subscription.State);
        Assert.AreEqual(DateTimeOffset.Parse("2030-01-31T14:12:00+05:00"), created.Subscription.NextBillingDate);

        var mine = await ReadAsync<ListMySubscriptionsResponse>(await client.GetAsync("api/my-subscriptions"));
        Assert.AreEqual(created.Subscription.Id, mine.Subscriptions.Single().Id);
        Assert.AreEqual("demouser@microsoft.com", (string?)_maxio.Customers.Single()["customer"]!["email"]);
    }

    [TestMethod]
    public async Task ConcurrentRequestsCreateOneCustomerAndOneSubscription()
    {
        var client = CreateShopperClient();

        var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => SubscribeAsync(client, "pro")));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(5, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, _maxio.Customers.Count);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
        foreach (var response in responses)
        {
            Assert.AreEqual("active", (await ReadAsync<CreateSubscriptionResponse>(response)).Subscription.State);
        }
    }

    [TestMethod]
    public async Task ReportsClientErrors()
    {
        var client = CreateShopperClient();
        var malformed = new StringContent("{bad", Encoding.UTF8, "application/json");

        Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(client, " ")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsync("api/subscriptions", malformed)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await SubscribeAsync(client, "nope")).StatusCode);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await SubscribeAsync(client, "card-only")).StatusCode);
        Assert.AreEqual(0, _maxio.Customers.Count);
    }

    [TestMethod]
    public async Task PassesOnMaxioValidationMessages()
    {
        _maxio.Intercept = r => r.Method == HttpMethod.Post
            ? FakeMaxio.Json(HttpStatusCode.UnprocessableEntity, """{"errors":{"customer":"Email is invalid"}}""")
            : null;

        var response = await SubscribeAsync(CreateShopperClient(), "pro");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "Email is invalid");
    }

    [TestMethod]
    public async Task RetriesReadsAfterTransientFailures()
    {
        var failures = 2;
        _maxio.Intercept = r => r.RequestUri!.AbsolutePath.EndsWith("/products.json") && failures-- > 0
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : null;

        var response = await CreateShopperClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [TestMethod]
    public async Task RecoversWhenResponseToCreateIsLost()
    {
        // Maxio answers a create with 500 although the subscription exists afterwards.
        _maxio.Intercept = r =>
        {
            if (r.Method != HttpMethod.Post || !r.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json"))
            {
                return null;
            }

            var body = System.Text.Json.Nodes.JsonNode.Parse(r.Content!.ReadAsStringAsync().Result)!;
            body["subscription"]!["id"] = 42;
            body["subscription"]!["state"] = "active";
            _maxio.Subscriptions.Add(body);
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        };

        var response = await SubscribeAsync(CreateShopperClient(), "pro");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(42, (await ReadAsync<CreateSubscriptionResponse>(response)).Subscription.Id);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task HidesDetailsWhenMaxioRefusesCredentials()
    {
        _maxio.Intercept = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);

        var response = await CreateShopperClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("401"));
    }

    [TestMethod]
    public async Task ReportsMissingConfigurationWithoutBreakingTheCatalog()
    {
        _settings["Maxio:ApiKey"] = "";
        var client = CreateShopperClient();

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync("api/catalog-brands")).StatusCode);
    }

    [TestMethod]
    public void DerivesBaseAddressFromSubdomainUnlessOverridden()
    {
        Assert.AreEqual("https://acme.chargify.com/", new MaxioSettings { Subdomain = "acme" }.GetBaseAddress().AbsoluteUri);
        Assert.AreEqual("https://acme.chargify.com/", new MaxioSettings { Subdomain = "acme", BaseUrl = "" }.GetBaseAddress().AbsoluteUri);
        Assert.AreEqual("http://localhost:1/x/", new MaxioSettings { Subdomain = "acme", BaseUrl = "http://localhost:1/x" }.GetBaseAddress().AbsoluteUri);
    }
}
