using System;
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
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private readonly BillingHandler _provider = new();
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Start()
    {
        var database = new InMemoryDatabaseRoot();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
                services.AddDbContext<AppIdentityDbContext>(options =>
                    options.UseInMemoryDatabase("SubscriptionTests", database));
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => _provider);
            }));
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), HandleCookies = false
        });
    }

    [TestCleanup]
    public void Stop()
    {
        _client?.Dispose();
        _factory.Dispose();
    }

    private async Task SignInAsync(string username = "demouser@microsoft.com")
    {
        using var login = await _client.PostAsJsonAsync("api/authenticate",
            new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    private Task<HttpResponseMessage> SubscribeAsync(string productHandle = "monthly") =>
        _client.PostAsJsonAsync("api/subscriptions", new { productHandle, customerId = 999, userId = "spoof" });

    private async Task<JsonElement> MineAsync() =>
        (await _client.GetFromJsonAsync<JsonElement>("api/my-subscriptions")).GetProperty("subscriptions");

    [TestMethod]
    public async Task RequiresJwtOnEveryRoute()
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(0, _provider.Calls);
    }

    [TestMethod]
    public async Task ListsOnlyOfferedPlansAndRejectsInvalidInputBeforeWrites()
    {
        await SignInAsync();
        var plans = (await _client.GetFromJsonAsync<JsonElement>("api/subscription-plans")).GetProperty("plans");
        Assert.AreEqual(1, plans.GetArrayLength());
        Assert.AreEqual("monthly", plans[0].GetProperty("handle").GetString());
        Assert.AreEqual(3600, plans[0].GetProperty("priceInCents").GetInt32());
        foreach (var handle in new[] { " ", "foreign", "archived", "unknown" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(handle)).StatusCode);
        Assert.AreEqual(0, _provider.CustomerWrites + _provider.Enrollments);
    }

    [TestMethod]
    public async Task ReadsSecondPageAfterTransientCatalogFailure()
    {
        await SignInAsync();
        _provider.PaginateAndRetry = true;
        (await SubscribeAsync()).EnsureSuccessStatusCode();
        Assert.AreEqual(3, _provider.CatalogAttempts);
        Assert.AreEqual(1, _provider.Enrollments);
    }

    [TestMethod]
    public async Task TransientWriteFailureDoesNotTriggerAutomaticResend()
    {
        await SignInAsync();
        _provider.UnavailableOnWrite = true;
        Assert.AreEqual(HttpStatusCode.Conflict, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _provider.Enrollments);
    }

    [TestMethod]
    public async Task ConcurrentAndRepeatedPostsReturnOneSubscriptionOwnedByTheCaller()
    {
        await SignInAsync();
        Assert.AreEqual(0, (await MineAsync()).GetArrayLength());
        _provider.PendingOnCreate = true;
        var responses = await Task.WhenAll(SubscribeAsync(), SubscribeAsync(), SubscribeAsync());
        foreach (var response in responses.Append(await SubscribeAsync()))
        {
            response.EnsureSuccessStatusCode();
            var result = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
            Assert.AreEqual(73, result.GetProperty("id").GetInt32());
            Assert.AreEqual("active", result.GetProperty("state").GetString());
            Assert.AreEqual(3400, result.GetProperty("plan").GetProperty("priceInCents").GetInt32());
            Assert.AreEqual(2030, result.GetProperty("nextBillingDate").GetDateTimeOffset().Year);
        }
        Assert.AreEqual(1, _provider.CustomerWrites);
        Assert.AreEqual(1, _provider.Enrollments);
        Assert.AreEqual("demouser@microsoft.com", _provider.CustomerEmail);

        // The account must recover from missing local records and reflect subsequent provider changes.
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        Assert.AreEqual(2, db.BillingClaims.Count(c => c.ProviderId != null));
        db.BillingClaims.RemoveRange(db.BillingClaims);
        await db.SaveChangesAsync();
        _provider.State = "past_due";
        var mine = await MineAsync();
        Assert.AreEqual(1, mine.GetArrayLength());
        Assert.AreEqual("past_due", mine[0].GetProperty("state").GetString());
        (await SubscribeAsync()).EnsureSuccessStatusCode();
        Assert.AreEqual(1, _provider.Enrollments);
        await SignInAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await MineAsync()).GetArrayLength());
    }

    [TestMethod]
    public async Task ReconcilesLostCustomerAndSubscriptionResponses()
    {
        await SignInAsync();
        _provider.DropAfterAccept = true;
        (await SubscribeAsync()).EnsureSuccessStatusCode();
        Assert.AreEqual(1, _provider.CustomerWrites);
        Assert.AreEqual(1, _provider.Enrollments);
        Assert.AreEqual(1, (await MineAsync()).GetArrayLength());
    }

    [TestMethod]
    public async Task UnknownOutcomeBlocksResendUntilVisible()
    {
        await SignInAsync();
        _provider.HideSubscription = true;
        _provider.DropAfterAccept = true;
        Assert.AreEqual(HttpStatusCode.Conflict, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await SubscribeAsync()).StatusCode);
        _provider.HideSubscription = false;
        (await SubscribeAsync()).EnsureSuccessStatusCode();
        Assert.AreEqual(1, _provider.Enrollments);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        Assert.AreEqual(2, db.BillingClaims.Count(c => c.ProviderId != null));
    }

    [TestMethod]
    public async Task RejectionReleasesClaimAndConcealsProviderBody()
    {
        await SignInAsync();
        _provider.Reject = true;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private billing detail"));
        _provider.Reject = false;
        (await SubscribeAsync()).EnsureSuccessStatusCode();
        Assert.AreEqual(1, _provider.CustomerWrites);
        Assert.AreEqual(2, _provider.Enrollments);
    }

    [TestMethod]
    public async Task MalformedCatalogIsNotTreatedAsAnEmptyCatalog()
    {
        await SignInAsync();
        _provider.Malformed = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(0, _provider.CustomerWrites);
    }

    // Exercise the real SDK's serialization, server selection and error handling without network access.
    private sealed class BillingHandler : HttpMessageHandler
    {
        public int Calls;
        public int CustomerWrites;
        public int Enrollments;
        public int CatalogAttempts;
        public bool PaginateAndRetry;
        public bool UnavailableOnWrite;
        public bool Reject;
        public bool Malformed;
        public bool PendingOnCreate;
        public bool DropAfterAccept;
        public bool HideSubscription;
        public string State = "active";
        public string? CustomerEmail;
        private volatile string? _reference;
        private volatile bool _subscribed;

        private static object Product(string handle, string family = "test-family", string? archived = null) => new
        {
            handle, name = "Monthly", price_in_cents = 3600, interval = 1, interval_unit = "month",
            product_family = new { handle = family }, archived_at = archived
        };

        private object Customer => new { id = 42, reference = _reference };

        private object Subscription(string state) => new
        {
            subscription = new
            {
                id = 73, customer = Customer, product = Product("monthly"), product_price_in_cents = 3400,
                state, currency = "USD", next_assessment_at = state == "pending" ? null : "2030-01-01T00:00:00Z"
            }
        };

        private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(body) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            var path = Uri.UnescapeDataString(uri.AbsolutePath);
            switch (request.Method.Method, path)
            {
                case ("GET", "/test/product_families/handle:test-family/products.json"):
                    if (PaginateAndRetry)
                    {
                        if (Interlocked.Increment(ref CatalogAttempts) == 1)
                            return Json(new { }, HttpStatusCode.ServiceUnavailable);
                        if (QueryHelpers.ParseQuery(uri.Query)["page"] == "1")
                            return Json(Enumerable.Repeat(new { product = Product("other") }, 200));
                    }
                    if (Malformed) return Json(new[] { new { unexpected = true } });
                    return Json(new[]
                    {
                        new { product = Product("monthly") },
                        new { product = Product("foreign", "different") },
                        new { product = Product("archived", archived: "2024-02-03T00:00:00Z") }
                    });
                case ("GET", "/test/customers/lookup.json"):
                    var reference = QueryHelpers.ParseQuery(uri.Query)["reference"].ToString();
                    return _reference == reference ? Json(new { customer = Customer }) : Json(new { }, HttpStatusCode.NotFound);
                case ("POST", "/test/customers.json"):
                    Interlocked.Increment(ref CustomerWrites);
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("customer");
                    await Task.Delay(75, ct);
                    CustomerEmail = customer.GetProperty("email").GetString();
                    _reference = customer.GetProperty("reference").GetString();
                    if (DropAfterAccept) throw new HttpRequestException();
                    return Json(new { customer = Customer }, HttpStatusCode.Created);
                case ("GET", "/test/customers/42/subscriptions.json"):
                    return Json(_subscribed && !HideSubscription ? new[] { Subscription(State) } : Array.Empty<object>());
                case ("POST", "/test/subscriptions.json"):
                    Interlocked.Increment(ref Enrollments);
                    var sub = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("subscription");
                    Assert.AreEqual(42, sub.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("monthly", sub.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", sub.GetProperty("payment_collection_method").GetString());
                    if (UnavailableOnWrite)
                        return Json(new { }, HttpStatusCode.ServiceUnavailable);
                    if (Reject)
                        return Json(new { errors = new[] { "private billing detail" } }, HttpStatusCode.UnprocessableEntity);
                    await Task.Delay(PendingOnCreate ? 350 : 100, ct);
                    _subscribed = true;
                    if (DropAfterAccept) throw new HttpRequestException();
                    return Json(Subscription(PendingOnCreate ? "pending" : State), HttpStatusCode.Created);
                default:
                    throw new InvalidOperationException("Unexpected billing operation");
            }
        }
    }
}
