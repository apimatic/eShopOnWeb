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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeMaxio _maxio = new();
    private MaxioSettings _settings = null!;
    private WebApplicationFactory<Program> _application = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Initialize()
    {
        _settings = new MaxioSettings { ApiKey = "test-key", Subdomain = "test-site", ProductFamilyHandle = "test-family" };
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            // Overrides whatever the machine running the tests has in its user secrets.
            services.PostConfigure<MaxioSettings>(s =>
            {
                s.ApiKey = _settings.ApiKey;
                s.Subdomain = _settings.Subdomain;
                s.ProductFamilyHandle = _settings.ProductFamilyHandle;
                s.BaseUrl = _settings.BaseUrl;
            });
            services.AddHttpClient<IBillingGateway, MaxioBillingGateway>().ConfigurePrimaryHttpMessageHandler(() => _maxio);
        }));
        // https, so that UseHttpsRedirection never redirects: following a redirect drops the Authorization header
        _client = _application.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
    }

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    private Task<HttpResponseMessage> SubscribeAsync(string? planHandle)
        => _client.PostAsJsonAsync("api/subscriptions", new { planHandle });

    private static async Task<SubscriptionDto> ReadSubscriptionAsync(HttpResponseMessage response)
        => (await response.Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!.Subscription!;

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresToken(string method, string path)
    {
        _client.DefaultRequestHeaders.Authorization = null;
        var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = JsonContent.Create(new { planHandle = "silver" }) };

        var response = await _client.SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsPlansOfConfiguredFamilyAcrossPages()
    {
        var response = await _client.GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        Assert.AreEqual(201, response!.SubscriptionPlans.Count);
        var plan = response.SubscriptionPlans[0];
        Assert.AreEqual("silver", plan.Handle);
        Assert.AreEqual(29.50m, plan.Price);
        Assert.AreEqual("EUR", plan.Currency);
        Assert.AreEqual("month", plan.IntervalUnit);
        Assert.AreEqual(1, response.SubscriptionPlans.Count(p => p.Handle == "gold"));

        var request = _maxio.Requests[0];
        Assert.AreEqual("test-site.chargify.com", request.RequestUri!.Host);
        Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:X")), request.Headers.Authorization!.ToString());
    }

    [TestMethod]
    [DataRow("http://localhost:1234/base")]
    [DataRow("http://localhost:1234/base/")]
    public async Task UsesBaseUrlInsteadOfSubdomainWhenSet(string baseUrl)
    {
        _settings.BaseUrl = baseUrl;

        (await _client.GetAsync("api/subscription-plans")).EnsureSuccessStatusCode();

        Assert.IsTrue(_maxio.Requests.All(r => r.RequestUri!.AbsoluteUri.StartsWith("http://localhost:1234/base/")));
    }

    [TestMethod]
    public async Task SubscribesAndShowsSubscriptionInAccount()
    {
        var before = await _client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(0, before!.Subscriptions.Count);

        var response = await SubscribeAsync("silver");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var created = await ReadSubscriptionAsync(response);
        Assert.AreEqual("silver", created.PlanHandle);
        Assert.AreEqual("silver plan", created.PlanName);
        Assert.AreEqual(29.50m, created.Price);
        Assert.AreEqual("active", created.State);
        Assert.AreEqual(DateTimeOffset.Parse("2026-02-28T10:00:00+05:00"), created.NextBillingDate);
        Assert.AreEqual("demouser@microsoft.com", (string?)_maxio.Customers.Single()["email"]);

        var after = await _client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(created.Id, after!.Subscriptions.Single().Id);

        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());
        var otherUser = await _client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(0, otherUser!.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ConcurrentSubscribesCreateOneCustomerAndOneSubscription()
    {
        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => SubscribeAsync("silver")));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(9, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, (await Task.WhenAll(responses.Select(ReadSubscriptionAsync))).Select(s => s.Id).Distinct().Count());
        Assert.AreEqual(1, _maxio.Customers.Count);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task CanSubscribeAgainAfterCancellation()
    {
        var first = await ReadSubscriptionAsync(await SubscribeAsync("silver"));
        _maxio.Subscriptions.Single()["state"] = "canceled";

        var response = await SubscribeAsync("silver");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreNotEqual(first.Id, (await ReadSubscriptionAsync(response)).Id);
        var mine = await _client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
        Assert.IsNull(mine!.Subscriptions.Single(s => s.State == "canceled").NextBillingDate);
    }

    [TestMethod]
    [DataRow("no-such-plan", HttpStatusCode.NotFound)]
    [DataRow("", HttpStatusCode.BadRequest)]
    [DataRow(null, HttpStatusCode.BadRequest)]
    public async Task RejectsInvalidPlan(string? planHandle, HttpStatusCode expected)
    {
        Assert.AreEqual(expected, (await SubscribeAsync(planHandle)).StatusCode);
        Assert.AreEqual(0, _maxio.Customers.Count);
    }

    [TestMethod]
    public async Task PassesOnMaxioRejection()
    {
        _maxio.Intercept = r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/subscriptions.json"
            ? FakeMaxio.Json(HttpStatusCode.UnprocessableEntity, """{"errors":["A card is required."]}""") : null;

        var response = await SubscribeAsync("silver");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "A card is required.");
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Unauthorized, 1)]
    [DataRow(HttpStatusCode.UnprocessableEntity, 1)]
    [DataRow(HttpStatusCode.TooManyRequests, 1)]
    [DataRow(HttpStatusCode.BadGateway, 3)]
    public async Task ReportsMaxioFailureAsUnavailable(HttpStatusCode maxioStatus, int expectedAttempts)
    {
        _maxio.Intercept = _ => FakeMaxio.Json(maxioStatus, """{"errors":["internal detail"]}""");

        var response = await _client.GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("internal detail"));
        Assert.AreEqual(expectedAttempts, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task RecoversWhenConnectionDropsAfterSubscriptionWasCreated()
    {
        await SubscribeAsync("silver");
        _maxio.Subscriptions.Single()["state"] = "canceled";
        var posts = 0;
        _maxio.Intercept = r =>
        {
            if (r.Method != HttpMethod.Post) return null;
            posts++;
            var copy = _maxio.Subscriptions[0].DeepClone().AsObject();
            copy["id"] = 999;
            copy["state"] = "active";
            copy["reference"] = "eshopweb:demouser@microsoft.com:silver:2";
            _maxio.Subscriptions.Add(copy);
            throw new HttpRequestException("connection reset");
        };

        var response = await SubscribeAsync("silver");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(999, (await ReadSubscriptionAsync(response)).Id);
        Assert.AreEqual(1, posts);
    }

    [TestMethod]
    public async Task MissingConfigurationOnlyAffectsSubscriptions()
    {
        _settings.ApiKey = null;

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await _client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await _client.GetAsync("api/catalog-brands")).StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }
}
