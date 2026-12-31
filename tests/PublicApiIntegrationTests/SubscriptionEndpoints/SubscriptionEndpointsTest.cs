using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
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
    private readonly FakeMaxio _maxio = new();
    private WebApplicationFactory<Program> _application = null!;

    [TestInitialize]
    public void Initialize() => _application = CreateApplication(settings =>
    {
        settings.ApiKey = "test-key";
        settings.Subdomain = "unused";
        settings.ProductFamilyHandle = "test-family";
        settings.BaseUrl = "https://maxio.test" + FakeMaxio.BASE_PATH;
    });

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    private WebApplicationFactory<Program> CreateApplication(Action<MaxioSettings> configure)
        => new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            // Applied last, so a developer's user-secrets can never direct these tests at a real site.
            services.PostConfigure(configure);
            services.AddHttpClient<IBillingGateway, MaxioBillingGateway>().ConfigurePrimaryHttpMessageHandler(() => _maxio);
        }));

    private HttpClient Client(string? token)
    {
        var client = _application.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost") // a redirect to HTTPS would drop the bearer token
        });
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return client;
    }

    private HttpClient UserClient() => Client(ApiTokenHelper.GetNormalUserToken());

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string plan)
        => client.PostAsync("api/subscriptions", new StringContent($"{{\"planHandle\":\"{plan}\"}}", Encoding.UTF8, "application/json"));

    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await response.Content.ReadAsStringAsync())!;

    [TestMethod]
    public async Task RequiresToken()
    {
        var client = Client(null);

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe(client, "pro")).StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsPlansOfConfiguredFamily()
    {
        var response = await UserClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var plans = (await Read(response))["subscriptionPlans"]!.AsArray();
        CollectionAssert.AreEqual(new[] { "card", "basic", "pro" }, plans.Select(p => (string)p!["handle"]!).ToArray());
        Assert.AreEqual(29.5m, (decimal)plans[1]!["price"]!);
        Assert.AreEqual("EUR", (string)plans[1]!["currency"]!);
        Assert.IsTrue((bool)plans[0]!["requiresPaymentMethod"]!);

        var expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:X"));
        Assert.IsTrue(_maxio.Requests.All(r => r.Headers.Authorization!.ToString() == expected));
    }

    [TestMethod]
    public async Task SubscribesAndShowsSubscriptionInAccount()
    {
        var client = UserClient();
        Assert.AreEqual(0, (await Read(await client.GetAsync("api/my-subscriptions")))["subscriptions"]!.AsArray().Count);

        var response = await Subscribe(client, "pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var subscription = (await Read(response))["subscription"]!;
        Assert.AreEqual("pro", (string)subscription["planHandle"]!);
        Assert.AreEqual(299m, (decimal)subscription["price"]!);
        Assert.AreEqual("active", (string)subscription["state"]!);
        Assert.AreEqual(DateTimeOffset.Parse("2027-02-01T02:43:29+05:00"), (DateTimeOffset)subscription["nextBillingDate"]!);

        var mine = (await Read(await client.GetAsync("api/my-subscriptions")))["subscriptions"]!.AsArray();
        Assert.AreEqual((long)subscription["id"]!, (long)mine.Single()!["id"]!);

        var tokens = _maxio.Bodies.Select(b => (string?)b["uniqueness_token"]).ToArray();
        Assert.AreEqual(2, tokens.Distinct().Count(t => !string.IsNullOrEmpty(t)));
        Assert.AreEqual("demouser@microsoft.com", (string)_maxio.Bodies.First()["customer"]!["email"]!);
    }

    [TestMethod]
    public async Task ConcurrentSubscribesCreateOneCustomerAndSubscription()
    {
        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Subscribe(UserClient(), "pro")));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(7, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, _maxio.CustomerCount);
        Assert.AreEqual(1, _maxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task KeepsShoppersApart()
    {
        await Subscribe(UserClient(), "pro");
        var admin = Client(ApiTokenHelper.GetAdminUserToken());

        Assert.AreEqual(0, (await Read(await admin.GetAsync("api/my-subscriptions")))["subscriptions"]!.AsArray().Count);
        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe(admin, "pro")).StatusCode);
        Assert.AreEqual(2, _maxio.CustomerCount);
    }

    [TestMethod]
    public async Task AllowsResubscribingAfterCancellation()
    {
        await Subscribe(UserClient(), "pro");
        _maxio.CancelAll();

        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe(UserClient(), "pro")).StatusCode);
        Assert.AreEqual(1, _maxio.CustomerCount);
        Assert.AreEqual(2, _maxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task RecoversWhenSubscriptionWasCreatedButResponseWasLost()
    {
        await Subscribe(UserClient(), "basic"); // creates the customer
        var lost = false;
        _maxio.Intercept = request =>
        {
            if (!lost && request.Method == HttpMethod.Post)
            {
                lost = true;
                _maxio.Intercept = _ => null;
                // Let the create happen, then answer as if a proxy had timed out.
                using var client = new HttpMessageInvoker(_maxio, disposeHandler: false);
                var replay = new HttpRequestMessage(request.Method, request.RequestUri)
                {
                    Content = new StringContent(_maxio.Bodies.Last().ToJsonString(), Encoding.UTF8, "application/json")
                };
                client.SendAsync(replay, default).GetAwaiter().GetResult();
                return FakeMaxio.Respond(HttpStatusCode.GatewayTimeout);
            }
            return null;
        };

        var response = await Subscribe(UserClient(), "pro");

        Assert.IsTrue(lost);
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(2, _maxio.SubscriptionCount);
    }

    [DataTestMethod]
    [DataRow("{\"planHandle\":\"nope\"}", HttpStatusCode.NotFound)]
    [DataRow("{\"planHandle\":\"card\"}", HttpStatusCode.UnprocessableEntity)]
    [DataRow("{\"planHandle\":\" \"}", HttpStatusCode.BadRequest)]
    [DataRow("{}", HttpStatusCode.BadRequest)]
    [DataRow("{oops", HttpStatusCode.BadRequest)]
    public async Task RefusesInvalidRequestWithoutCreatingAnything(string body, HttpStatusCode expected)
    {
        var response = await UserClient().PostAsync("api/subscriptions", new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual((int)expected, (int)(await Read(response))["StatusCode"]!);
        Assert.AreEqual(0, _maxio.CustomerCount);
    }

    [DataTestMethod]
    [DataRow(HttpStatusCode.Unauthorized, 1)]
    [DataRow(HttpStatusCode.TooManyRequests, 1)]
    [DataRow(HttpStatusCode.InternalServerError, 3)]
    public async Task ReportsMaxioFailureAsUnavailable(HttpStatusCode status, int expectedAttempts)
    {
        _maxio.Intercept = _ => FakeMaxio.Respond(status, "internal detail");

        var response = await UserClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.AreEqual(expectedAttempts, _maxio.Requests.Count);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("internal detail"));
    }

    [TestMethod]
    public async Task RetriesTransientReadFailure()
    {
        var failures = 0;
        _maxio.Intercept = _ => failures++ == 0 ? FakeMaxio.Respond(HttpStatusCode.BadGateway) : null;

        Assert.AreEqual(HttpStatusCode.OK, (await UserClient().GetAsync("api/subscription-plans")).StatusCode);
    }

    [TestMethod]
    public async Task ServesCatalogButNotBillingWhenUnconfigured()
    {
        using var configured = _application;
        _application = CreateApplication(settings => settings.ApiKey = settings.Subdomain = settings.ProductFamilyHandle = string.Empty);

        Assert.AreEqual(HttpStatusCode.OK, (await UserClient().GetAsync("api/catalog-brands")).StatusCode);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await UserClient().GetAsync("api/subscription-plans")).StatusCode);
    }

    [DataTestMethod]
    [DataRow("acme", null, "https://acme.chargify.com/")]
    [DataRow("acme", " ", "https://acme.chargify.com/")]
    [DataRow("acme", "https://acme.ebilling.maxio.com", "https://acme.ebilling.maxio.com/")]
    [DataRow("", "http://localhost:9000/api/v1/billing", "http://localhost:9000/api/v1/billing/")]
    public void DerivesBaseAddress(string subdomain, string? baseUrl, string expected)
    {
        var settings = new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", Subdomain = subdomain, BaseUrl = baseUrl };

        Assert.IsTrue(new MaxioSettingsValidator().Validate(null, settings).Succeeded);
        Assert.AreEqual(expected, settings.GetBaseAddress().AbsoluteUri);
    }
}
