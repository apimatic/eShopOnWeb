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
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTests
{
    private readonly BillingHandler _maxio = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _api = null!;

    [TestInitialize]
    public void Start()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host.ConfigureTestServices(services =>
        {
            services.PostConfigure<MaxioOptions>(options =>
            {
                options.ApiKey = "fake-key";
                options.ProductFamilyHandle = "sample";
                options.Subdomain = null;
                options.BaseUrl = "https://billing.invalid/proxy";
            });
            services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => _maxio);
        }));
        _api = _app.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
    }

    [TestCleanup]
    public void Stop()
    {
        _api.Dispose();
        _app.Dispose();
    }

    private async Task SignInAsync(string name = "demouser")
    {
        var response = await _api.PostAsJsonAsync("/api/authenticate",
            new { username = $"{name}@microsoft.com", password = AuthorizationConstants.DEFAULT_PASSWORD });
        var auth = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(auth!.Result);
        _api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
    }

    private Task<HttpResponseMessage> SubscribeAsync() =>
        _api.PostAsJsonAsync("/api/subscriptions", new { productHandle = "monthly" });

    [TestMethod]
    public async Task RejectsCookiesAndUntrustedRequestFields()
    {
        await SignInAsync();
        var bearer = _api.DefaultRequestHeaders.Authorization;
        _api.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _api.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _api.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);

        _api.DefaultRequestHeaders.Authorization = bearer;
        var spoof = await _api.PostAsJsonAsync("/api/subscriptions", new { productHandle = "monthly", customerId = 23 });
        Assert.AreEqual(HttpStatusCode.BadRequest, spoof.StatusCode);
        var missing = await _api.PostAsJsonAsync("/api/subscriptions", new { productHandle = "  " });
        Assert.AreEqual(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.AreEqual(0, _maxio.Requests);
    }

    [TestMethod]
    public async Task ShowsOnlyEligiblePlansAndRejectsOtherHandlesBeforeCreatingCustomers()
    {
        await SignInAsync();
        var catalog = await _api.GetFromJsonAsync<SubscriptionPlansResponse>("/api/subscription-plans");
        var plan = catalog!.Plans.Single();
        Assert.AreEqual("monthly", plan.Handle);
        Assert.AreEqual("EUR", plan.Currency);
        Assert.AreEqual(500L, plan.PriceInCents);

        foreach (var handle in new[] { "archived", "outside", "card", "unknown" })
        {
            var response = await _api.PostAsJsonAsync("/api/subscriptions", new { productHandle = handle });
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        }
        Assert.AreEqual(0, _maxio.CustomerWrites);
        Assert.AreEqual(0, _maxio.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ConcurrentEnrollmentCreatesOnceAndReadsCurrentBillingStateForOnlyTheOwner()
    {
        await SignInAsync();
        var responses = await Task.WhenAll(SubscribeAsync(), SubscribeAsync());
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.OK, HttpStatusCode.Created },
            responses.Select(r => r.StatusCode).ToArray());

        foreach (var response in responses)
        {
            var result = await response.Content.ReadFromJsonAsync<SubscribeResponse>();
            var subscription = result!.Subscription;
            Assert.AreEqual(76L, subscription.Id);
            Assert.AreEqual(450L, subscription.Plan.PriceInCents);
            Assert.AreEqual("active", subscription.State);
            Assert.AreEqual(DateTimeOffset.Parse("2030-04-01T00:00:00Z"), subscription.NextBillingDate);
        }
        _maxio.State = "past_due";
        var mine = await _api.GetFromJsonAsync<MySubscriptionsResponse>("/api/my-subscriptions");
        Assert.AreEqual("past_due", mine!.Subscriptions.Single().State);
        await SignInAsync("admin");
        var other = await _api.GetFromJsonAsync<MySubscriptionsResponse>("/api/my-subscriptions");
        Assert.AreEqual(0, other!.Subscriptions.Count);
        Assert.AreEqual(1, _maxio.CustomerWrites);
        Assert.AreEqual(1, _maxio.SubscriptionWrites);
        Assert.AreEqual(2, _maxio.Tokens.Distinct().Count());
    }

    [TestMethod]
    public async Task RejectsMismatchedCustomerData()
    {
        await SignInAsync();
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync()).StatusCode);
        _maxio.WrongOwner = true;
        var response = await _api.GetAsync("/api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("another-account"));
        Assert.AreEqual(HttpStatusCode.BadGateway, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _maxio.SubscriptionWrites);
    }

    [TestMethod]
    public async Task BillingOutageDoesNotAffectCatalogOrLeakProviderDetails()
    {
        await SignInAsync();
        _maxio.Unavailable = true;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private details"));
        Assert.AreEqual(0, _maxio.CustomerWrites);
        Assert.AreEqual(HttpStatusCode.OK, (await _api.GetAsync("/api/catalog-brands")).StatusCode);
    }

    [TestMethod]
    public async Task RecoversLostWriteResponsesByReadingBackInsteadOfPostingAgain()
    {
        await SignInAsync();
        _maxio.LoseResponses = true;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _maxio.CustomerWrites);
        Assert.AreEqual(1, _maxio.SubscriptionWrites);
    }

    [TestMethod]
    public async Task UnconfirmedConflictNeverReturnsSuccessOrLeaksProviderDetails()
    {
        await SignInAsync();
        _maxio.RejectSubscription = true;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private details"));
        Assert.AreEqual(HttpStatusCode.Conflict, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(_maxio.Tokens[1], _maxio.Tokens[2]);
        Assert.AreEqual(1, _maxio.CustomerWrites);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        private string? _reference;
        private bool _subscribed;
        public int Requests;
        public int CustomerWrites;
        public int SubscriptionWrites;
        public readonly List<string> Tokens = new();
        public bool LoseResponses;
        public bool RejectSubscription;
        public bool WrongOwner;
        public bool Unavailable;
        public string State = "active";

        private static object Plan(string handle, string family = "sample", bool archived = false, bool card = false) =>
            new
            {
                handle, name = "Monthly", price_in_cents = 500, interval = 1, interval_unit = "month",
                product_family = new { handle = family }, require_credit_card = card,
                archived_at = archived ? "2025-01-01T00:00:00Z" : null
            };

        private object Customer => new { id = 42, reference = _reference };
        private object Subscription => new
        {
            subscription = new
            {
                id = 76, state = State, product_price_in_cents = 450, currency = "EUR",
                next_assessment_at = "2030-04-01T00:00:00Z",
                customer = WrongOwner ? new { id = 77, reference = "another-account" } : Customer,
                product = Plan("monthly")
            }
        };

        private static HttpResponseMessage Json(object data) => new() { Content = JsonContent.Create(data) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("fake-key:x")),
                request.Headers.Authorization?.ToString());
            if (Unavailable)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("private details") };

            if (request.Method == HttpMethod.Get)
            {
                switch (uri.AbsolutePath)
                {
                    case "/proxy/site.json":
                        return Json(new { site = new { currency = "EUR", relationship_invoicing_enabled = true } });
                    case "/proxy/product_families/handle:sample/products.json":
                        return Json(new[]
                        {
                            new { product = Plan("monthly") }, new { product = Plan("outside", "elsewhere") },
                            new { product = Plan("archived", archived: true) }, new { product = Plan("card", card: true) }
                        });
                    case "/proxy/customers/lookup.json":
                        return _reference != null && uri.Query == $"?reference={_reference}"
                            ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                    case "/proxy/customers/42/subscriptions.json":
                        return Json(_subscribed ? new[] { Subscription } : Array.Empty<object>());
                }
            }

            Assert.AreEqual(HttpMethod.Post, request.Method);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
            Tokens.Add(body.GetProperty("uniqueness_token").GetString()!);
            if (uri.AbsolutePath == "/proxy/customers.json")
            {
                CustomerWrites++;
                var customer = body.GetProperty("customer");
                Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                _reference = customer.GetProperty("reference").GetString();
                if (LoseResponses)
                    return new HttpResponseMessage(HttpStatusCode.UnprocessableEntity);
                return Json(new { customer = Customer });
            }

            Assert.AreEqual("/proxy/subscriptions.json", uri.AbsolutePath);
            SubscriptionWrites++;
            var subscription = body.GetProperty("subscription");
            Assert.AreEqual(42, subscription.GetProperty("customer_id").GetInt32());
            Assert.AreEqual("monthly", subscription.GetProperty("product_handle").GetString());
            Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
            if (RejectSubscription)
                return new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent("private details") };

            await Task.Delay(30, ct);
            _subscribed = true;
            if (LoseResponses)
                throw new HttpRequestException("Lost the response");
            return Json(Subscription);
        }
    }
}
