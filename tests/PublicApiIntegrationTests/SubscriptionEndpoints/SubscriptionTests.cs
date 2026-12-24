using System;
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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private const string Plans = "/api/subscription-plans";
    private const string Mine = "/api/my-subscriptions";
    private const string Subscribe = "/api/subscriptions";
    private static readonly object Request = new { productHandle = "starter" };

    private static WebApplicationFactory<Program> Host(BillingHandler handler) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.PostConfigure<MaxioOptions>(options =>
            {
                options.BaseUrl = "https://billing.invalid/prefix";
                options.ApiKey = handler.Key;
                options.ProductFamilyHandle = "memberships";
            });
            services.AddHttpClient(nameof(MaxioClient)).ConfigurePrimaryHttpMessageHandler(() => handler);
        }));

    private static async Task LoginAsync(HttpClient client, string username = "demouser@microsoft.com")
    {
        using var response = await client.PostAsJsonAsync("/api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var token = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    [TestMethod]
    public async Task RequiresBearerAndRejectsCallerSuppliedIdentity()
    {
        var handler = new BillingHandler();
        using var host = Host(handler);
        using var client = ProgramTest.CreateClient(host);
        await LoginAsync(client);
        client.DefaultRequestHeaders.Authorization = null; // Even with the sign-in cookie.
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync(Plans)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(Subscribe, Request)).StatusCode);
        await LoginAsync(client);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Subscribe, new { productHandle = " " })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Subscribe, new { productHandle = "starter", customerId = 9 })).StatusCode);
        Assert.AreEqual(0, handler.Calls);
    }

    [TestMethod]
    public async Task ShowsOnlyEligiblePlansAndValidatesBeforeAnyWrite()
    {
        var handler = new BillingHandler();
        using var host = Host(handler);
        using var client = ProgramTest.CreateClient(host);
        await LoginAsync(client);
        var plans = (await client.GetFromJsonAsync<JsonElement>(Plans)).GetProperty("plans");
        Assert.AreEqual(1, plans.GetArrayLength());
        Assert.AreEqual("starter", plans[0].GetProperty("handle").GetString());
        Assert.AreEqual(1234, plans[0].GetProperty("priceInCents").GetInt32());
        foreach (var handle in new[] { "missing", "other", "archived", "card" })
        {
            var result = await client.PostAsJsonAsync(Subscribe, new { productHandle = handle });
            Assert.AreEqual(HttpStatusCode.NotFound, result.StatusCode);
        }
        Assert.AreEqual(0, handler.CustomerPosts);
        Assert.AreEqual(0, handler.SubscriptionPosts);
    }

    [TestMethod]
    public async Task DoubleClickReturnsOneEnrollmentAndAccountsStayIsolated()
    {
        var handler = new BillingHandler();
        using var host = Host(handler);
        using var client = ProgramTest.CreateClient(host);
        await LoginAsync(client);
        Assert.AreEqual(0, (await client.GetFromJsonAsync<JsonElement>(Mine)).GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(0, handler.CustomerPosts);
        var results = await Task.WhenAll(client.PostAsJsonAsync(Subscribe, Request), client.PostAsJsonAsync(Subscribe, Request));
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, results.Select(r => r.StatusCode).ToArray());
        var mine = (await client.GetFromJsonAsync<JsonElement>(Mine)).GetProperty("subscriptions");
        Assert.AreEqual(1, mine.GetArrayLength());
        var subscription = mine[0].Deserialize<ShopperSubscription>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.AreEqual(1199L, subscription.Plan.PriceInCents); // Subscription's price, not today's catalog price.
        Assert.AreEqual("active", subscription.State);
        Assert.AreEqual(DateTimeOffset.Parse("2030-02-03T04:05:06-05:00"), subscription.NextBillingAt);
        foreach (var result in results)
        {
            var body = await result.Content.ReadFromJsonAsync<JsonElement>();
            Assert.AreEqual(mine[0].GetRawText(), body.GetProperty("subscription").GetRawText());
        }
        Assert.AreEqual(1, handler.CustomerPosts);
        Assert.AreEqual(1, handler.SubscriptionPosts);
        handler.State = "canceled";
        var refreshed = (await client.GetFromJsonAsync<JsonElement>(Mine)).GetProperty("subscriptions")[0];
        Assert.AreEqual("canceled", refreshed.GetProperty("state").GetString());
        Assert.AreEqual(JsonValueKind.Null, refreshed.GetProperty("nextBillingAt").ValueKind);
        await LoginAsync(client, "admin@microsoft.com");
        Assert.AreEqual(0, (await client.GetFromJsonAsync<JsonElement>(Mine)).GetProperty("subscriptions").GetArrayLength());
    }

    [TestMethod]
    public async Task ReconcilesDuplicateCustomerAndLostSubscriptionResponseWithoutReposting()
    {
        var handler = new BillingHandler { LoseResponses = true };
        using var host = Host(handler);
        using var client = ProgramTest.CreateClient(host);
        await LoginAsync(client);
        var result = await client.PostAsJsonAsync(Subscribe, Request);
        Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
        Assert.AreEqual(55L, (await result.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription").GetProperty("id").GetInt64());
        Assert.AreEqual(1, handler.CustomerPosts);
        Assert.AreEqual(1, handler.SubscriptionPosts);
    }

    [TestMethod]
    public async Task RefusesWritesOutsideSandbox()
    {
        var handler = new BillingHandler { TestSite = false };
        using var host = Host(handler);
        using var client = ProgramTest.CreateClient(host);
        await LoginAsync(client);
        var result = await client.PostAsJsonAsync(Subscribe, Request);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, result.StatusCode);
        Assert.AreEqual(0, handler.CustomerPosts);
        Assert.AreEqual(0, handler.SubscriptionPosts);
    }

    [TestMethod]
    public async Task BacksOffAndNeverReturnsProviderErrors()
    {
        var handler = new BillingHandler { RateLimited = true };
        using var host = Host(handler);
        using var client = ProgramTest.CreateClient(host);
        await LoginAsync(client);
        for (var i = 0; i < 2; i++)
        {
            var result = await client.GetAsync(Mine);
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, result.StatusCode);
            Assert.IsFalse((await result.Content.ReadAsStringAsync()).Contains(handler.Key));
        }
        Assert.AreEqual(1, handler.Calls);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public readonly string Key = Guid.NewGuid().ToString();
        public int Calls, CustomerPosts, SubscriptionPosts;
        public bool LoseResponses, RateLimited;
        public bool TestSite = true;
        public string State = "active";
        private string? _reference;
        private bool _enrolled;

        private static object Product(string handle) => new
        {
            handle, name = "Starter", price_in_cents = 1234, interval = 1, interval_unit = "month",
            product_family = new { handle = handle == "other" ? "private" : "memberships" },
            archived_at = handle == "archived" ? "2020-04-01T12:00:00Z" : null, require_credit_card = handle == "card"
        };
        private object Customer => new { id = 42, reference = _reference };
        private object Subscription => new
        {
            subscription = new
            {
                id = 55, customer = Customer, product = Product("starter"), product_price_in_cents = 1199,
                currency = "EUR", state = State, next_assessment_at = State == "active" ? "2030-02-03T04:05:06-05:00" : null
            }
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            Assert.AreEqual("https://billing.invalid", request.RequestUri!.GetLeftPart(UriPartial.Authority));
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(Key + ":X")), request.Headers.Authorization!.ToString());
            if (RateLimited) return new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent(Key) };
            if (request.Method == HttpMethod.Get)
            {
                return request.RequestUri.AbsolutePath switch
                {
                    "/prefix/site.json" => Json(new { site = new { currency = "EUR", test = TestSite, relationship_invoicing_enabled = true } }),
                    "/prefix/product_families/handle:memberships/products.json" => Json(new[] { "starter", "other", "card", "archived" }.Select(h => new { product = Product(h) })),
                    "/prefix/products/handle/missing.json" => new(HttpStatusCode.NotFound),
                    var path when path.StartsWith("/prefix/products/handle/") => Json(new { product = Product(request.RequestUri.Segments.Last()[..^5]) }),
                    "/prefix/customers/lookup.json" => _reference != null && request.RequestUri.Query == "?reference=" + _reference
                        ? Json(new { customer = Customer }) : new(HttpStatusCode.NotFound),
                    "/prefix/customers/42/subscriptions.json" => Json(_enrolled ? new[] { Subscription } : Array.Empty<object>()),
                    "/prefix/subscriptions/55.json" => Json(Subscription),
                    _ => throw new AssertFailedException("Unexpected billing read")
                };
            }

            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
            Assert.IsTrue(Guid.TryParse(body.GetProperty("uniqueness_token").GetString(), out _));
            if (request.RequestUri.AbsolutePath == "/prefix/customers.json")
            {
                Interlocked.Increment(ref CustomerPosts);
                await Task.Delay(20, ct);
                var customer = body.GetProperty("customer");
                Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                _reference = customer.GetProperty("reference").GetString();
                Assert.IsTrue(Guid.TryParse(_reference, out _));
                return LoseResponses ? new(HttpStatusCode.Conflict) : Json(new { customer = Customer });
            }
            Assert.AreEqual("/prefix/subscriptions.json", request.RequestUri.AbsolutePath);
            Interlocked.Increment(ref SubscriptionPosts);
            var subscription = body.GetProperty("subscription");
            Assert.AreEqual(42, subscription.GetProperty("customer_id").GetInt32());
            Assert.AreEqual("starter", subscription.GetProperty("product_handle").GetString());
            Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
            _enrolled = true;
            if (LoseResponses) throw new HttpRequestException();
            return Json(Subscription);
        }

        private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}
