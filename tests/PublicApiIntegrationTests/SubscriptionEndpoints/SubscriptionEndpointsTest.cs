using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private const string BaseUrl = "https://billing.test/some/prefix";

    private readonly FakeMaxio _maxio = new();
    private WebApplicationFactory<Program> _application = null!;

    [TestCleanup]
    public void Cleanup() => _application?.Dispose();

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresAToken(string method, string path)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = null;

        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path)
        {
            Content = method == "POST" ? JsonContent.Create(new { planHandle = "pro" }) : null
        });

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsPlansUsingTheConfiguredBaseUrlFamilyAndKey()
    {
        var body = await CreateClient().GetFromJsonAsync<JsonElement>("api/subscription-plans");

        CollectionAssert.AreEqual(new[] { "starter", "card-only", "pro" },
            body.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString()).ToArray());
        var request = _maxio.Requests.Single();
        StringAssert.StartsWith(request.Url, $"{BaseUrl}/product_families/handle:{FakeMaxio.Family}/products.json");
        Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:X")), request.Authorization);
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsItInTheAccount()
    {
        var client = CreateClient();

        var first = await Subscribe(client, "pro");
        var second = await Subscribe(client, "pro");

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.IsTrue((await second.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("alreadySubscribed").GetBoolean());
        Assert.AreEqual("demouser@microsoft.com", _maxio.Customers.Single().Reference);
        Assert.AreEqual("remittance", _maxio.Subscriptions.Single().CollectionMethod);

        var mine = await client.GetFromJsonAsync<JsonElement>("api/my-subscriptions");
        var subscription = mine.GetProperty("subscriptions").EnumerateArray().Single();
        Assert.AreEqual("pro", subscription.GetProperty("planHandle").GetString());
        Assert.AreEqual(299m, subscription.GetProperty("price").GetDecimal());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual(2030, subscription.GetProperty("nextBillingDate").GetDateTimeOffset().Year);
    }

    [TestMethod]
    public async Task ConcurrentRequestsCreateOneCustomerAndOneSubscription()
    {
        var client = CreateClient();

        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Subscribe(client, "pro")));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(9, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, _maxio.Customers.Count);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ReconcilesACreateWhoseResponseWasLost()
    {
        var client = CreateClient();
        _maxio.LoseNextCreateResponse = true;

        var response = await Subscribe(client, "pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    [DataRow("unknown", HttpStatusCode.NotFound)]
    [DataRow("card-only", HttpStatusCode.UnprocessableEntity)]
    [DataRow("", HttpStatusCode.BadRequest)]
    public async Task RejectsPlansThatCannotBeSubscribedTo(string plan, HttpStatusCode expected)
    {
        var response = await Subscribe(CreateClient(), plan);

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(0, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ReportsRateLimitingAsUnavailableWithARetryHint()
    {
        var client = CreateClient();
        _maxio.Failure = HttpStatusCode.TooManyRequests;

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsNotNull(response.Headers.RetryAfter);
        Assert.AreEqual(1, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ReportsMissingSettingsWithoutCallingMaxio()
    {
        var response = await CreateClient(apiKey: "").GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string planHandle) =>
        client.PostAsJsonAsync("api/subscriptions", new { planHandle });

    private HttpClient CreateClient(string apiKey = "test-key")
    {
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                // Overrides whatever user-secrets or the environment hold, so no test reaches Maxio.
                services.PostConfigure<MaxioOptions>(options =>
                {
                    options.ApiKey = apiKey;
                    options.Subdomain = null;
                    options.BaseUrl = BaseUrl;
                    options.ProductFamilyHandle = FakeMaxio.Family;
                    options.PaymentCollectionMethod = "remittance";
                });
                services.AddHttpClient<IBillingGateway, MaxioBillingGateway>()
                    .ConfigurePrimaryHttpMessageHandler(() => _maxio);
            }));

        var client = _application.CreateClient(new WebApplicationFactoryClientOptions
        {
            // HTTPS from the start: a redirect would drop the Authorization header.
            BaseAddress = new Uri("https://localhost")
        });
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }
}
