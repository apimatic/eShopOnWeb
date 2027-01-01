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
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private const string Shopper = "demouser@microsoft.com";
    private static readonly object Plan = new { planHandle = "monthly" };

    [TestMethod]
    public async Task RequiresBearerEvenWhenLoginSetACookie()
    {
        using var app = CreateApp(new BillingHandler());
        using var client = ProgramTest.CreateHttpsClient(app);
        await LoginAsync(client, Shopper);
        client.DefaultRequestHeaders.Authorization = null;

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/subscriptions", Plan)).StatusCode);
    }

    [TestMethod]
    public async Task OnlyOffersAvailableFamilyPlansAndRejectsIdentityOverridesBeforeWriting()
    {
        var provider = new BillingHandler();
        using var app = CreateApp(provider);
        using var client = ProgramTest.CreateHttpsClient(app);
        await LoginAsync(client, Shopper);
        var list = await client.GetFromJsonAsync<JsonElement>("/api/subscription-plans");
        var plans = list.GetProperty("plans");
        Assert.AreEqual(2, plans.GetArrayLength());
        Assert.AreEqual(1234, plans[0].GetProperty("priceInCents").GetInt32());
        Assert.AreEqual("EUR", plans[0].GetProperty("currency").GetString());

        foreach (var handle in new[] { "", "   ", "retired", "outside", "card", "unknown" })
        {
            var response = await client.PostAsJsonAsync("/api/subscriptions", new { planHandle = handle });
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        }

        var spoof = await client.PostAsJsonAsync("/api/subscriptions", new { planHandle = "monthly", customerId = 1 });
        Assert.AreEqual(HttpStatusCode.BadRequest, spoof.StatusCode);
        Assert.AreEqual(0, provider.CustomerPosts);
        Assert.AreEqual(0, provider.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ConcurrentAndRepeatedRequestsCreateOnceAndReadLiveAccountData()
    {
        var provider = new BillingHandler();
        using var app = CreateApp(provider);
        using var client = ProgramTest.CreateHttpsClient(app);
        await LoginAsync(client, Shopper);
        Assert.AreEqual(0, (await GetMineAsync(client)).GetArrayLength());
        Assert.AreEqual(0, provider.CustomerPosts);

        var responses = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => client.PostAsJsonAsync("/api/subscriptions", Plan)));
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(3, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        foreach (var response in responses)
        {
            var subscription = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
            Assert.AreEqual(501, subscription.GetProperty("id").GetInt32());
            Assert.AreEqual("monthly", subscription.GetProperty("plan").GetProperty("handle").GetString());
            Assert.AreEqual("active", subscription.GetProperty("state").GetString());
            Assert.AreEqual(DateTimeOffset.Parse("2030-04-01T01:00:00Z"), subscription.GetProperty("nextBillingDate").GetDateTimeOffset());
        }

        Assert.AreEqual(1, provider.CustomerPosts);
        Assert.AreEqual(1, provider.SubscriptionPosts);
        provider.State = "past_due";
        Assert.AreEqual("past_due", (await GetMineAsync(client))[0].GetProperty("state").GetString());
        var second = await client.PostAsJsonAsync("/api/subscriptions", new { planHandle = "alternate" });
        Assert.AreEqual(HttpStatusCode.Created, second.StatusCode);
        Assert.AreEqual(2, (await GetMineAsync(client)).GetArrayLength());
        Assert.AreEqual(1, provider.CustomerPosts);

        await LoginAsync(client, "admin@microsoft.com");
        Assert.AreEqual(0, (await GetMineAsync(client)).GetArrayLength());
    }

    [TestMethod]
    public async Task ReconcilesWritesThatSucceededBeforeTransportFailure()
    {
        var provider = new BillingHandler { LoseResponses = true };
        using var app = CreateApp(provider);
        using var client = ProgramTest.CreateHttpsClient(app);
        await LoginAsync(client, Shopper);
        var response = await client.PostAsJsonAsync("/api/subscriptions", Plan);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(1, (await GetMineAsync(client)).GetArrayLength());
        Assert.AreEqual(1, provider.CustomerPosts);
        Assert.AreEqual(1, provider.SubscriptionPosts);
    }

    [TestMethod]
    public async Task FailedCustomerLookupDoesNotTriggerCreationOrExposeUpstreamContent()
    {
        var provider = new BillingHandler { FailLookup = true };
        using var app = CreateApp(provider);
        using var client = ProgramTest.CreateHttpsClient(app);
        await LoginAsync(client, Shopper);
        var response = await client.PostAsJsonAsync("/api/subscriptions", Plan);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private diagnostic"));
        Assert.AreEqual(0, provider.CustomerPosts);
        Assert.AreEqual(0, provider.SubscriptionPosts);
    }

    [TestMethod]
    public async Task RefusesMismatchedOwnershipInsteadOfReturningDataOrCreatingAnotherEnrollment()
    {
        var provider = new BillingHandler();
        using var app = CreateApp(provider);
        using var client = ProgramTest.CreateHttpsClient(app);
        await LoginAsync(client, Shopper);
        Assert.AreEqual(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/subscriptions", Plan)).StatusCode);
        provider.WrongOwner = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadGateway, (await client.PostAsJsonAsync("/api/subscriptions", Plan)).StatusCode);
        Assert.AreEqual(1, provider.SubscriptionPosts);
    }

    private static WebApplicationFactory<Program> CreateApp(BillingHandler handler) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.PostConfigure<MaxioOptions>(options =>
            {
                options.BaseUrl = "https://billing.invalid/prefix";
                options.ApiKey = "test-only";
                options.Subdomain = "ignored";
                options.ProductFamilyHandle = "sample-family";
            });
            services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => handler);
        }));

    private static async Task LoginAsync(HttpClient client, string username)
    {
        var login = await client.PostAsJsonAsync("/api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    private static async Task<JsonElement> GetMineAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<JsonElement>("/api/my-subscriptions")).GetProperty("subscriptions");

    private sealed class BillingHandler : HttpMessageHandler
    {
        private string? _reference;
        private readonly List<string> _handles = new();
        public int CustomerPosts;
        public int SubscriptionPosts;
        public bool LoseResponses { get; init; }
        public bool FailLookup { get; init; }
        public bool WrongOwner { get; set; }
        public string State { get; set; } = "active";

        private static object Product(string handle) => new
        {
            handle, name = "Sample", interval = 1, interval_unit = "month", price_in_cents = 1234,
            product_family = new { handle = handle == "outside" ? "another-family" : "sample-family" },
            archived_at = handle == "retired" ? "2025-01-01T00:00:00Z" : null,
            require_credit_card = handle == "card"
        };

        private object Customer => new { id = 123, reference = _reference };

        private object Subscription(string handle, int index) => new
        {
            subscription = new
            {
                id = 501 + index, product = Product(handle), state = State, currency = "EUR",
                customer = WrongOwner ? new { id = 456, reference = "someone-else" } : Customer,
                next_assessment_at = "2030-04-01T01:00:00Z", current_period_ends_at = "2030-05-01T01:00:00Z"
            }
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-only:X")), request.Headers.Authorization!.ToString());
            switch ((request.Method.Method, uri.AbsolutePath))
            {
                case ("GET", "/prefix/site.json"):
                    return Json(new { site = new { currency = "EUR", relationship_invoicing_enabled = true } });
                case ("GET", "/prefix/product_families/handle:sample-family/products.json"):
                    return Json(new[] { "monthly", "alternate", "retired", "outside", "card" }
                        .Select(h => new { product = Product(h) }));
                case ("GET", "/prefix/customers/lookup.json"):
                    if (FailLookup)
                    {
                        return new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("private diagnostic") };
                    }
                    return _reference != null && uri.Query == "?reference=" + _reference
                        ? Json(new { customer = Customer })
                        : new HttpResponseMessage(HttpStatusCode.NotFound);
                case ("POST", "/prefix/customers.json"):
                    Interlocked.Increment(ref CustomerPosts);
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken)).GetProperty("customer");
                    Assert.AreEqual(Shopper, customer.GetProperty("email").GetString());
                    _reference = customer.GetProperty("reference").GetString();
                    return LoseResponses ? throw new HttpRequestException() : Json(new { customer = Customer });
                case ("GET", "/prefix/customers/123/subscriptions.json"):
                    return Json(_handles.Select(Subscription).ToArray());
                case ("POST", "/prefix/subscriptions.json"):
                    Interlocked.Increment(ref SubscriptionPosts);
                    var body = (await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken)).GetProperty("subscription");
                    Assert.AreEqual(123, body.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("remittance", body.GetProperty("payment_collection_method").GetString());
                    Assert.IsFalse(string.IsNullOrWhiteSpace(body.GetProperty("reference").GetString()));
                    var handle = body.GetProperty("product_handle").GetString()!;
                    await Task.Delay(30, cancellationToken);
                    _handles.Add(handle);
                    return LoseResponses ? throw new HttpRequestException() : Json(Subscription(handle, _handles.Count - 1), HttpStatusCode.Created);
                default:
                    throw new InvalidOperationException($"Unexpected billing request {uri.AbsolutePath}");
            }
        }

        private static HttpResponseMessage Json(object data, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(data) };
    }
}
