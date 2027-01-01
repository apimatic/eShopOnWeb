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
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private const string Plans = "/api/subscription-plans";
    private const string Subscribe = "/api/subscriptions";
    private const string Account = "/api/my-subscriptions";
    private readonly BillingHandler _billing = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Initialize()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Maxio:ApiKey"] = "test-key",
                    ["Maxio:ProductFamilyHandle"] = "membership",
                    ["Maxio:Subdomain"] = "",
                    ["Maxio:BaseUrl"] = "https://billing.invalid/proxy"
                }));
            builder.ConfigureTestServices(services =>
            {
                services.AddHttpClient(nameof(MaxioClient)).ConfigurePrimaryHttpMessageHandler(() => _billing);
            });
        });
        _client = _app.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = false
        });
    }

    [TestCleanup]
    public void Cleanup()
    {
        _client.Dispose();
        _app.Dispose();
    }

    private async Task LoginAsync(string username = "demouser@microsoft.com")
    {
        var login = await _client.PostAsJsonAsync("/api/authenticate",
            new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    [TestMethod]
    public async Task AllRoutesRequireBearerTokens()
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Plans)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Account)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.PostAsJsonAsync(Subscribe, new { })).StatusCode);
        Assert.AreEqual(0, _billing.Calls);
    }

    [TestMethod]
    public async Task OnlyOffersAvailableFamilyProductsAndValidatesBeforeWriting()
    {
        await LoginAsync();
        var plan = (await _client.GetFromJsonAsync<ListSubscriptionPlansResponse>(Plans))!.Plans.Single();
        Assert.AreEqual("annual", plan.ProductHandle);
        Assert.AreEqual(14950L, plan.PriceInCents);
        Assert.AreEqual("EUR", plan.Currency);
        Assert.AreEqual(12, plan.Interval);
        Assert.AreEqual(HttpStatusCode.BadRequest,
            (await _client.PostAsJsonAsync(Subscribe, new { productHandle = " " })).StatusCode);
        foreach (var productHandle in new[] { "retired", "unrelated", "missing", "requires-card" })
            Assert.AreEqual(HttpStatusCode.NotFound,
                (await _client.PostAsJsonAsync(Subscribe, new { productHandle })).StatusCode);
        Assert.AreEqual(0, _billing.Customers);
        Assert.AreEqual(0, _billing.Enrollments);
    }

    [TestMethod]
    public async Task ConcurrentEnrollmentIsIdempotentAndOnlyVisibleToTheTokenOwner()
    {
        await LoginAsync();
        Assert.AreEqual(0, (await _client.GetFromJsonAsync<ListMySubscriptionsResponse>(Account))!.Subscriptions.Count);
        var input = new { productHandle = "annual", userId = "other", email = "other@example.org", customerId = 987 };
        var responses = await Task.WhenAll(_client.PostAsJsonAsync(Subscribe, input), _client.PostAsJsonAsync(Subscribe, input));
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK },
            responses.Select(r => r.StatusCode).ToArray());
        Assert.AreEqual(1, _billing.Customers);
        Assert.AreEqual(1, _billing.Enrollments);
        Assert.AreEqual("demouser@microsoft.com", _billing.Email);
        foreach (var response in responses)
        {
            var enrolled = (await response.Content.ReadFromJsonAsync<SubscribeResponse>())!.Subscription;
            Assert.AreEqual(123L, enrolled.SubscriptionId);
            Assert.AreEqual(12900L, enrolled.PriceInCents);
            Assert.AreEqual("active", enrolled.State);
            Assert.AreEqual(DateTimeOffset.Parse("2031-09-10T00:00:00Z"), enrolled.NextBillingDate);
        }
        _billing.State = "past_due";
        var list = await _client.GetFromJsonAsync<ListMySubscriptionsResponse>(Account);
        Assert.AreEqual("past_due", list!.Subscriptions.Single().State);
        await LoginAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await _client.GetFromJsonAsync<ListMySubscriptionsResponse>(Account))!.Subscriptions.Count);
        Assert.AreEqual(1, _billing.Customers);
    }

    [TestMethod]
    public async Task ReconcilesRemoteRacesAndRejectsMismatchedOwnership()
    {
        await LoginAsync();
        _billing.SimulateRace = true;
        var response = await _client.PostAsJsonAsync(Subscribe, new { productHandle = "annual" });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(1, _billing.Customers);
        Assert.AreEqual(1, _billing.Enrollments);
        _billing.WrongOwner = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await _client.GetAsync(Account)).StatusCode);
    }

    [TestMethod]
    public async Task DoesNotReportSuccessForUnconfirmedDuplicate()
    {
        await LoginAsync();
        _billing.Unconfirmed = true;
        var response = await _client.PostAsJsonAsync(Subscribe, new { productHandle = "annual" });
        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
        Assert.AreEqual(0, _billing.Enrollments);
    }

    [TestMethod]
    [DataRow(401, 502)]
    [DataRow(429, 503)]
    [DataRow(500, 502)]
    [DataRow(504, 504)]
    public async Task SanitizesProviderErrors(int status, int expected)
    {
        await LoginAsync();
        _billing.Error = (HttpStatusCode)status;
        var result = await _client.GetAsync(Plans);
        Assert.AreEqual(expected, (int)result.StatusCode);
        Assert.IsFalse((await result.Content.ReadAsStringAsync()).Contains("private provider detail"));
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        private string? _reference;
        public int Calls, Customers, Enrollments;
        public string? Email;
        public string State = "active";
        public bool SimulateRace, WrongOwner, Unconfirmed;
        public HttpStatusCode? Error;

        private static object Product(string handle, string family = "membership", bool card = false, string? archived = null)
            => new
            {
                handle, name = "Annual", product_family = new { handle = family }, price_in_cents = 14950,
                interval = 12, interval_unit = "month", archived_at = archived, require_credit_card = card
            };

        private object Customer => new { id = 456, reference = _reference };
        private object Enrollment => new
        {
            subscription = new
            {
                id = 123, customer = WrongOwner ? new { id = 987, reference = "other" } : Customer,
                state = State, product = Product("annual"), product_price_in_cents = 12900,
                currency = "EUR", next_assessment_at = "2031-09-10T00:00:00Z"
            }
        };

        private static HttpResponseMessage Json(object data) => new(HttpStatusCode.OK) { Content = JsonContent.Create(data) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            Assert.AreEqual("billing.invalid", request.RequestUri!.Host);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:X")),
                request.Headers.Authorization!.ToString());
            if (Error.HasValue)
                return new HttpResponseMessage(Error.Value) { Content = new StringContent("private provider detail") };

            var path = request.RequestUri.AbsolutePath;
            if (request.Method == HttpMethod.Get)
            {
                return path switch
                {
                    "/proxy/site.json" => Json(new { site = new { currency = "EUR" } }),
                    "/proxy/product_families/handle:membership/products.json" => Json(new[]
                    {
                        new { product = Product("annual") }, new { product = Product("unrelated", "different") },
                        new { product = Product("retired", archived: "2025-01-01T00:00:00Z") },
                        new { product = Product("requires-card", card: true) }
                    }),
                    "/proxy/customers/lookup.json" => _reference != null && request.RequestUri.Query == "?reference=" + _reference
                        ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound),
                    "/proxy/customers/456/subscriptions.json" => Json(Enrollments == 0 ? Array.Empty<object>() : new[] { Enrollment }),
                    _ => throw new InvalidOperationException(path)
                };
            }

            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Assert.IsFalse(string.IsNullOrEmpty(body.GetProperty("uniqueness_token").GetString()));
            await Task.Delay(20, ct);
            if (path == "/proxy/customers.json")
            {
                Interlocked.Increment(ref Customers);
                var customer = body.GetProperty("customer");
                Email = customer.GetProperty("email").GetString();
                _reference = customer.GetProperty("reference").GetString();
                return SimulateRace ? new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) : Json(new { customer = Customer });
            }
            Assert.AreEqual("/proxy/subscriptions.json", path);
            var subscription = body.GetProperty("subscription");
            Assert.AreEqual(456, subscription.GetProperty("customer_id").GetInt32());
            Assert.AreEqual("annual", subscription.GetProperty("product_handle").GetString());
            Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
            if (Unconfirmed) return new HttpResponseMessage(HttpStatusCode.Conflict);
            Interlocked.Increment(ref Enrollments);
            return SimulateRace ? new HttpResponseMessage(HttpStatusCode.Conflict) : Json(Enrollment);
        }
    }
}
