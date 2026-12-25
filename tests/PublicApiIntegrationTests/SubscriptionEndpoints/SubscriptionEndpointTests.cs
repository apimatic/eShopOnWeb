using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTests
{
    private const string PlansPath = "api/subscription-plans";
    private const string SubscribePath = "api/subscriptions";
    private const string MySubscriptionsPath = "api/my-subscriptions";
    private const string Family = "test-shopper-plans";
    private const string Handle = "monthly-plan";
    private const long CustomerId = 3101;
    private const long SubscriptionId = 4101;
    private static readonly Uri MaxioBaseUrl = new("https://maxio.integration-test.invalid/");
    private static readonly DateTimeOffset NextBillingAt = new(2030, 6, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly SubscriptionPlan ListedPlan = new(Handle, "Monthly plan", "A cardless plan", 1299, "CAD", 1, "month");
    private static readonly SubscriptionPlan EnrolledPlan = ListedPlan with { PriceInCents = 1399 };
    private readonly string _shopperId = $"integration-shopper-{Guid.NewGuid():N}";

    [TestMethod]
    [DataRow("GET", PlansPath)]
    [DataRow("POST", SubscribePath)]
    [DataRow("GET", MySubscriptionsPath)]
    public async Task AnonymousRequestsAreChallengedWithoutCallingMaxio(string method, string path)
    {
        using var maxio = new ScriptedMaxioHandler();
        using var app = new MaxioTestApplication(maxio);
        using var client = CreateClient(app);
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST") request.Content = JsonContent.Create(new { productHandle = Handle });

        using var response = await client.SendAsync(request);

        await AssertStatusAsync(HttpStatusCode.Unauthorized, response);
        Assert.IsTrue(response.Headers.WwwAuthenticate.Any(header => header.Scheme == "Bearer"));
        maxio.AssertComplete();
    }

    [TestMethod]
    public async Task SignedTokenWithoutNameIdentifierIsForbidden()
    {
        using var maxio = new ScriptedMaxioHandler();
        using var app = new MaxioTestApplication(maxio);
        using var client = CreateClient(app);
        // The existing catalog helper issues a signed token with a name but no NameIdentifier.
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());

        using var response = await client.GetAsync(PlansPath);

        await AssertStatusAsync(HttpStatusCode.Forbidden, response);
        maxio.AssertComplete();
    }

    [TestMethod]
    public async Task PlansOnlyIncludeAvailableCardlessProductsInConfiguredFamilyAcrossPages()
    {
        using var maxio = new ScriptedMaxioHandler();
        ExpectSite(maxio);
        ExpectProductPage(maxio, 1,
            Product("other-family", family: "another-family"),
            Product("card-required", requiresCard: true),
            Product("card-policy-unknown", requiresCard: null),
            Product("archived", archivedAt: "2024-01-01T00:00:00Z"),
            Product(" "));
        ExpectProductPage(maxio, 2, Product());
        ExpectProductPage(maxio, 3);
        using var app = new MaxioTestApplication(maxio);
        using var client = CreateClient(app);
        await SignInShopperAsync(app, client, _shopperId);

        using var response = await client.GetAsync(PlansPath);

        await AssertStatusAsync(HttpStatusCode.OK, response);
        CollectionAssert.AreEqual(new[] { ListedPlan }, await response.Content.ReadFromJsonAsync<SubscriptionPlan[]>());
        maxio.AssertComplete();
    }

    [TestMethod]
    [DataRow("does-not-exist")]
    [DataRow("card-required")]
    public async Task UnavailableHandleReturnsNotFoundWithoutReadingOrWritingBillingRecords(string handle)
    {
        using var maxio = new ScriptedMaxioHandler();
        ExpectProductPage(maxio, 1, Product(), Product("card-required", requiresCard: true));
        ExpectProductPage(maxio, 2);
        using var app = new MaxioTestApplication(maxio);
        using var client = CreateClient(app);
        await SignInShopperAsync(app, client, _shopperId);

        using var response = await client.PostAsJsonAsync(SubscribePath, new { productHandle = handle });

        await AssertStatusAsync(HttpStatusCode.NotFound, response);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        Assert.AreEqual("The subscription plan is not available.", problem?.Title);
        maxio.AssertComplete();
    }

    [TestMethod]
    [DataRow(false, HttpStatusCode.Created)]
    [DataRow(true, HttpStatusCode.OK)]
    public async Task EnrollmentCreatesOrReconcilesDuplicatesAndReplayMakesNoWrites(bool duplicate, HttpStatusCode firstStatus)
    {
        using var maxio = new ScriptedMaxioHandler();
        var customerReference = CustomerReference(_shopperId);
        var subscriptionReference = "eshop-sub-" + Digest($"{customerReference}\n{Handle}");
        var customerLookup = $"customers/lookup.json?reference={customerReference}";
        var subscriptionLookup = $"subscriptions/lookup.json?reference={subscriptionReference}";
        var customer = new { customer = new { id = CustomerId, reference = customerReference } };
        var subscription = Subscription(SubscriptionId, CustomerId, subscriptionReference);
        ExpectAvailableProducts(maxio);
        maxio.ExpectGet(customerLookup, status: HttpStatusCode.NotFound);
        maxio.ExpectPost("customers.json", duplicate ? HttpStatusCode.UnprocessableEntity : HttpStatusCode.Created,
            duplicate ? null : customer, body =>
            {
                var sent = body.GetProperty("customer");
                Assert.AreEqual(customerReference, sent.GetProperty("reference").GetString());
                Assert.AreEqual(ShopperEmail(_shopperId), sent.GetProperty("email").GetString());
            });
        if (duplicate) maxio.ExpectGet(customerLookup, customer);
        maxio.ExpectGet(subscriptionLookup, status: HttpStatusCode.NotFound);
        ExpectSite(maxio, relationshipInvoicingEnabled: duplicate);
        maxio.ExpectPost("subscriptions.json", duplicate ? HttpStatusCode.Conflict : HttpStatusCode.Created,
            duplicate ? null : subscription, body =>
            {
                Assert.AreEqual(subscriptionReference, body.GetProperty("uniqueness_token").GetString());
                var sent = body.GetProperty("subscription");
                Assert.AreEqual(subscriptionReference, sent.GetProperty("reference").GetString());
                Assert.AreEqual(CustomerId, sent.GetProperty("customer_id").GetInt64());
                Assert.AreEqual(Handle, sent.GetProperty("product_handle").GetString());
                Assert.AreEqual(duplicate ? "remittance" : "invoice", sent.GetProperty("payment_collection_method").GetString());
            });
        if (duplicate) maxio.ExpectGet(subscriptionLookup, subscription);
        ExpectAvailableProducts(maxio);
        maxio.ExpectGet(customerLookup, customer);
        maxio.ExpectGet(subscriptionLookup, subscription);
        using var app = new MaxioTestApplication(maxio);
        using var client = CreateClient(app);
        await SignInShopperAsync(app, client, _shopperId);
        var request = new { productHandle = Handle };
        var expected = new ShopperSubscription(SubscriptionId, EnrolledPlan, "active", NextBillingAt);

        using var first = await client.PostAsJsonAsync(SubscribePath, request);
        await AssertStatusAsync(firstStatus, first);
        Assert.AreEqual(expected, await first.Content.ReadFromJsonAsync<ShopperSubscription>());

        using var replay = await client.PostAsJsonAsync(SubscribePath, request);
        await AssertStatusAsync(HttpStatusCode.OK, replay);
        Assert.AreEqual(expected, await replay.Content.ReadFromJsonAsync<ShopperSubscription>());
        maxio.AssertComplete();
    }

    [TestMethod]
    public async Task MySubscriptionsPaginatesAndScopesToTheAuthenticatedShopper()
    {
        var otherShopperId = _shopperId + "-b";
        const long otherCustomerId = 3102;
        using var maxio = new ScriptedMaxioHandler();
        ExpectShopperSubscriptions(maxio, _shopperId, CustomerId, SubscriptionId, 4102);
        ExpectShopperSubscriptions(maxio, otherShopperId, otherCustomerId, 4103);
        using var app = new MaxioTestApplication(maxio);
        using var firstShopper = CreateClient(app);
        using var secondShopper = CreateClient(app);
        await SignInShopperAsync(app, firstShopper, _shopperId);
        await SignInShopperAsync(app, secondShopper, otherShopperId);

        using var first = await firstShopper.GetAsync(MySubscriptionsPath);
        using var second = await secondShopper.GetAsync($"{MySubscriptionsPath}?customerId={CustomerId}&userId={_shopperId}");

        await AssertStatusAsync(HttpStatusCode.OK, first);
        await AssertStatusAsync(HttpStatusCode.OK, second);
        Assert.IsTrue(first.Headers.CacheControl?.NoStore == true);
        Assert.IsTrue(second.Headers.CacheControl?.NoStore == true);
        var firstSubscriptions = await first.Content.ReadFromJsonAsync<ShopperSubscription[]>();
        var secondSubscriptions = await second.Content.ReadFromJsonAsync<ShopperSubscription[]>();
        CollectionAssert.AreEqual(new long[] { SubscriptionId, 4102 }, firstSubscriptions?.Select(s => s.Id).ToArray());
        CollectionAssert.AreEqual(new long[] { 4103 }, secondSubscriptions?.Select(s => s.Id).ToArray());
        maxio.AssertComplete();
    }

    private sealed class MaxioTestApplication(ScriptedMaxioHandler maxio) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder) =>
            builder.UseEnvironment("Testing").ConfigureTestServices(services =>
            {
                // Override Maxio settings here so developer credentials and endpoints cannot reach the test handler.
                services.PostConfigure<MaxioOptions>(options =>
                {
                    options.BaseUrl = MaxioBaseUrl.AbsoluteUri;
                    options.ApiKey = "synthetic-maxio-test-key";
                    options.ProductFamilyHandle = Family;
                });
                services.AddHttpClient(nameof(MaxioClient)).ConfigurePrimaryHttpMessageHandler(() => maxio);
            });
    }

    private static HttpClient CreateClient(WebApplicationFactory<Program> app) => app.CreateClient(new()
    {
        BaseAddress = new Uri("https://localhost"),
        AllowAutoRedirect = false,
        HandleCookies = false
    });

    private static async Task SignInShopperAsync(WebApplicationFactory<Program> app, HttpClient client, string userId)
    {
        var email = ShopperEmail(userId);
        const string password = AuthorizationConstants.DEFAULT_PASSWORD;
        using (var scope = app.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var result = await users.CreateAsync(new ApplicationUser { Id = userId, UserName = email, Email = email }, password);
            Assert.IsTrue(result.Succeeded, string.Join("; ", result.Errors.Select(error => error.Description)));
        }

        using var response = await client.PostAsJsonAsync("api/authenticate", new AuthenticateRequest { Username = email, Password = password });
        await AssertStatusAsync(HttpStatusCode.OK, response);
        var authentication = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(authentication?.Result == true && !string.IsNullOrEmpty(authentication.Token), "Test shopper sign-in failed.");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authentication!.Token);
    }

    private static string ShopperEmail(string userId) => $"{userId}@example.test";
    private static string CustomerReference(string userId) => "eshop-customer-" + Digest(userId);
    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static object Product(string handle = Handle, string family = Family, bool? requiresCard = false, string? archivedAt = null) => new
    {
        handle, name = "Monthly plan", description = "A cardless plan", price_in_cents = 1299,
        interval = 1, interval_unit = "month", require_credit_card = requiresCard, archived_at = archivedAt,
        product_family = new { handle = family }
    };

    private static object Subscription(long id, long customerId, string? reference = null) => new
    {
        subscription = new
        {
            id, reference, customer = new { id = customerId }, product = Product(),
            product_price_in_cents = 1399, currency = "CAD", state = "active", next_assessment_at = NextBillingAt
        }
    };

    private static void ExpectSite(ScriptedMaxioHandler maxio, bool relationshipInvoicingEnabled = false) =>
        maxio.ExpectGet("site.json", new { site = new { currency = "CAD", relationship_invoicing_enabled = relationshipInvoicingEnabled } });

    private static void ExpectProductPage(ScriptedMaxioHandler maxio, int page, params object[] products) =>
        maxio.ExpectGet($"product_families/handle:{Family}/products.json?page={page}&per_page=200",
            products.Select(product => new { product }).ToArray());

    private static void ExpectAvailableProducts(ScriptedMaxioHandler maxio)
    {
        ExpectProductPage(maxio, 1, Product());
        ExpectProductPage(maxio, 2);
    }

    private static void ExpectShopperSubscriptions(ScriptedMaxioHandler maxio, string shopper, long customerId, params long[] subscriptionIds)
    {
        var reference = CustomerReference(shopper);
        maxio.ExpectGet($"customers/lookup.json?reference={reference}", new { customer = new { id = customerId, reference } });
        for (var index = 0; index < subscriptionIds.Length; index++)
        {
            maxio.ExpectGet($"subscriptions.json?customer_id={customerId}&page={index + 1}&per_page=200",
                new[] { Subscription(subscriptionIds[index], customerId) });
        }
        maxio.ExpectGet($"subscriptions.json?customer_id={customerId}&page={subscriptionIds.Length + 1}&per_page=200", Array.Empty<object>());
    }

    private static async Task AssertStatusAsync(HttpStatusCode expectedStatus, HttpResponseMessage response)
    {
        if (expectedStatus != response.StatusCode)
            Assert.AreEqual(expectedStatus, response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private sealed class ScriptedMaxioHandler : HttpMessageHandler
    {
        private readonly ConcurrentQueue<ExpectedRequest> _expected = new();
        private readonly ConcurrentQueue<string> _unexpected = new();

        public void ExpectGet(string path, object? response = null, HttpStatusCode status = HttpStatusCode.OK) =>
            _expected.Enqueue(new(HttpMethod.Get, path, response, status, null));

        public void ExpectPost(string path, HttpStatusCode status, object? response, Action<JsonElement> checkBody) =>
            _expected.Enqueue(new(HttpMethod.Post, path, response, status, checkBody));

        public void AssertComplete()
        {
            Assert.IsTrue(_unexpected.IsEmpty, $"Unexpected Maxio calls: {string.Join(", ", _unexpected)}");
            Assert.IsTrue(_expected.IsEmpty, $"Missing Maxio calls: {string.Join(", ", _expected.Select(call => $"{call.Method} {call.Path}"))}");
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (!_expected.TryDequeue(out var call) || request.Method != call.Method || uri != new Uri(MaxioBaseUrl, call.Path))
            {
                var message = $"Unexpected Maxio call: {request.Method} {uri}. Expected: {call?.Method} {call?.Path}.";
                _unexpected.Enqueue(message);
                throw new AssertFailedException(message);
            }

            if (call.CheckBody is not null)
            {
                Assert.IsNotNull(request.Content);
                call.CheckBody(await request.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: cancellationToken));
            }

            return new HttpResponseMessage(call.Status)
            {
                Content = new StringContent(JsonSerializer.Serialize(call.Response ?? new { }), Encoding.UTF8, "application/json")
            };
        }

        private sealed record ExpectedRequest(HttpMethod Method, string Path, object? Response, HttpStatusCode Status,
            Action<JsonElement>? CheckBody);
    }
}
