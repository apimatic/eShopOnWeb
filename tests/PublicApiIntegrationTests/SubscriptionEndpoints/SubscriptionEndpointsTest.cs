using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionPlanEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Runs the endpoints against an in-memory stand-in for Maxio; no request leaves the process.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private static readonly FakeMaxio _maxio = new();
    private static WebApplicationFactory<Program> _application = new();

    [ClassInitialize]
    public static void ClassInitialize(TestContext _)
    {
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.PostConfigure<MaxioOptions>(options =>
                {
                    options.ApiKey = "test-key";
                    options.ProductFamilyHandle = "test-family";
                    options.BaseUrl = "https://maxio.test";
                });
                services.ConfigureAll<HttpClientFactoryOptions>(options =>
                    options.HttpMessageHandlerBuilderActions.Add(b => b.PrimaryHandler = _maxio));
            }));
    }

    [ClassCleanup]
    public static void ClassCleanup() => _application.Dispose();

    [TestInitialize]
    public void TestInitialize() => _maxio.Reset();

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("POST", "api/subscriptions")]
    [DataRow("GET", "api/my-subscriptions")]
    public async Task ReturnsUnauthorizedGivenNoToken(string method, string path)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST")
        {
            request.Content = JsonContent.Create(new { planHandle = "pro" });
        }

        var response = await _application.CreateClient().SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsPlans()
    {
        var response = await CreateClient().GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        var plan = response!.SubscriptionPlans.Single(p => p.Handle == "pro");
        Assert.AreEqual("Pro Plan", plan.Name);
        Assert.AreEqual(299m, plan.Price);
        Assert.AreEqual("USD", plan.Currency);
    }

    [TestMethod]
    public async Task SubscribesOnceGivenDoubleClickAndShowsItInMySubscriptions()
    {
        var client = CreateClient();

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Subscribe(client, "pro")));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(4, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, _maxio.CustomerCount);

        var mine = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
        var subscription = mine!.Subscriptions.Single();
        Assert.AreEqual("pro", subscription.PlanHandle);
        Assert.AreEqual(299m, subscription.Price);
        Assert.AreEqual("active", subscription.State);
        Assert.AreEqual(DateTimeOffset.Parse("2027-02-01T00:00:00Z"), subscription.NextBillingDate);
    }

    [TestMethod]
    [DataRow("""{"planHandle":"missing"}""", HttpStatusCode.NotFound)]
    [DataRow("""{"planHandle":"card-only"}""", HttpStatusCode.UnprocessableEntity)]
    [DataRow("""{"planHandle":" "}""", HttpStatusCode.BadRequest)]
    [DataRow("{}", HttpStatusCode.BadRequest)]
    [DataRow("{bad", HttpStatusCode.BadRequest)]
    public async Task RejectsUnusableRequestWithoutCreatingCustomer(string body, HttpStatusCode expected)
    {
        var response = await CreateClient().PostAsync("api/subscriptions", new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(0, _maxio.CustomerCount);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.InternalServerError, HttpStatusCode.ServiceUnavailable)]
    [DataRow(HttpStatusCode.Unauthorized, HttpStatusCode.BadGateway)]
    public async Task ReportsMaxioFailureWithoutDetails(HttpStatusCode maxioStatus, HttpStatusCode expected)
    {
        _maxio.FailWith = maxioStatus;

        var response = await CreateClient().GetAsync("api/my-subscriptions");

        Assert.AreEqual(expected, response.StatusCode);
        StringAssert.DoesNotMatch(await response.Content.ReadAsStringAsync(), new("(?i)maxio"));
    }

    private static HttpClient CreateClient()
    {
        // HTTPS from the start: a redirect would drop the Authorization header.
        var client = _application.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string planHandle) =>
        client.PostAsJsonAsync("api/subscriptions", new { planHandle });

    private class FakeMaxio : HttpMessageHandler
    {
        private readonly Dictionary<string, object> _customers = new();
        private readonly Dictionary<string, object> _subscriptions = new();

        public HttpStatusCode? FailWith { get; set; }
        public int CustomerCount => _customers.Count;

        public void Reset()
        {
            FailWith = null;
            _customers.Clear();
            _subscriptions.Clear();
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? default
                : JsonDocument.Parse(await request.Content.ReadAsStringAsync(cancellationToken)).RootElement;
            var reference = HttpUtility.ParseQueryString(request.RequestUri!.Query)["reference"];
            lock (_customers)
            {
                if (FailWith is not null)
                {
                    return new HttpResponseMessage(FailWith.Value) { RequestMessage = request };
                }

                var (status, content) = $"{request.Method} {request.RequestUri.AbsolutePath}" switch
                {
                    "GET /site.json" => (200, new { site = new { currency = "USD", relationship_invoicing_enabled = true } }),
                    "GET /product_families/handle:test-family/products.json" => (200, new[]
                    {
                        new { product = Product("pro", false) }, new { product = Product("card-only", true) }
                    }),
                    "GET /customers/lookup.json" => Lookup(_customers, reference!),
                    "GET /subscriptions/lookup.json" => Lookup(_subscriptions, reference!),
                    "GET /customers/1/subscriptions.json" => (200, _subscriptions.Values.ToArray()),
                    "POST /customers.json" => Add(_customers, body.GetProperty("customer"),
                        r => new { customer = new { id = 1, reference = r } }),
                    "POST /subscriptions.json" => Add(_subscriptions, body.GetProperty("subscription"), r => new
                    {
                        subscription = new
                        {
                            id = 2,
                            state = "active",
                            reference = r,
                            product_price_in_cents = 29900,
                            currency = "USD",
                            next_assessment_at = "2027-02-01T00:00:00Z",
                            product = Product("pro", false)
                        }
                    }),
                    _ => (404, (object)new { })
                };
                return new HttpResponseMessage((HttpStatusCode)status) { Content = JsonContent.Create(content), RequestMessage = request };
            }
        }

        private static object Product(string handle, bool requireCard) => new
        {
            handle,
            name = "Pro Plan",
            price_in_cents = 29900,
            interval = 1,
            interval_unit = "month",
            require_credit_card = requireCard
        };

        private static (int, object) Lookup(Dictionary<string, object> records, string reference) =>
            records.TryGetValue(reference, out var record) ? (200, record) : (404, new { });

        private static (int, object) Add(Dictionary<string, object> records, JsonElement attributes, Func<string, object> create)
        {
            var reference = attributes.GetProperty("reference").GetString()!;
            var record = create(reference);
            return records.TryAdd(reference, record)
                ? (201, record)
                : (422, new { errors = new[] { "Reference: must be unique - that value has been taken." } });
        }
    }
}
