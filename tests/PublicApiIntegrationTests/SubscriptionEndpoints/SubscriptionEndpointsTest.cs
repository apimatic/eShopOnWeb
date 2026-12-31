using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionPlanEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeMaxio _maxio = new();
    private WebApplicationFactory<Program> _application = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Initialize() => Start(options =>
    {
        options.ApiKey = "test-key";
        options.ProductFamilyHandle = FakeMaxio.FAMILY;
        options.Subdomain = "must-not-be-used";
        options.BaseUrl = "https://maxio.test" + FakeMaxio.BASE_PATH;
    });

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    // Replaces the settings altogether, so that tests never reach a real site set up in user-secrets.
    private void Start(Action<MaxioOptions> configure)
    {
        _application?.Dispose();
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.Configure<MaxioOptions>(options =>
            {
                options.ApiKey = options.ProductFamilyHandle = string.Empty;
                options.Subdomain = options.BaseUrl = null;
                configure(options);
            });
            services.AddHttpClient("MaxioClient").ConfigurePrimaryHttpMessageHandler(() => _maxio);
        }));
        // Following a redirect to https would drop the token.
        _client = _application.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
    }

    [TestMethod]
    public async Task AllEndpointsRequireToken()
    {
        _client.DefaultRequestHeaders.Authorization = null;

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe("gold")).StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsPlansOfConfiguredFamily()
    {
        var response = await _client.GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        CollectionAssert.AreEqual(new[] { "card-only", "gold" }, response!.SubscriptionPlans.Select(p => p.Handle).ToList());
        var gold = response.SubscriptionPlans.Last();
        Assert.AreEqual(123.45m, gold.Price);
        Assert.AreEqual("EUR", gold.Currency);
        Assert.IsNull(gold.TrialIntervalUnit);
        Assert.IsFalse(gold.RequiresPaymentMethod);
        Assert.IsTrue(response.SubscriptionPlans.First().RequiresPaymentMethod);
        var expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:X"));
        Assert.IsTrue(_maxio.Requests.All(r => r.Authorization == expected));
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsItInMySubscriptions()
    {
        Assert.AreEqual(0, (await GetMySubscriptions()).Subscriptions.Count);

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Subscribe("gold")));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(4, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, _maxio.CustomerCount);
        Assert.AreEqual(1, _maxio.SubscriptionCount);
        var customer = _maxio.Requests.Single(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/customers.json")).Body!["customer"]!;
        Assert.AreEqual("demouser@microsoft.com", (string?)customer["email"]);

        var created = (await responses[0].Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!.Subscription;
        var mine = (await GetMySubscriptions()).Subscriptions.Single();
        foreach (var subscription in new[] { created, mine })
        {
            Assert.AreEqual("gold", subscription.PlanHandle);
            Assert.AreEqual(99m, subscription.Price);
            Assert.AreEqual("active", subscription.State);
            Assert.AreEqual(DateTimeOffset.Parse("2030-02-28T10:00:00+05:00"), subscription.NextBillingAt);
        }
    }

    [TestMethod]
    public async Task KeepsSubscriptionsOfUsersApart()
    {
        await Subscribe("gold");
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());

        Assert.AreEqual(0, (await GetMySubscriptions()).Subscriptions.Count);
        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe("gold")).StatusCode);
        Assert.AreEqual(2, _maxio.CustomerCount);
    }

    [TestMethod]
    public async Task CanSubscribeAgainAfterCancellation()
    {
        await Subscribe("gold");
        _maxio.CancelAll();

        Assert.IsNull((await GetMySubscriptions()).Subscriptions.Single().NextBillingAt);
        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe("gold")).StatusCode);
        Assert.AreEqual(2, _maxio.SubscriptionCount);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RecoversWhenResponseToCreationIsLost(bool connectionFails)
    {
        _maxio.Intercept = request => request.Method != HttpMethod.Post ? null
            : connectionFails ? throw new HttpRequestException("connection reset") : new HttpResponseMessage(HttpStatusCode.GatewayTimeout);

        var response = await Subscribe("gold");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(1, _maxio.CustomerCount);
        Assert.AreEqual(1, _maxio.SubscriptionCount);
    }

    [TestMethod]
    [DataRow("nope", HttpStatusCode.NotFound)]
    [DataRow("GOLD", HttpStatusCode.NotFound)]
    [DataRow("card-only", HttpStatusCode.UnprocessableEntity)]
    [DataRow("", HttpStatusCode.BadRequest)]
    [DataRow(null, HttpStatusCode.BadRequest)]
    public async Task RejectsPlansThatCannotBeSubscribedTo(string? planHandle, HttpStatusCode expected)
    {
        Assert.AreEqual(expected, (await Subscribe(planHandle)).StatusCode);
        Assert.AreEqual(0, _maxio.CustomerCount);
    }

    [TestMethod]
    public async Task DoesNotDiscloseWhyMaxioRejectedRequest()
    {
        _maxio.Intercept = request => request.Method == HttpMethod.Post ? FakeMaxio.Errors("Your trial has ended, please contact sales.") : null;

        var response = await Subscribe("gold");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.DoesNotMatch(await response.Content.ReadAsStringAsync(), new("trial"));
    }

    [TestMethod]
    [DataRow(HttpStatusCode.TooManyRequests, 1)]
    [DataRow(HttpStatusCode.Unauthorized, 1)]
    [DataRow(HttpStatusCode.BadGateway, 3)]
    public async Task ReportsMaxioBeingUnavailable(HttpStatusCode status, int expectedAttempts)
    {
        _maxio.Intercept = _ => new HttpResponseMessage(status);

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(expectedAttempts, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task RetriesReadAfterTransientFailure()
    {
        var failures = 1;
        _maxio.Intercept = _ => failures-- > 0 ? new HttpResponseMessage(HttpStatusCode.BadGateway) : null;

        Assert.AreEqual(0, (await GetMySubscriptions()).Subscriptions.Count);
    }

    [TestMethod]
    [DataRow("", "https://maxio.test", "site")]
    [DataRow("key", null, null)]
    [DataRow("key", null, "evil.example/")]
    [DataRow("key", "not a url", "site")]
    public async Task OnlyBillingFailsWhenNotConfigured(string apiKey, string? baseUrl, string? subdomain)
    {
        Start(options =>
        {
            options.ApiKey = apiKey;
            options.ProductFamilyHandle = FakeMaxio.FAMILY;
            options.BaseUrl = baseUrl;
            options.Subdomain = subdomain;
        });

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await _client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await _client.GetAsync("api/catalog-brands")).StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    [TestMethod]
    [DataRow(null, "acme", "https://acme.chargify.com/")]
    [DataRow("", "acme", "https://acme.chargify.com/")]
    [DataRow("http://localhost:1234", "acme", "http://localhost:1234/")]
    [DataRow("https://acme.ebilling.maxio.com/", null, "https://acme.ebilling.maxio.com/")]
    public void DerivesBaseAddressFromSubdomainUnlessOverridden(string? baseUrl, string? subdomain, string expected)
    {
        var options = new MaxioOptions { BaseUrl = baseUrl, Subdomain = subdomain };

        Assert.AreEqual(expected, options.GetBaseAddress().AbsoluteUri);
    }

    private Task<HttpResponseMessage> Subscribe(string? planHandle) =>
        _client.PostAsJsonAsync("api/subscriptions", new JsonObject { ["planHandle"] = planHandle });

    private async Task<ListMySubscriptionsResponse> GetMySubscriptions() =>
        (await _client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions"))!;
}
