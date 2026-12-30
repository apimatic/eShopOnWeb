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
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private readonly Sandbox _sandbox = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Initialize()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder
            .UseSetting("Maxio:BaseUrl", "https://billing.invalid/prefix")
            .UseSetting("Maxio:ApiKey", _sandbox.Key)
            .UseSetting("Maxio:ProductFamilyHandle", "seasonal")
            .ConfigureServices(services => services.AddHttpClient<MaxioClient>()
                .ConfigurePrimaryHttpMessageHandler(() => _sandbox)));
        _client = _app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
    }

    [TestCleanup]
    public void Cleanup()
    {
        _client.Dispose();
        _app.Dispose();
    }

    private async Task SignInAsync()
    {
        var login = await _client.PostAsJsonAsync("/api/authenticate", new
        {
            username = "demouser@microsoft.com", password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    private Task<HttpResponseMessage> SubscribeAsync(string planHandle = "summer") =>
        _client.PostAsJsonAsync("/api/subscriptions", new { planHandle });

    private async Task<JsonElement> ListAsync() =>
        (await _client.GetFromJsonAsync<JsonElement>("/api/my-subscriptions")).GetProperty("subscriptions");

    [TestMethod]
    public async Task RequiresBearerEvenWithSignInCookie()
    {
        await SignInAsync();
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(0, _sandbox.Requests);
    }

    [TestMethod]
    public async Task FiltersPlansAndRejectsInvalidOrSpoofedRequestsBeforeCreatingCustomers()
    {
        await SignInAsync();
        var result = await _client.GetFromJsonAsync<JsonElement>("/api/subscription-plans");
        var plan = result.GetProperty("plans").EnumerateArray().Single();
        Assert.AreEqual("summer", plan.GetProperty("handle").GetString());
        Assert.AreEqual(1234, plan.GetProperty("priceInCents").GetInt32());

        Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(" ")).StatusCode);
        var spoof = await _client.PostAsJsonAsync("/api/subscriptions", new { planHandle = "summer", customerId = 7 });
        Assert.AreEqual(HttpStatusCode.BadRequest, spoof.StatusCode);
        foreach (var handle in new[] { "archived", "other-family", "card", "unknown" })
            Assert.AreEqual(HttpStatusCode.NotFound, (await SubscribeAsync(handle)).StatusCode);
        Assert.AreEqual(0, _sandbox.CustomersCreated);
    }

    [TestMethod]
    public async Task PaginatesBeforeFilteringUnavailableProducts()
    {
        await SignInAsync();
        _sandbox.FullFirstPage = true;
        var result = await _client.GetFromJsonAsync<JsonElement>("/api/subscription-plans");
        Assert.AreEqual(1, result.GetProperty("plans").GetArrayLength());
        Assert.AreEqual(2, _sandbox.Requests);
    }

    [TestMethod]
    public async Task MalformedCustomerLookupIsNotPermissionToCreate()
    {
        await SignInAsync();
        _sandbox.InvalidCustomer = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(0, _sandbox.CustomersCreated);
        Assert.AreEqual(0, _sandbox.SubscriptionsCreated);
    }

    [TestMethod]
    public async Task ConcurrentSignupsReturnOneSubscriptionAndReadLiveAccountData()
    {
        await SignInAsync();
        Assert.AreEqual(0, (await ListAsync()).GetArrayLength());
        Assert.AreEqual(0, _sandbox.CustomersCreated);

        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => SubscribeAsync()));
        Assert.AreEqual(1, results.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(4, results.Count(r => r.StatusCode == HttpStatusCode.OK));
        foreach (var response in results)
        {
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            var subscription = json.GetProperty("subscription");
            Assert.AreEqual(91, subscription.GetProperty("id").GetInt32());
            Assert.AreEqual("active", subscription.GetProperty("state").GetString());
            Assert.AreEqual("summer", subscription.GetProperty("plan").GetProperty("handle").GetString());
            Assert.AreEqual(1100, subscription.GetProperty("plan").GetProperty("priceInCents").GetInt32());
            Assert.AreEqual(2031, subscription.GetProperty("nextBillingDate").GetDateTimeOffset().Year);
        }

        _sandbox.State = "past_due";
        var mine = (await ListAsync()).EnumerateArray().Single();
        Assert.AreEqual("past_due", mine.GetProperty("state").GetString());
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(0, (await ListAsync()).GetArrayLength());
        Assert.AreEqual(1, _sandbox.CustomersCreated);
        Assert.AreEqual(1, _sandbox.SubscriptionsCreated);
    }

    [TestMethod]
    public async Task ReconcilesAfterLostResponseWithoutPostingTwice()
    {
        await SignInAsync();
        _sandbox.DropResponse = true;
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _sandbox.SubscriptionsCreated);
    }

    [TestMethod]
    public async Task ReconcilesReferenceConflictsOnlyWhenMaxioConfirmsOwnership()
    {
        await SignInAsync();
        _sandbox.ConcurrentCreation = true;
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        _sandbox.WrongCustomer = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await _client.GetAsync("/api/my-subscriptions")).StatusCode);
    }

    [TestMethod]
    public async Task DoesNotExposeProviderErrorsOrTurnRejectionsIntoSuccess()
    {
        await SignInAsync();
        _sandbox.Reject = true;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("sensitive"));
        Assert.AreEqual(0, (await ListAsync()).GetArrayLength());
    }

    // Only the HTTP transport is replaced. Routing, JWT validation, options, and Maxio
    // serialization run through PublicApi as they do in the application.
    private sealed class Sandbox : HttpMessageHandler
    {
        public readonly string Key = Guid.NewGuid().ToString("N");
        public int Requests;
        public int CustomersCreated;
        public int SubscriptionsCreated;
        public string State = "active";
        public bool Reject;
        public bool DropResponse;
        public bool ConcurrentCreation;
        public bool WrongCustomer;
        public bool FullFirstPage;
        public bool InvalidCustomer;
        private string? _reference;

        private static object Product(string handle, string family = "seasonal", bool card = false, string? archived = null) =>
            new
            {
                handle, name = "Summer", price_in_cents = 1234, interval = 3, interval_unit = "month",
                product_family = new { handle = family }, require_credit_card = card, archived_at = archived
            };

        private object Customer => new { id = 42, reference = _reference };

        private object Subscription => new
        {
            subscription = new
            {
                id = 91, state = State, product_price_in_cents = 1100, currency = "CAD",
                next_assessment_at = "2031-01-10T14:00:00-05:00", product = Product("summer"),
                customer = WrongCustomer ? new { id = 55, reference = "another-user" } : Customer
            }
        };

        private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(body) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization!.Scheme);
            Assert.IsTrue(request.Headers.Authorization.Parameter ==
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Key}:x")));
            Assert.AreEqual("application/json", request.Headers.Accept.Single().MediaType);
            switch (request.Method.Method, uri.AbsolutePath)
            {
                case ("GET", "/prefix/product_families/handle:seasonal/products.json"):
                    if (FullFirstPage && uri.Query.Contains("?page=1&"))
                        return Json(Enumerable.Repeat(new { product = Product("card", card: true) }, 100));
                    return Json(new[]
                    {
                        new { product = Product("summer") }, new { product = Product("card", card: true) },
                        new { product = Product("archived", archived: "2020-01-01T00:00:00Z") },
                        new { product = Product("other-family", "elsewhere") }
                    });
                case ("GET", "/prefix/customers/lookup.json"):
                    if (InvalidCustomer) return Json(new { });
                    return _reference != null && uri.Query == $"?reference={_reference}"
                        ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                case ("POST", "/prefix/customers.json"):
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("customer");
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    await Task.Delay(15, ct);
                    _reference = customer.GetProperty("reference").GetString();
                    Assert.IsFalse(string.IsNullOrWhiteSpace(_reference));
                    Interlocked.Increment(ref CustomersCreated);
                    return ConcurrentCreation
                        ? Json(new { errors = new { customer = "taken" } }, HttpStatusCode.UnprocessableEntity)
                        : Json(new { customer = Customer });
                case ("GET", "/prefix/customers/42/subscriptions.json"):
                    return Json(SubscriptionsCreated > 0 ? new[] { Subscription } : Array.Empty<object>());
                case ("POST", "/prefix/subscriptions.json"):
                    var signup = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("subscription");
                    Assert.AreEqual("summer", signup.GetProperty("product_handle").GetString());
                    Assert.AreEqual(42, signup.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("remittance", signup.GetProperty("payment_collection_method").GetString());
                    Assert.IsFalse(string.IsNullOrWhiteSpace(signup.GetProperty("reference").GetString()));
                    if (!Reject) Interlocked.Increment(ref SubscriptionsCreated);
                    if (Reject || ConcurrentCreation)
                        return Json(new { errors = new[] { "sensitive details" } }, HttpStatusCode.UnprocessableEntity);
                    if (DropResponse) throw new HttpRequestException();
                    return Json(Subscription, HttpStatusCode.Created);
                default:
                    throw new InvalidOperationException("Unexpected Maxio request.");
            }
        }
    }
}
