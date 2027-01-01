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
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTests
{
    private const string Shopper = "demouser@microsoft.com";
    private const string Plans = "api/subscription-plans";
    private const string Subscribe = "api/subscriptions";
    private const string Mine = "api/my-subscriptions";

    private readonly BillingHandler _billing = new();
    private WebApplicationFactory<Program> _app = null!;

    [TestInitialize]
    public void Initialize()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.PostConfigure<MaxioOptions>(settings =>
            {
                settings.BaseUrl = "https://provider.invalid/prefix";
                settings.ApiKey = "dummy";
                settings.Subdomain = null;
                settings.ProductFamilyHandle = "example-family";
            });
            services.AddHttpClient(nameof(MaxioClient)).ConfigurePrimaryHttpMessageHandler(() => _billing);
        }));
    }

    [TestCleanup]
    public void Cleanup() => _app.Dispose();

    private async Task<HttpClient> SignInAsync(string username = Shopper)
    {
        var client = _app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        var auth = await client.PostAsJsonAsync("api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var token = (await auth.Content.ReadFromJsonAsync<AuthenticateResponse>())!.Token;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [TestMethod]
    public async Task RequiresBearerEvenWithAnIdentityCookie()
    {
        using var client = await SignInAsync();
        client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync(Plans)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(Subscribe, new { productHandle = "annual" })).StatusCode);
        Assert.AreEqual(0, _billing.Requests);
    }

    [TestMethod]
    public async Task FiltersPlansAndRejectsInvalidInputBeforeCreatingCustomers()
    {
        using var client = await SignInAsync();
        var plans = (await client.GetFromJsonAsync<JsonElement>(Plans)).GetProperty("plans");
        Assert.AreEqual(1, plans.GetArrayLength());
        Assert.AreEqual("annual", plans[0].GetProperty("handle").GetString());
        Assert.AreEqual(12, plans[0].GetProperty("interval").GetInt32());

        foreach (var productHandle in new[] { null, "  ", "unknown", "archived", "other-family", "needs-card" })
        {
            var result = await client.PostAsJsonAsync(Subscribe, new { productHandle });
            Assert.AreEqual(HttpStatusCode.BadRequest, result.StatusCode);
        }
        Assert.AreEqual(0, _billing.CustomersCreated);
        Assert.AreEqual(0, _billing.SubscriptionsCreated);
    }

    [TestMethod]
    public async Task ConcurrentPostsReuseOneEnrollmentAndGetReadsTheCurrentPriceAndStateForThisUserOnly()
    {
        using var client = await SignInAsync();
        var initial = await client.GetFromJsonAsync<JsonElement>(Mine);
        Assert.AreEqual(0, initial.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(0, _billing.CustomersCreated);

        var payload = new { productHandle = "annual", userId = "impostor", email = "other@example.org", customerId = 19 };
        var responses = await Task.WhenAll(client.PostAsJsonAsync(Subscribe, payload), client.PostAsJsonAsync(Subscribe, payload));
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, responses.Select(r => r.StatusCode).ToArray());
        foreach (var response in responses)
        {
            var result = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
            Assert.AreEqual(55, result.GetProperty("id").GetInt32());
            Assert.AreEqual("annual", result.GetProperty("plan").GetProperty("handle").GetString());
            Assert.AreEqual("active", result.GetProperty("state").GetString());
        }
        Assert.AreEqual(1, _billing.CustomersCreated);
        Assert.AreEqual(1, _billing.SubscriptionsCreated);
        Assert.AreEqual(Shopper, _billing.Email);
        Assert.IsFalse(_billing.Reference!.Contains("impostor"));

        _billing.State = "past_due";
        var mine = (await client.GetFromJsonAsync<JsonElement>(Mine)).GetProperty("subscriptions");
        Assert.AreEqual(1, mine.GetArrayLength());
        Assert.AreEqual("past_due", mine[0].GetProperty("state").GetString());
        Assert.AreEqual(4999, mine[0].GetProperty("plan").GetProperty("priceInCents").GetInt32());
        Assert.AreEqual("EUR", mine[0].GetProperty("currency").GetString());
        Assert.AreEqual(DateTimeOffset.Parse("2030-01-02T12:00:00+01:00"), mine[0].GetProperty("nextBillingAt").GetDateTimeOffset());

        using var other = await SignInAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await other.GetFromJsonAsync<JsonElement>(Mine)).GetProperty("subscriptions").GetArrayLength());
    }

    [TestMethod]
    public async Task ReconcilesCustomerConflictAndLostSubscriptionResponseWithoutResubmitting()
    {
        _billing.LoseResponses = true;
        using var client = await SignInAsync();
        var result = await client.PostAsJsonAsync(Subscribe, new { productHandle = "annual" });
        Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
        Assert.AreEqual(1, _billing.CustomersCreated);
        Assert.AreEqual(1, _billing.SubscriptionsCreated);
    }

    [TestMethod]
    public async Task RefusesToReturnAnotherCustomersDataOrEnrollThem()
    {
        using var client = await SignInAsync();
        _billing.ReturnWrongCustomer = true;
        var account = await client.GetAsync(Mine);
        Assert.AreEqual(HttpStatusCode.BadGateway, account.StatusCode);
        Assert.IsFalse((await account.Content.ReadAsStringAsync()).Contains("unrelated"));

        var attempt = await client.PostAsJsonAsync(Subscribe, new { productHandle = "annual" });
        Assert.AreEqual(HttpStatusCode.BadGateway, attempt.StatusCode);
        Assert.AreEqual(0, _billing.CustomersCreated);
        Assert.AreEqual(0, _billing.SubscriptionsCreated);
    }

    [TestMethod]
    public async Task RedactsProviderFailuresAndHonorsBackoff()
    {
        using var client = await SignInAsync();
        _billing.RateLimited = true;
        var response = await client.GetAsync(Plans);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private provider detail"));
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await client.GetAsync(Plans)).StatusCode);
        Assert.AreEqual(1, _billing.Requests);
    }

    private class BillingHandler : HttpMessageHandler
    {
        public int Requests;
        public int CustomersCreated;
        public int SubscriptionsCreated;
        public string? Reference;
        public string? Email;
        public string State = "active";
        public bool LoseResponses;
        public bool RateLimited;
        public bool ReturnWrongCustomer;

        private static object Product(string handle = "annual", string family = "example-family", bool card = false, string? archived = null) =>
            new { handle, name = "Yearly", price_in_cents = 5999, interval = 12, interval_unit = "month",
                product_family = new { handle = family }, require_credit_card = card, archived_at = archived };

        private object Customer => new { id = 42, reference = Reference };
        private object Subscription => new
        {
            subscription = new { id = 55, customer = Customer, product = Product(), state = State, product_price_in_cents = 4999,
                currency = "EUR", next_assessment_at = "2030-01-02T12:00:00+01:00" }
        };

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            Assert.AreEqual("provider.invalid", request.RequestUri!.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization!.Scheme);
            Assert.AreEqual("dummy:X", Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization.Parameter!)));
            if (RateLimited)
                return new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("private provider detail") };

            var uri = request.RequestUri;
            if (request.Method == HttpMethod.Get)
            {
                switch (uri.AbsolutePath)
                {
                    case "/prefix/product_families/handle:example-family/products.json":
                        return Json(new[] { Product(), Product("other-family", "elsewhere"), Product("needs-card", card: true),
                            Product("archived", archived: "2000-01-01T00:00:00Z") }.Select(product => new { product }));
                    case "/prefix/customers/lookup.json":
                        if (ReturnWrongCustomer)
                            return Json(new { customer = new { id = 66, reference = "unrelated" } });
                        return Reference != null && uri.Query == $"?reference={Reference}"
                            ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                    case "/prefix/customers/42/subscriptions.json":
                        return Json(SubscriptionsCreated == 0 ? Array.Empty<object>() : new[] { Subscription });
                }
            }

            Assert.AreEqual(HttpMethod.Post, request.Method);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Assert.IsFalse(string.IsNullOrEmpty(body.GetProperty("uniqueness_token").GetString()));
            await Task.Delay(20, ct);
            if (uri.AbsolutePath == "/prefix/customers.json")
            {
                Interlocked.Increment(ref CustomersCreated);
                Reference = body.GetProperty("customer").GetProperty("reference").GetString();
                Email = body.GetProperty("customer").GetProperty("email").GetString();
                return LoseResponses ? new HttpResponseMessage(HttpStatusCode.Conflict) : Json(new { customer = Customer });
            }

            Assert.AreEqual("/prefix/subscriptions.json", uri.AbsolutePath);
            Assert.AreEqual(42, body.GetProperty("subscription").GetProperty("customer_id").GetInt32());
            Assert.AreEqual("annual", body.GetProperty("subscription").GetProperty("product_handle").GetString());
            Interlocked.Increment(ref SubscriptionsCreated);
            if (LoseResponses)
                throw new TaskCanceledException();
            return Json(Subscription);
        }
    }
}
