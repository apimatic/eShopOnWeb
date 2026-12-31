using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeMaxio _maxio = new();
    private readonly MaxioSettings _settings = new()
    {
        ApiKey = FakeMaxio.ApiKey,
        ProductFamilyHandle = FakeMaxio.ProductFamily,
        BaseUrl = FakeMaxio.BaseUrl
    };
    private WebApplicationFactory<Program> _application = null!;

    [TestInitialize]
    public void Initialize()
    {
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            // Replaces whatever is configured on this machine, so that no test ever reaches a real site.
            services.PostConfigure<MaxioSettings>(settings =>
            {
                settings.ApiKey = _settings.ApiKey;
                settings.Subdomain = _settings.Subdomain;
                settings.ProductFamilyHandle = _settings.ProductFamilyHandle;
                settings.BaseUrl = _settings.BaseUrl;
            });
            services.ConfigureAll<HttpClientFactoryOptions>(options =>
                options.HttpMessageHandlerBuilderActions.Add(handlerBuilder => handlerBuilder.PrimaryHandler = _maxio));
        }));
    }

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    [DataTestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresAuthentication(string method, string uri)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), uri);
        if (method == "POST") request.Content = JsonContent.Create(new { planHandle = "pro" });

        var response = await _application.CreateClient().SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsPlans()
    {
        var response = await NewClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var plans = (await ReadAsync(response))["subscriptionPlans"]!.AsArray();
        CollectionAssert.AreEqual(new[] { "gold", "basic", "pro" }, plans.Select(p => (string?)p!["handle"]).ToArray());
        Assert.AreEqual(29.50m, (decimal)plans[1]!["price"]!);
        Assert.AreEqual("EUR", (string?)plans[1]!["currency"]);
        Assert.AreEqual("month", (string?)plans[1]!["intervalUnit"]);
        Assert.IsTrue((bool)plans[0]!["requiresPaymentMethod"]!);
    }

    [TestMethod]
    public async Task SubscribesAndShowsSubscription()
    {
        var client = NewClient();

        var response = await SubscribeAsync(client, "pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var created = await ReadAsync(response);
        Assert.IsFalse((bool)created["alreadySubscribed"]!);
        var listed = (await ReadAsync(await client.GetAsync("api/my-subscriptions")))["subscriptions"]!.AsArray().Single()!;
        foreach (var subscription in new[] { created["subscription"]!, listed })
        {
            Assert.AreEqual("pro", (string?)subscription["planHandle"]);
            Assert.AreEqual("Pro Plan", (string?)subscription["planName"]);
            Assert.AreEqual(299m, (decimal)subscription["price"]!);
            Assert.AreEqual("active", (string?)subscription["state"]);
            Assert.AreEqual(new DateTimeOffset(2030, 1, 31, 22, 0, 0, TimeSpan.Zero), (DateTimeOffset)subscription["nextBillingDate"]!);
        }
        Assert.AreEqual("demouser@microsoft.com", (string?)_maxio.Customers.Single()["email"]);
    }

    [TestMethod]
    public async Task ConcurrentRequestsCreateOneCustomerAndSubscription()
    {
        // The user name is spelled differently, as it is in tokens when the user typed it that way.
        var clients = new[] { NewClient(), NewClient("DemoUser@Microsoft.com") };

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => SubscribeAsync(clients[i % 2], "pro")));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(7, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, _maxio.Customers.Count);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task CanSubscribeAgainAfterCancellation()
    {
        var client = NewClient();
        await SubscribeAsync(client, "pro");
        _maxio.Subscriptions[0]["state"] = "canceled";

        var response = await SubscribeAsync(client, "pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var listed = (await ReadAsync(await client.GetAsync("api/my-subscriptions")))["subscriptions"]!.AsArray();
        CollectionAssert.AreEqual(new[] { "active", "canceled" }, listed.Select(s => (string?)s!["state"]).ToArray());
        Assert.IsNull(listed[1]!["nextBillingDate"]);
    }

    [TestMethod]
    public async Task ConfirmsSubscriptionWhenResponseIsLost()
    {
        _maxio.LoseCreateSubscriptionResponse = true;

        var response = await SubscribeAsync(NewClient(), "pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task DoesNotShowSubscriptionsOfOthers()
    {
        await SubscribeAsync(NewClient(), "pro");

        var response = await NewClient("admin@microsoft.com").GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(0, (await ReadAsync(response))["subscriptions"]!.AsArray().Count);
    }

    [DataTestMethod]
    [DataRow("{}", HttpStatusCode.BadRequest)]
    [DataRow("{\"planHandle\": \" \"}", HttpStatusCode.BadRequest)]
    [DataRow("{\"planHandle\": ", HttpStatusCode.BadRequest)]
    [DataRow("{\"planHandle\": \"unknown\"}", HttpStatusCode.NotFound)]
    [DataRow("{\"planHandle\": \"gold\"}", HttpStatusCode.UnprocessableEntity)]
    public async Task RejectsInvalidRequests(string body, HttpStatusCode expected)
    {
        var response = await NewClient().PostAsync("api/subscriptions", new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(0, _maxio.Customers.Count);
    }

    [TestMethod]
    public async Task RejectsTokenOfDeletedUser()
    {
        var response = await SubscribeAsync(NewClient("gone@example.com"), "pro");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, _maxio.Customers.Count);
    }

    [TestMethod]
    public async Task RetriesFailedReads()
    {
        var failures = 0;
        _maxio.Intercept = request => request.RequestUri!.AbsolutePath.EndsWith("/products.json") && failures++ < 2
            ? new HttpResponseMessage(HttpStatusCode.BadGateway) : null;

        Assert.AreEqual(HttpStatusCode.OK, (await NewClient().GetAsync("api/subscription-plans")).StatusCode);
    }

    [DataTestMethod]
    [DataRow(HttpStatusCode.TooManyRequests)]
    [DataRow(HttpStatusCode.Unauthorized)]
    [DataRow(HttpStatusCode.InternalServerError)]
    public async Task ReportsUnavailabilityWithoutDetails(HttpStatusCode maxioStatus)
    {
        _maxio.Intercept = _ => new HttpResponseMessage(maxioStatus) { Content = new StringContent("internal detail") };

        var response = await NewClient().GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("detail"));
    }

    [TestMethod]
    public async Task ReportsUnavailabilityWhenNotConfigured()
    {
        _settings.ApiKey = "";

        var client = NewClient();

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync("api/catalog-brands")).StatusCode);
    }

    [DataTestMethod]
    [DataRow("acme", null, "https://acme.chargify.com/")]
    [DataRow("acme", "", "https://acme.chargify.com/")]
    [DataRow("acme", "http://localhost:1234/maxio", "http://localhost:1234/maxio/")]
    [DataRow(null, "https://acme.ebilling.maxio.com/", "https://acme.ebilling.maxio.com/")]
    [DataRow(null, null, null)]
    [DataRow("acme", "not a url", null)]
    public void DeterminesBaseAddress(string? subdomain, string? baseUrl, string? expected)
    {
        Assert.AreEqual(expected, new MaxioSettings { Subdomain = subdomain, BaseUrl = baseUrl }.GetBaseAddress()?.ToString());
    }

    private HttpClient NewClient(string userName = "demouser@microsoft.com")
    {
        var client = _application.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.CreateToken(userName, Array.Empty<string>()));
        return client;
    }

    private static Task<HttpResponseMessage> SubscribeAsync(HttpClient client, string planHandle)
        => client.PostAsJsonAsync("api/subscriptions", new { planHandle });

    private static async Task<JsonNode> ReadAsync(HttpResponseMessage response)
        => JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
}
