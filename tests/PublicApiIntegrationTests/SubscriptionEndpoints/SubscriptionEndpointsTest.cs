using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Drives the endpoints through the whole application, with Maxio replaced at the HTTP level.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private FakeMaxio _maxio = null!;
    private WebApplicationFactory<Program> _application = null!;

    [TestInitialize]
    public void Initialize()
    {
        _maxio = new FakeMaxio();
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                // Overrides whatever user-secrets or the environment provide: tests never reach Maxio.
                services.PostConfigure<MaxioOptions>(options =>
                {
                    options.ApiKey = "test-key";
                    options.Subdomain = "test";
                    options.ProductFamilyHandle = "test-family";
                    options.BaseUrl = null;
                });
                services.AddHttpClient<IBillingGateway, MaxioBillingGateway>()
                    .ConfigurePrimaryHttpMessageHandler(() => new FakeMaxio.Handler(_maxio));
            }));
    }

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    private HttpClient NewClient(bool authenticated = true)
    {
        var client = _application.CreateClient();
        if (authenticated)
        {
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        }
        return client;
    }

    private static StringContent Plan(string handle) =>
        new($$"""{"planHandle":"{{handle}}"}""", Encoding.UTF8, "application/json");

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response) =>
        JsonSerializer.Deserialize<T>(await response.Content.ReadAsStringAsync(), Json)!;

    [TestMethod]
    public async Task RequiresAToken()
    {
        var client = NewClient(authenticated: false);

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/subscriptions", Plan("pro"))).StatusCode);
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsItInTheAccount()
    {
        var client = NewClient();

        var plans = await ReadAsync<ListSubscriptionPlansResponse>(await client.GetAsync("api/subscription-plans"));
        var first = await client.PostAsync("api/subscriptions", Plan("pro"));
        var second = await client.PostAsync("api/subscriptions", Plan("pro"));
        var mine = await ReadAsync<ListMySubscriptionsResponse>(await client.GetAsync("api/my-subscriptions"));

        Assert.AreEqual("pro", plans.Plans.Single().Handle);
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.IsTrue((await ReadAsync<CreateSubscriptionResponse>(second)).AlreadySubscribed);

        var subscription = mine.Subscriptions.Single();
        Assert.AreEqual("pro", subscription.PlanHandle);
        Assert.AreEqual(299.00m, subscription.Price);
        Assert.AreEqual("active", subscription.State);
        Assert.IsNotNull(subscription.NextBillingDate);
        Assert.AreEqual(1, _maxio.CustomersCreated);
        Assert.AreEqual(1, _maxio.SubscriptionsCreated);
    }

    [TestMethod]
    public async Task RejectsBadRequests()
    {
        var client = NewClient();

        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsync("api/subscriptions", Plan(""))).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.PostAsync("api/subscriptions", Plan("nope"))).StatusCode);
        Assert.AreEqual(0, _maxio.CustomersCreated);
    }

    [TestMethod]
    public async Task ReportsAnOutageWithoutLeakingDetail()
    {
        _maxio.Status = HttpStatusCode.Unauthorized;

        var response = await NewClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "Subscription billing is not available.");
    }

    private class FakeMaxio
    {
        private readonly List<string> _subscriptions = new();

        public HttpStatusCode? Status { get; set; }
        public int CustomersCreated { get; private set; }
        public int SubscriptionsCreated => _subscriptions.Count;

        private (HttpStatusCode, string) Handle(HttpMethod method, string path)
        {
            if (Status is { } status) return (status, "");

            if (path == "/site.json")
                return (HttpStatusCode.OK, """{"site":{"currency":"USD","relationship_invoicing_enabled":true}}""");
            if (path == "/product_families/handle:test-family/products.json")
                return (HttpStatusCode.OK,
                    """[{"product":{"handle":"pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month"}}]""");
            if (path == "/customers/lookup.json")
                return CustomersCreated == 0
                    ? (HttpStatusCode.NotFound, "")
                    : (HttpStatusCode.OK, """{"customer":{"id":1,"reference":"demouser@microsoft.com"}}""");
            if (method == HttpMethod.Post && path == "/customers.json")
            {
                CustomersCreated++;
                return (HttpStatusCode.Created, """{"customer":{"id":1,"reference":"demouser@microsoft.com"}}""");
            }
            if (method == HttpMethod.Post && path == "/subscriptions.json")
            {
                _subscriptions.Add(
                    """{"subscription":{"id":10,"state":"active","currency":"USD","product_price_in_cents":29900,"next_assessment_at":"2027-02-01T00:00:00Z","product":{"handle":"pro","name":"Pro","interval":1,"interval_unit":"month"}}}""");
                return (HttpStatusCode.Created, _subscriptions[^1]);
            }
            if (path == "/customers/1/subscriptions.json")
                return (HttpStatusCode.OK, $"[{string.Join(",", _subscriptions)}]");

            return (HttpStatusCode.NotFound, "");
        }

        // The HTTP client factory disposes handlers, so each gets its own over the shared state.
        public class Handler : HttpMessageHandler
        {
            private readonly FakeMaxio _maxio;

            public Handler(FakeMaxio maxio) => _maxio = maxio;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                var (status, body) = _maxio.Handle(request.Method, request.RequestUri!.AbsolutePath);
                return Task.FromResult(new HttpResponseMessage(status)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                });
            }
        }
    }
}
