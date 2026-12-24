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
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTests
{
    private const string Plans = "/api/subscription-plans";
    private const string Mine = "/api/my-subscriptions";
    private const string Subscribe = "/api/subscriptions";
    private const string Shopper = "demouser@microsoft.com";
    private static readonly object Request = new { productHandle = "annual" };
    private static readonly object Product = new
    {
        name = "Annual", handle = "annual", price_in_cents = 12345, interval = 12, interval_unit = "month",
        product_family = new { handle = "memberships" }
    };

    private readonly StubHandler _stub = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Initialize()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.PostConfigure<MaxioOptions>(options =>
            {
                options.ApiKey = "fake-key";
                options.Subdomain = "ignored";
                options.BaseUrl = "https://billing.invalid/prefix";
                options.ProductFamilyHandle = "memberships";
            });
            services.AddHttpClient(nameof(MaxioClient)).ConfigurePrimaryHttpMessageHandler(() => _stub);
        }));
        _client = _app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
    }

    [TestCleanup]
    public void Cleanup() => _app.Dispose();

    [TestMethod]
    public async Task RequiresBearerEvenWithIdentityCookie()
    {
        await SignInAsync(Shopper);
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Plans)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.PostAsJsonAsync(Subscribe, Request)).StatusCode);
        Assert.AreEqual(0, _stub.Calls);
    }

    [TestMethod]
    public async Task ValidatesInputAndRestrictsEnrollmentToAvailableFamilyProducts()
    {
        await SignInAsync(Shopper);
        foreach (var body in new object[] { new { }, new { productHandle = " " }, new { productHandle = "annual", customerId = 17 } })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync(Subscribe, body)).StatusCode);
        Assert.AreEqual(0, _stub.Calls);

        _stub.Reply = (method, path, _) =>
        {
            Assert.AreEqual(HttpMethod.Get, method);
            if (path == "products.json?page=1&per_page=200")
                return Json(Enumerable.Repeat(new { product = new { handle = "other", product_family = new { handle = "unrelated" } } }, 200));
            Assert.AreEqual("products.json?page=2&per_page=200", path);
            return Json(new object[]
            {
                new { product = new { handle = "old", archived_at = "2023-02-01T00:00:00Z", product_family = new { handle = "memberships" } } },
                new { product = Product }
            });
        };
        var plans = (await _client.GetFromJsonAsync<JsonElement>(Plans)).GetProperty("plans");
        Assert.AreEqual(1, plans.GetArrayLength());
        Assert.AreEqual("annual", plans[0].GetProperty("handle").GetString());
        Assert.AreEqual(12345, plans[0].GetProperty("priceInCents").GetInt32());
        foreach (var handle in new[] { "other", "old", "unknown" })
            Assert.AreEqual(HttpStatusCode.NotFound, (await _client.PostAsJsonAsync(Subscribe, new { productHandle = handle })).StatusCode);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ConcurrentSignupAndAccountReadUseOneCustomerAndOneSubscription(bool ambiguousWrites)
    {
        await SignInAsync(Shopper);
        string? reference = null;
        string? customerToken = null;
        var customerWrites = 0;
        var subscriptionWrites = 0;
        var state = "active";
        _stub.Reply = (method, path, json) =>
        {
            object Customer() => new { id = 17, reference };
            object Subscription() => new
            {
                subscription = new
                {
                    id = 42, customer = Customer(), product = Product, product_price_in_cents = 12000, state,
                    next_assessment_at = "2031-01-05T20:30:00+03:00", currency = "EUR"
                }
            };

            if (method == HttpMethod.Get)
            {
                if (path.StartsWith("products.json?")) return Json(new[] { new { product = Product } });
                if (path.StartsWith("customers/lookup.json?reference="))
                    return reference != null && path.EndsWith("=" + reference) ? Json(new { customer = Customer() }) : new(HttpStatusCode.NotFound);
                Assert.AreEqual("customers/17/subscriptions.json", path);
                return Json(subscriptionWrites == 0 ? Array.Empty<object>() : new[] { Subscription() });
            }

            Assert.AreEqual(HttpMethod.Post, method);
            var token = json.GetProperty("uniqueness_token").GetString();
            Assert.IsTrue(Guid.TryParse(token, out _));
            if (path == "customers.json")
            {
                Interlocked.Increment(ref customerWrites);
                customerToken = token;
                var customer = json.GetProperty("customer");
                reference = customer.GetProperty("reference").GetString();
                Assert.IsTrue(Guid.TryParse(reference, out _));
                Assert.AreEqual(Shopper, customer.GetProperty("email").GetString());
                return ambiguousWrites ? new(HttpStatusCode.Conflict) : Json(new { customer = Customer() });
            }
            Assert.AreEqual("subscriptions.json", path);
            Assert.AreNotEqual(customerToken, token);
            var subscription = json.GetProperty("subscription");
            Assert.AreEqual(17, subscription.GetProperty("customer_id").GetInt32());
            Assert.AreEqual("annual", subscription.GetProperty("product_handle").GetString());
            Interlocked.Increment(ref subscriptionWrites);
            if (ambiguousWrites) throw new TaskCanceledException();
            return Json(Subscription(), HttpStatusCode.Created);
        };

        Assert.AreEqual(0, (await MySubscriptionsAsync()).GetArrayLength());
        var responses = await Task.WhenAll(_client.PostAsJsonAsync(Subscribe, Request), _client.PostAsJsonAsync(Subscribe, Request));
        Assert.AreEqual(ambiguousWrites ? 0 : 1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        foreach (var response in responses)
        {
            response.EnsureSuccessStatusCode();
            var sub = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
            Assert.AreEqual(42, sub.GetProperty("id").GetInt32());
            Assert.AreEqual(12000, sub.GetProperty("plan").GetProperty("priceInCents").GetInt32());
            Assert.AreEqual("2031-01-05T20:30:00+03:00", sub.GetProperty("nextBillingAt").GetString());
        }
        Assert.AreEqual(1, customerWrites);
        Assert.AreEqual(1, subscriptionWrites);
        state = "on_hold";
        var current = await MySubscriptionsAsync();
        Assert.AreEqual(1, current.GetArrayLength());
        Assert.AreEqual(state, current[0].GetProperty("state").GetString());
        await SignInAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await MySubscriptionsAsync()).GetArrayLength());
    }

    [TestMethod]
    public async Task RejectsMismatchedCustomerAndDoesNotLeakProviderData()
    {
        await SignInAsync(Shopper);
        _stub.Reply = (_, _, _) => Json(new { customer = new { id = 17, reference = "someone-else" } });
        using var response = await _client.GetAsync(Mine);
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("someone-else"));
        Assert.AreEqual(1, _stub.Calls);
    }

    [TestMethod]
    public async Task UnconfirmedConflictNeverReportsSuccessOrReplaysTheWrite()
    {
        await SignInAsync(Shopper);
        var writes = 0;
        _stub.Reply = (method, path, _) =>
        {
            if (path.StartsWith("products.json?")) return Json(new[] { new { product = Product } });
            if (path.StartsWith("customers/lookup.json?")) return Json(new { customer = new { id = 7, reference = path.Split('=')[1] } });
            if (path == "customers/7/subscriptions.json") return Json(Array.Empty<object>());
            Assert.AreEqual(HttpMethod.Post, method);
            Assert.AreEqual("subscriptions.json", path);
            writes++;
            return new(HttpStatusCode.Conflict);
        };
        using var response = await _client.PostAsJsonAsync(Subscribe, Request);
        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
        Assert.AreEqual(1, writes);
        Assert.AreEqual(5, _stub.Calls);
    }

    [TestMethod]
    public async Task InvalidProductResponseDoesNotBecomeAFreePlan()
    {
        await SignInAsync(Shopper);
        _stub.Reply = (_, _, _) => Json(new[] { new { product = new
        {
            name = "Incomplete", handle = "annual", interval = 12, interval_unit = "month",
            product_family = new { handle = "memberships" }
        } } });
        using var response = await _client.PostAsJsonAsync(Subscribe, Request);
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.AreEqual(1, _stub.Calls);
    }

    [TestMethod]
    public async Task ThrottlingPausesRequestsWithoutPublishingProviderErrors()
    {
        await SignInAsync(Shopper);
        _stub.Reply = (_, _, _) => Json(new { errors = new[] { "private message" } }, HttpStatusCode.TooManyRequests);
        foreach (var route in new[] { Plans, Mine })
        {
            using var response = await _client.GetAsync(route);
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.IsNotNull(response.Headers.RetryAfter);
            Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private message"));
        }
        Assert.AreEqual(1, _stub.Calls);
    }

    private async Task SignInAsync(string username)
    {
        using var response = await _client.PostAsJsonAsync("/api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var token = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    private async Task<JsonElement> MySubscriptionsAsync() =>
        (await _client.GetFromJsonAsync<JsonElement>(Mine)).GetProperty("subscriptions");

    private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = JsonContent.Create(body) };

    private sealed class StubHandler : HttpMessageHandler
    {
        public int Calls;
        public Func<HttpMethod, string, JsonElement, HttpResponseMessage> Reply = (_, _, _) => throw new InvalidOperationException();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            const string prefix = "https://billing.invalid/prefix/";
            StringAssert.StartsWith(request.RequestUri!.AbsoluteUri, prefix);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("fake-key:X")), request.Headers.Authorization?.ToString());
            var body = request.Content == null ? default : await request.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
            return Reply(request.Method, request.RequestUri.AbsoluteUri[prefix.Length..], body);
        }
    }
}
