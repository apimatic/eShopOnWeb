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
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private readonly BillingHandler _provider = new();
    private WebApplicationFactory<Program> _app = null!;

    [TestInitialize]
    public void Initialize()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.PostConfigure<MaxioOptions>(o =>
                {
                    o.ApiKey = "test-only";
                    o.Subdomain = null;
                    o.ProductFamilyHandle = "books";
                    o.BaseUrl = "https://billing.example.invalid/prefix";
                });
                services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => _provider);
            }));
    }

    [TestCleanup]
    public void Cleanup() => _app.Dispose();

    private async Task<HttpClient> SignInAsync(string username = "demouser@microsoft.com")
    {
        var client = ProgramTest.CreateHttpsClient(_app);
        var result = await client.PostAsJsonAsync("/api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var auth = await result.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(auth!.Result);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
        return client;
    }

    [TestMethod]
    public async Task RequiresJwtEvenWithIdentityCookie()
    {
        using var client = await SignInAsync();
        client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await EnrollAsync(client)).StatusCode);
        Assert.AreEqual(0, _provider.Requests);
    }

    [TestMethod]
    public async Task RejectsCustomerInputAndUnavailablePlansBeforeCustomerCreation()
    {
        using var client = await SignInAsync();
        var spoof = await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "weekly", customerId = 8 });
        Assert.AreEqual(HttpStatusCode.BadRequest, spoof.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await EnrollAsync(client, "  ")).StatusCode);
        Assert.AreEqual(0, _provider.Requests);
        var catalog = await client.GetFromJsonAsync<ListPlansResponse>("/api/subscription-plans");
        Assert.AreEqual("weekly", catalog!.Plans.Single().Handle);
        Assert.AreEqual(900L, catalog.Plans.Single().PriceInCents);
        foreach (var handle in new[] { "archived", "other", "card", "unknown" })
        {
            Assert.AreEqual(HttpStatusCode.NotFound, (await EnrollAsync(client, handle)).StatusCode);
        }
        Assert.AreEqual(0, _provider.CustomersCreated);
        Assert.AreEqual(0, _provider.SubscriptionsCreated);
    }

    [TestMethod]
    public async Task ConcurrentSignupCreatesOnceAndReadsCurrentBillingDataOnlyForOwner()
    {
        using var client = await SignInAsync();
        Assert.AreEqual(0, (await MineAsync(client)).Subscriptions.Count);
        Assert.AreEqual(0, _provider.CustomersCreated);

        var results = await Task.WhenAll(EnrollAsync(client), EnrollAsync(client));
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK },
            results.Select(r => r.StatusCode).ToArray());
        foreach (var result in results)
        {
            var body = await result.Content.ReadFromJsonAsync<JsonElement>();
            Assert.AreEqual(42L, body.GetProperty("subscription").GetProperty("id").GetInt64());
            Assert.AreEqual(result.StatusCode == HttpStatusCode.Created, body.GetProperty("created").GetBoolean());
        }

        _provider.State = "past_due";
        var sub = (await MineAsync(client)).Subscriptions.Single();
        Assert.AreEqual("past_due", sub.State);
        Assert.AreEqual(800L, sub.Plan.PriceInCents);
        Assert.AreEqual(DateTimeOffset.Parse("2030-06-03T11:30:00-04:00"), sub.NextBillingDate);
        Assert.AreEqual(HttpStatusCode.OK, (await EnrollAsync(client)).StatusCode);
        using var other = await SignInAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await MineAsync(other)).Subscriptions.Count);
        Assert.AreEqual(1, _provider.CustomersCreated);
        Assert.AreEqual(1, _provider.SubscriptionsCreated);
    }

    [TestMethod]
    public async Task ReconcilesDuplicateReferenceErrors()
    {
        using var client = await SignInAsync();
        _provider.SimulateRace = true;
        Assert.AreEqual(HttpStatusCode.OK, (await EnrollAsync(client)).StatusCode);
        Assert.AreEqual(1, (await MineAsync(client)).Subscriptions.Count);
        Assert.AreEqual(1, _provider.CustomersCreated);
        Assert.AreEqual(1, _provider.SubscriptionsCreated);
    }

    [TestMethod]
    public async Task DoesNotRetryUncertainPostAndRecoversOnNextRequest()
    {
        using var client = await SignInAsync();
        _provider.LoseCreateResponse = true;
        var result = await EnrollAsync(client);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, result.StatusCode);
        Assert.IsFalse((await result.Content.ReadAsStringAsync()).Contains("sensitive"));
        Assert.AreEqual(HttpStatusCode.OK, (await EnrollAsync(client)).StatusCode);
        Assert.AreEqual(1, _provider.SubscriptionsCreated);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.TooManyRequests, HttpStatusCode.ServiceUnavailable)]
    [DataRow(HttpStatusCode.InternalServerError, HttpStatusCode.ServiceUnavailable)]
    [DataRow(HttpStatusCode.Unauthorized, HttpStatusCode.BadGateway)]
    [DataRow(HttpStatusCode.OK, HttpStatusCode.BadGateway)]
    public async Task LookupFailureNeverCreatesACustomerOrLeaksProviderData(HttpStatusCode providerStatus, HttpStatusCode expected)
    {
        using var client = await SignInAsync();
        _provider.LookupError = providerStatus;
        var response = await EnrollAsync(client);
        Assert.AreEqual(expected, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("sensitive"));
        Assert.AreEqual(0, _provider.CustomersCreated);
    }

    [TestMethod]
    public async Task RejectsMismatchedOwnership()
    {
        using var client = await SignInAsync();
        Assert.AreEqual(HttpStatusCode.Created, (await EnrollAsync(client)).StatusCode);
        _provider.WrongCustomer = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadGateway, (await EnrollAsync(client)).StatusCode);
        Assert.AreEqual(1, _provider.SubscriptionsCreated);
    }

    private static Task<HttpResponseMessage> EnrollAsync(HttpClient client, string productHandle = "weekly") =>
        client.PostAsJsonAsync("/api/subscriptions", new { productHandle });

    private static async Task<MySubscriptionsResponse> MineAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<MySubscriptionsResponse>("/api/my-subscriptions"))!;

    // Exercise the real transport and serializers, intercepting only the network boundary.
    private sealed class BillingHandler : HttpMessageHandler
    {
        private string? _reference;
        public int Requests;
        public int CustomersCreated;
        public int SubscriptionsCreated;
        public string State = "active";
        public bool SimulateRace;
        public bool LoseCreateResponse;
        public bool WrongCustomer;
        public HttpStatusCode? LookupError;

        private object Customer => new { id = 7, reference = _reference };
        private static object Product => new
        {
            name = "Weekly", handle = "weekly", price_in_cents = 900, interval = 7, interval_unit = "day",
            product_family = new { handle = "books" }
        };

        private object Subscription => new
        {
            subscription = new
            {
                id = 42, state = State, product = Product, product_price_in_cents = 800, currency = "CAD",
                customer = WrongCustomer ? new { id = 8 } : Customer, next_assessment_at = "2030-06-03T11:30:00-04:00"
            }
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref Requests);
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.example.invalid", uri.Host);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-only:x")),
                request.Headers.Authorization!.ToString());
            Assert.AreEqual("application/json", request.Headers.Accept.Single().MediaType);
            switch ((request.Method.Method, uri.AbsolutePath))
            {
                case ("GET", "/prefix/product_families/handle:books/products.json"):
                    return Json(new object[]
                    {
                        new { product = Product },
                        new { product = new { handle = "archived", archived_at = "2024-01-01T00:00:00Z" } },
                        new { product = new { handle = "other", product_family = new { handle = "games" } } },
                        new { product = new { handle = "card", require_credit_card = true } }
                    });
                case ("GET", "/prefix/customers/lookup.json"):
                    if (LookupError.HasValue)
                    {
                        return new HttpResponseMessage(LookupError.Value) { Content = new StringContent("sensitive") };
                    }
                    await Task.Delay(10, token);
                    return _reference != null && uri.Query == "?reference=" + _reference
                        ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                case ("POST", "/prefix/customers.json"):
                    Interlocked.Increment(ref CustomersCreated);
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(token)).GetProperty("customer");
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    _reference = customer.GetProperty("reference").GetString();
                    return SimulateRace ? Rejected() : Json(new { customer = Customer });
                case ("GET", "/prefix/customers/7/subscriptions.json"):
                    return Json(SubscriptionsCreated == 0 ? Array.Empty<object>() : new[] { Subscription });
                case ("POST", "/prefix/subscriptions.json"):
                    var signup = (await request.Content!.ReadFromJsonAsync<JsonElement>(token)).GetProperty("subscription");
                    Assert.AreEqual(7, signup.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("weekly", signup.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", signup.GetProperty("payment_collection_method").GetString());
                    Assert.IsFalse(string.IsNullOrWhiteSpace(signup.GetProperty("reference").GetString()));
                    Interlocked.Increment(ref SubscriptionsCreated);
                    if (LoseCreateResponse)
                    {
                        throw new HttpRequestException("sensitive");
                    }
                    return SimulateRace ? Rejected() : Json(Subscription, HttpStatusCode.Created);
                default:
                    throw new AssertFailedException("Unexpected billing operation.");
            }
        }

        private static HttpResponseMessage Rejected() =>
            Json(new { errors = new[] { "Reference already taken" } }, HttpStatusCode.UnprocessableEntity);

        private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(body) };
    }
}
