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
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTests
{
    private readonly BillingHandler _billing = new();
    private WebApplicationFactory<Program> _app = null!;

    [TestInitialize]
    public void Start()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Maxio:ApiKey"] = "example-key",
                ["Maxio:ProductFamilyHandle"] = "monthly",
                ["Maxio:Subdomain"] = "ignored",
                ["Maxio:BaseUrl"] = "https://billing.invalid/proxy"
            }));
            builder.ConfigureServices(services => services.AddHttpClient<MaxioClient>()
                .ConfigurePrimaryHttpMessageHandler(() => _billing));
        });
    }

    [TestCleanup]
    public void Stop() => _app.Dispose();

    private async Task<HttpClient> SignInAsync(string username = "demouser@microsoft.com")
    {
        var client = _app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = false });
        var login = await client.PostAsJsonAsync("/api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var auth = await login.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.GetProperty("token").GetString());
        return client;
    }

    [TestMethod]
    public async Task AllRoutesRequireBearerTokenEvenWithSignInCookie()
    {
        using var client = _app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await client.PostAsJsonAsync("/api/authenticate", new { username = "demouser@microsoft.com", password = AuthorizationConstants.DEFAULT_PASSWORD });
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "starter" })).StatusCode);
        Assert.AreEqual(0, _billing.Requests);
    }

    [TestMethod]
    public async Task OnlyOffersAvailableFamilyPlansAndValidatesBeforeCreatingCustomer()
    {
        using var client = await SignInAsync();
        var catalog = await client.GetFromJsonAsync<JsonElement>("/api/subscription-plans");
        var plans = catalog.GetProperty("plans");
        Assert.AreEqual(1, plans.GetArrayLength());
        Assert.AreEqual("starter", plans[0].GetProperty("productHandle").GetString());
        Assert.AreEqual(1234, plans[0].GetProperty("priceInCents").GetInt32());
        foreach (var handle in new[] { "", "  ", "retired", "other", "needs-card", "unknown" })
        {
            var result = await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = handle });
            Assert.AreEqual(HttpStatusCode.BadRequest, result.StatusCode);
        }
        Assert.AreEqual(0, _billing.CustomerWrites);
        Assert.AreEqual(0, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ConcurrentClicksCreateOneInvoiceSubscriptionAndOnlyOwnerSeesIt()
    {
        using var client = await SignInAsync();
        var body = new { productHandle = "starter", customerId = 999, userId = "other", email = "other@example.org" };
        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => client.PostAsJsonAsync("/api/subscriptions", body)));
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(3, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        foreach (var response in responses)
        {
            var item = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
            Assert.AreEqual(72, item.GetProperty("id").GetInt32());
            Assert.AreEqual("active", item.GetProperty("state").GetString());
            Assert.AreEqual(1234, item.GetProperty("plan").GetProperty("priceInCents").GetInt32());
            Assert.AreEqual("EUR", item.GetProperty("currency").GetString());
            Assert.AreEqual(DateTimeOffset.Parse("2030-03-01T12:00:00+01:00"), item.GetProperty("nextBillingDate").GetDateTimeOffset());
        }
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.SubscriptionWrites);

        _billing.State = "canceled";
        var account = await client.GetFromJsonAsync<JsonElement>("/api/my-subscriptions");
        Assert.AreEqual("canceled", account.GetProperty("subscriptions")[0].GetProperty("state").GetString());
        using var other = await SignInAsync("admin@microsoft.com");
        var empty = await other.GetFromJsonAsync<JsonElement>("/api/my-subscriptions?customerId=42");
        Assert.AreEqual(0, empty.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(1, _billing.CustomerWrites);
    }

    [TestMethod]
    public async Task ReconcilesConcurrentReferenceConflictsFromAnotherServer()
    {
        using var client = await SignInAsync();
        _billing.LoseRace = true;
        var response = await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "starter" });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task LostResponseDoesNotReplayPostAndRetryFindsCommittedSubscription()
    {
        using var client = await SignInAsync();
        _billing.LoseResponse = true;
        var body = new { productHandle = "starter" };
        var first = await client.PostAsJsonAsync("/api/subscriptions", body);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        Assert.IsFalse((await first.Content.ReadAsStringAsync()).Contains("private diagnostic"));
        Assert.AreEqual(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/subscriptions", body)).StatusCode);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        private string? _reference;
        public int Requests, CustomerWrites, SubscriptionWrites;
        public bool LoseRace, LoseResponse;
        public string State = "active";

        private static object Product(string handle, string family = "monthly", bool card = false, string? archived = null) => new
        {
            handle, name = "Sample", product_family = new { handle = family }, require_credit_card = card,
            archived_at = archived, price_in_cents = 1234, interval = 1, interval_unit = "month"
        };

        private object Customer => new { id = 42, reference = _reference };
        private object Subscription => new
        {
            subscription = new { id = 72, customer = Customer, product = Product("starter"), state = State,
                currency = "EUR", next_assessment_at = "2030-03-01T12:00:00+01:00" }
        };

        private static HttpResponseMessage Json(object result) => new(HttpStatusCode.OK) { Content = JsonContent.Create(result) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("example-key:x")), request.Headers.Authorization?.ToString());
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            switch (request.Method.Method + " " + uri.AbsolutePath)
            {
                case "GET /proxy/product_families/handle:monthly/products.json":
                    return Json(new[] { Product("starter"), Product("retired", archived: "2025-01-02T00:00:00Z"),
                        Product("other", "annual"), Product("needs-card", card: true) }.Select(product => new { product }));
                case "GET /proxy/customers/lookup.json":
                    return _reference != null && uri.Query == "?reference=" + _reference
                        ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                case "POST /proxy/customers.json":
                    Interlocked.Increment(ref CustomerWrites);
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken)).GetProperty("customer");
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    _reference = customer.GetProperty("reference").GetString();
                    Assert.IsTrue(_reference!.StartsWith("eshop-"));
                    return LoseRace ? new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) : Json(new { customer = Customer });
                case "GET /proxy/customers/42/subscriptions.json":
                    return Json(SubscriptionWrites > 0 ? new[] { Subscription } : Array.Empty<object>());
                case "POST /proxy/subscriptions.json":
                    var sub = (await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken)).GetProperty("subscription");
                    Assert.AreEqual(42, sub.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("starter", sub.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", sub.GetProperty("payment_collection_method").GetString());
                    Assert.AreEqual("eshop-42-starter", sub.GetProperty("reference").GetString());
                    Interlocked.Increment(ref SubscriptionWrites);
                    if (LoseResponse) throw new HttpRequestException("private diagnostic");
                    return LoseRace ? new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) : Json(Subscription);
                default: throw new InvalidOperationException("Unexpected billing operation");
            }
        }
    }
}
