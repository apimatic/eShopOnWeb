using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTests
{
    private readonly BillingStub _provider = new();
    private readonly Clock _clock = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    private sealed class Clock : TimeProvider
    {
        public TimeSpan Offset { get; set; }
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + Offset;
    }

    [TestInitialize]
    public void Start()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            var database = Guid.NewGuid().ToString();
            services.AddScoped(_ => new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(database).Options);
            services.AddSingleton<TimeProvider>(_clock);
            services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => _provider);
        }));
        _client = _app.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
    }

    [TestCleanup]
    public void Stop()
    {
        _client.Dispose();
        _app.Dispose();
    }

    private Task<HttpResponseMessage> Subscribe(string handle = "starter") =>
        _client.PostAsJsonAsync("api/subscriptions", new { productHandle = handle, customerId = 999, email = "not-me@example.invalid" });

    [TestMethod]
    public async Task RequiresJwtOnEveryRoute()
    {
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe()).StatusCode);
        Assert.AreEqual(0, _provider.Requests);
    }

    [TestMethod]
    public async Task ValidatesFreshOfferSetAcrossPagesBeforeAnyWrite()
    {
        var catalog = await _client.GetFromJsonAsync<PlanCatalog>("api/subscription-plans");
        Assert.IsFalse(catalog!.IsPartial);
        CollectionAssert.AreEquivalent(new[] { "starter", "team" }, catalog.Plans.Select(p => p.Handle).ToArray());
        Assert.AreEqual(1234L, catalog.Plans.First().PriceInCents);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Subscribe("  ")).StatusCode);
        foreach (var handle in new[] { "archived", "card", "other-family", "unknown", "STARTER" })
            Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await Subscribe(handle)).StatusCode);
        _provider.RepeatPage = true;
        Assert.IsTrue((await _client.GetFromJsonAsync<PlanCatalog>("api/subscription-plans"))!.IsPartial);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await Subscribe()).StatusCode);
        Assert.AreEqual(0, _provider.CustomerWrites + _provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ConcurrentRequestsForTwoPlansShareCustomerAndReturnLiveOwnedRecords()
    {
        var responses = await Task.WhenAll(Subscribe(), Subscribe(), Subscribe("team"), Subscribe("team"));
        Assert.AreEqual(2, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(2, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, _provider.CustomerWrites);
        Assert.AreEqual(2, _provider.SubscriptionWrites);
        Assert.AreEqual("demouser@microsoft.com", _provider.CustomerEmail);
        var enrollment = await responses[0].Content.ReadFromJsonAsync<Enrollment>();
        Assert.AreEqual(900L, enrollment!.Subscription!.PriceInCents);
        Assert.AreEqual("USD", enrollment.Subscription.Currency);
        Assert.AreEqual(12, enrollment.Subscription.NextBillingDate!.Value.Day);
        Assert.AreEqual(18, enrollment.Subscription.CurrentPeriodEndsAt!.Value.Day);
        _provider.State = "new_provider_state";
        var mine = await _client.GetFromJsonAsync<SubscriptionAccount>("api/my-subscriptions");
        Assert.AreEqual(2, mine!.Subscriptions.Count);
        Assert.IsTrue(mine.Subscriptions.All(s => s.State == _provider.State));
        Assert.IsTrue(mine.IsPartial); // stub includes a foreign customer record
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(0, (await _client.GetFromJsonAsync<SubscriptionAccount>("api/my-subscriptions"))!.Subscriptions.Count);
        Assert.AreEqual(1, _provider.CustomerWrites);
    }

    [TestMethod]
    public async Task RecoversBothLostCreateResponsesWithoutResending()
    {
        _provider.DropCustomerResponse = true;
        _provider.DropSubscriptionResponse = true;
        var response = await Subscribe();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("starter", (await response.Content.ReadFromJsonAsync<Enrollment>())!.Subscription!.ProductHandle);
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _provider.CustomerWrites);
        Assert.AreEqual(1, _provider.SubscriptionWrites);
    }

    [DataTestMethod]
    [DataRow(HttpStatusCode.ServiceUnavailable)]
    [DataRow(HttpStatusCode.Created)]
    public async Task UnusableCreateResponsesTriggerLookupNotAnotherPost(HttpStatusCode status)
    {
        _provider.UnusableCreateStatus = status;
        var response = await Subscribe();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(81, (await response.Content.ReadFromJsonAsync<Enrollment>())!.Subscription!.Id);
        Assert.AreEqual(1, _provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task WorkerSettlesDelayedWriteInAnotherScopeWithoutReposting()
    {
        _provider.DropSubscriptionResponse = _provider.HideLookup = true;
        Assert.AreEqual(HttpStatusCode.Accepted, (await Subscribe()).StatusCode);
        Assert.IsTrue((await _client.GetFromJsonAsync<SubscriptionAccount>("api/my-subscriptions"))!.Pending);
        _clock.Offset = TimeSpan.FromMinutes(2);
        _provider.HideLookup = false;
        using var scope = _app.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IBillingReconciliation>().ReconcileAsync(default);
        Assert.IsFalse((await _client.GetFromJsonAsync<SubscriptionAccount>("api/my-subscriptions"))!.Pending);
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task RejectsMalformedLookupAndReleasesDefinitiveRefusal()
    {
        _provider.MalformedCustomer = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await Subscribe()).StatusCode);
        Assert.AreEqual(0, _provider.CustomerWrites);
        _provider.MalformedCustomer = false;
        _provider.Refuse = true;
        var response = await Subscribe();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private"));
        _provider.Refuse = false;
        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _provider.CustomerWrites);
        Assert.AreEqual(2, _provider.SubscriptionWrites);
    }

    [TestMethod]
    public void BlankKeyFailsStartupEvenWithEnvironmentFallback()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = " ", ["MAXIO_API_KEY"] = "private"
        }).Build();
        var error = Assert.ThrowsException<InvalidOperationException>(() => new ServiceCollection().AddSubscriptionBilling(config));
        Assert.IsFalse(error.Message.Contains("private"));
        StringAssert.Contains(error.Message, "Maxio:ApiKey");
    }

    private sealed class BillingStub : HttpMessageHandler
    {
        public int Requests, CustomerWrites, SubscriptionWrites;
        public bool DropCustomerResponse, DropSubscriptionResponse, HideLookup, RepeatPage, MalformedCustomer, Refuse;
        public HttpStatusCode? UnusableCreateStatus;
        public string? CustomerEmail;
        public string State = "active";
        private string? _customerReference;
        private readonly ConcurrentDictionary<string, string> _subscriptions = new();

        private static HttpResponseMessage Json(object obj) => new(HttpStatusCode.OK) { Content = JsonContent.Create(obj) };
        private static object Product(string handle, bool card = false, string? archived = null) => new
        {
            handle, name = handle, price_in_cents = 1234, interval = 1, interval_unit = "month", require_credit_card = card,
            product_family = new { handle = handle == "other-family" ? "foreign" : "fixture-family" }, archived_at = archived
        };
        private object Subscription(string reference, string handle, int customer = 71) => new
        {
            subscription = new
            {
                reference, id = handle == "starter" ? 81 : 82, state = State, customer = new { id = customer },
                product = Product(handle), product_price_in_cents = 900, currency = "USD",
                next_assessment_at = "2030-04-12T04:00:00Z", current_period_ends_at = "2030-04-18T04:00:00Z"
            }
        };
        private object Customer() => new { customer = new { reference = _customerReference, id = 71 } };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            var query = QueryHelpers.ParseQuery(uri.Query);
            string reference = query.TryGetValue("reference", out var r) ? r.ToString() : "";
            switch (request.Method.Method, uri.AbsolutePath)
            {
                case ("GET", "/test-site/products.json"):
                    if (query["page"] == "1") return Json(new[] { new { product = Product("other-family") } });
                    if (!RepeatPage && query["page"] != "2") return Json(Array.Empty<object>());
                    return Json(new[] { Product("starter"), Product("team"), Product("card", true),
                        Product("archived", archived: "2024-01-01T00:00:00Z") }.Select(product => new { product }));
                case ("GET", "/test-site/customers/lookup.json"):
                    if (MalformedCustomer) return Json(new { unexpected = true });
                    return reference == _customerReference ? Json(Customer()) : new(HttpStatusCode.NotFound);
                case ("POST", "/test-site/customers.json"):
                    Interlocked.Increment(ref CustomerWrites);
                    var c = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("customer");
                    CustomerEmail = c.GetProperty("email").GetString();
                    await Task.Delay(40, ct);
                    _customerReference = c.GetProperty("reference").GetString();
                    if (DropCustomerResponse) throw new HttpRequestException("connection lost");
                    return Json(Customer());
                case ("GET", "/test-site/subscriptions/lookup.json"):
                    return !HideLookup && _subscriptions.TryGetValue(reference, out var handle)
                        ? Json(Subscription(reference, handle)) : new(HttpStatusCode.NotFound);
                case ("POST", "/test-site/subscriptions.json"):
                    Interlocked.Increment(ref SubscriptionWrites);
                    if (Refuse) return new(HttpStatusCode.UnprocessableEntity) { Content = JsonContent.Create(new { errors = "private" }) };
                    var s = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("subscription");
                    Assert.AreEqual(71, s.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("remittance", s.GetProperty("payment_collection_method").GetString());
                    var productHandle = s.GetProperty("product_handle").GetString()!;
                    reference = s.GetProperty("reference").GetString()!;
                    await Task.Delay(40, ct);
                    _subscriptions[reference] = productHandle;
                    if (DropSubscriptionResponse) throw new HttpRequestException("connection lost");
                    if (UnusableCreateStatus is { } status)
                        return new(status) { Content = JsonContent.Create(new { subscription = "invalid" }) };
                    return Json(Subscription(reference, productHandle));
                case ("GET", "/test-site/customers/71/subscriptions.json"):
                    return Json(_subscriptions.Select(p => Subscription(p.Key, p.Value)).Append(Subscription("unrelated", "other", 999)));
                default: throw new InvalidOperationException("Unexpected billing request");
            }
        }
    }
}
