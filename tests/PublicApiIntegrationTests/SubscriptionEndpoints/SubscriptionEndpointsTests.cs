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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTests
{
    private readonly BillingHandler _billing = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Initialize()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Maxio:ApiKey"] = "fake-key",
                    ["Maxio:Subdomain"] = "unused",
                    ["Maxio:ProductFamilyHandle"] = "books",
                    ["Maxio:BaseUrl"] = "https://billing.invalid/prefix"
                }));
            builder.ConfigureServices(services => services.AddHttpClient(nameof(MaxioClient))
                .ConfigurePrimaryHttpMessageHandler(() => _billing));
        });
        _client = _app.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });
    }

    [TestCleanup]
    public void Cleanup()
    {
        _client.Dispose();
        _app.Dispose();
    }

    private async Task AuthenticateAsync(string username = "demouser@microsoft.com")
    {
        var response = await _client.PostAsJsonAsync("/api/authenticate",
            new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var login = await response.Content.ReadFromJsonAsync<JsonElement>();
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", login.GetProperty("token").GetString());
    }

    private Task<HttpResponseMessage> SubscribeAsync(string handle = "reader") =>
        _client.PostAsJsonAsync("/api/subscriptions", new
        {
            productHandle = handle, userId = "someone-else", customerId = 12, email = "other@example.org"
        });

    [TestMethod]
    public async Task RequiresBearerEvenWithIdentityCookie()
    {
        await AuthenticateAsync();
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(0, _billing.Requests);
    }

    [TestMethod]
    public async Task CatalogUsesConfiguredFamilyAndRejectsUnavailableHandlesBeforeCreatingCustomer()
    {
        await AuthenticateAsync();
        var plans = await _client.GetFromJsonAsync<SubscriptionPlan[]>("/api/subscription-plans");
        Assert.AreEqual(new SubscriptionPlan("reader", "Reader", 1350, "CAD", 2, "month"), plans!.Single());
        foreach (var handle in new[] { " ", "missing", "archived", "card", "foreign" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(handle)).StatusCode);
        Assert.AreEqual(0, _billing.CustomerWrites);
        Assert.AreEqual(0, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task DoubleClickUsesOneCustomerAndSubscriptionAndReadsLiveAccountState()
    {
        await AuthenticateAsync();
        Assert.AreEqual(0, (await _client.GetFromJsonAsync<Subscription[]>("/api/my-subscriptions"))!.Length);
        Assert.AreEqual(0, _billing.CustomerWrites);

        var responses = await Task.WhenAll(SubscribeAsync(), SubscribeAsync());
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK },
            responses.Select(r => r.StatusCode).ToArray());
        var first = await responses[0].Content.ReadFromJsonAsync<Subscription>();
        Assert.AreEqual(first, await responses[1].Content.ReadFromJsonAsync<Subscription>());
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
        Assert.AreEqual("demouser@microsoft.com", _billing.Email);
        Assert.AreEqual(99, first!.Id);
        Assert.AreEqual("active", first.State);
        Assert.AreEqual(1250, first.Plan.PriceInCents);
        Assert.AreEqual(DateTimeOffset.Parse("2030-01-12T04:00:00+02:00"), first.NextBillingDate);

        _billing.State = "past_due";
        var mine = await _client.GetFromJsonAsync<Subscription[]>("/api/my-subscriptions");
        Assert.AreEqual(first with { State = "past_due" }, mine!.Single());
        await AuthenticateAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await _client.GetFromJsonAsync<Subscription[]>("/api/my-subscriptions"))!.Length);
    }

    [TestMethod]
    public async Task RecoversWhenCustomerCreationRacesAndSubscriptionResponseIsLost()
    {
        _billing.SimulateRace = true;
        await AuthenticateAsync();
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(99, (await response.Content.ReadFromJsonAsync<Subscription>())!.Id);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task IncompleteSubscriptionHistoryBlocksEnrollment()
    {
        _billing.IncompleteHistory = true;
        await AuthenticateAsync();
        Assert.AreEqual(HttpStatusCode.BadGateway, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(0, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ConflictWithoutConfirmedEnrollmentDoesNotReportSuccessOrChangeToken()
    {
        _billing.Conflict = true;
        await AuthenticateAsync();
        Assert.AreEqual(HttpStatusCode.Conflict, (await SubscribeAsync()).StatusCode);
        var originalToken = _billing.Token;
        Assert.IsFalse(string.IsNullOrEmpty(originalToken));
        Assert.AreEqual(HttpStatusCode.Conflict, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(originalToken, _billing.Token);
    }

    [TestMethod]
    [DataRow(401, 502)]
    [DataRow(429, 503)]
    [DataRow(500, 503)]
    [DataRow(200, 502)]
    public async Task FailedLookupDoesNotLeakDetailsOrCreateCustomer(int upstreamStatus, int expectedStatus)
    {
        _billing.LookupError = (HttpStatusCode)upstreamStatus;
        await AuthenticateAsync();
        var response = await SubscribeAsync();
        Assert.AreEqual(expectedStatus, (int)response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("sensitive"));
        Assert.AreEqual(0, _billing.CustomerWrites);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        private string? _reference;
        private bool _enrolled;
        public int Requests { get; private set; }
        public int CustomerWrites { get; private set; }
        public int SubscriptionWrites { get; private set; }
        public string? Email { get; private set; }
        public string? Token { get; private set; }
        public string State { get; set; } = "active";
        public bool SimulateRace { get; set; }
        public bool Conflict { get; set; }
        public bool IncompleteHistory { get; set; }
        public HttpStatusCode? LookupError { get; set; }

        private object Customer => new { id = 42, reference = _reference };
        private static object Product(string handle = "reader", string family = "books") => new
        {
            handle, name = "Reader", price_in_cents = 1350, interval = 2, interval_unit = "month",
            product_family = new { handle = family }, require_credit_card = handle == "card",
            archived_at = handle == "archived" ? "2025-01-01T00:00:00Z" : null
        };
        private object Subscription => new
        {
            subscription = new
            {
                id = 99, state = State, customer = Customer, product = Product(), currency = "CAD",
                product_price_in_cents = 1250, next_assessment_at = "2030-01-12T04:00:00+02:00"
            }
        };

        private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("fake-key:x")),
                request.Headers.Authorization?.ToString());
            Assert.AreEqual("billing.invalid", request.RequestUri!.Host);
            switch (request.Method.Method, request.RequestUri.AbsolutePath)
            {
                case ("GET", "/prefix/site.json"):
                    return Json(new { site = new { currency = "CAD", relationship_invoicing_enabled = true } });
                case ("GET", "/prefix/product_families/handle:books/products.json"):
                    return Json(new[] { Product(), Product("card"), Product("archived"), Product("foreign", "other") }
                        .Select(product => new { product }));
                case ("GET", "/prefix/customers/lookup.json"):
                    if (LookupError.HasValue)
                        return new(LookupError.Value) { Content = new StringContent("sensitive") };
                    return _reference != null && request.RequestUri.Query == $"?reference={_reference}"
                        ? Json(new { customer = Customer }) : new(HttpStatusCode.NotFound);
                case ("POST", "/prefix/customers.json"):
                    CustomerWrites++;
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("customer");
                    _reference = customer.GetProperty("reference").GetString();
                    Assert.IsTrue(Guid.TryParse(_reference!.Substring("eshop-".Length), out _));
                    Email = customer.GetProperty("email").GetString();
                    return SimulateRace ? new(HttpStatusCode.UnprocessableEntity) : Json(new { customer = Customer });
                case ("GET", "/prefix/customers/42/subscriptions.json"):
                    if (IncompleteHistory)
                        return Json(new[] { new { subscription = new { id = 99, customer = Customer, state = State } } });
                    return Json(_enrolled ? new[] { Subscription } : Array.Empty<object>());
                case ("POST", "/prefix/subscriptions.json"):
                    SubscriptionWrites++;
                    var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                    Token = body.GetProperty("uniqueness_token").GetString();
                    var subscription = body.GetProperty("subscription");
                    Assert.AreEqual(42, subscription.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("reader", subscription.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                    if (Conflict) return new(HttpStatusCode.Conflict);
                    await Task.Delay(30, ct);
                    _enrolled = true;
                    if (SimulateRace) throw new HttpRequestException("lost response");
                    return Json(Subscription);
                default:
                    throw new InvalidOperationException(request.RequestUri.AbsolutePath);
            }
        }
    }
}
