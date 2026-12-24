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
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private const string Plans = "/api/subscription-plans";
    private const string Subscribe = "/api/subscriptions";
    private const string Mine = "/api/my-subscriptions";
    private static readonly object Selection = new { productHandle = "reader" };
    private readonly BillingHandler _provider = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Initialize()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Maxio:BaseUrl"] = "https://billing.invalid/prefix",
                ["Maxio:ProductFamilyHandle"] = "journals",
                ["Maxio:ApiKey"] = _provider.Key
            }));
            builder.ConfigureTestServices(services => services.AddHttpClient(nameof(MaxioClient))
                .ConfigurePrimaryHttpMessageHandler(() => _provider));
        });
        _client = _app.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = false,
            AllowAutoRedirect = false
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
        var response = await _client.PostAsJsonAsync("/api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var auth = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(auth!.Result);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
    }

    [TestMethod]
    public async Task AllRoutesRequireBearerAuthentication()
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Plans)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.PostAsJsonAsync(Subscribe, Selection)).StatusCode);
        Assert.AreEqual(0, _provider.Requests);
    }

    [TestMethod]
    public async Task OnlyAvailableFamilyPlansCanBePurchasedAndCallerCannotSupplyIdentity()
    {
        await LoginAsync();
        var plans = (await _client.GetFromJsonAsync<JsonElement>(Plans)).GetProperty("plans");
        Assert.AreEqual(1, plans.GetArrayLength());
        Assert.AreEqual("reader", plans[0].GetProperty("handle").GetString());
        Assert.AreEqual(1234, plans[0].GetProperty("priceInCents").GetInt32());
        foreach (var handle in new[] { "", "other", "archived", "card", "missing" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync(Subscribe, new { productHandle = handle })).StatusCode);
        var spoof = await _client.PostAsJsonAsync(Subscribe, new { productHandle = "reader", customerId = 7 });
        Assert.AreEqual(HttpStatusCode.BadRequest, spoof.StatusCode);
        Assert.AreEqual(0, _provider.CustomerPosts);
        Assert.AreEqual(0, _provider.SubscriptionPosts);
    }

    [TestMethod]
    public async Task DoubleClickCreatesOneCustomerAndSubscriptionAndReadsLiveAccountState()
    {
        await LoginAsync();
        Assert.AreEqual(0, (await AccountAsync()).Length);
        Assert.AreEqual(0, _provider.CustomerPosts);
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => _client.PostAsJsonAsync(Subscribe, Selection)));
        Assert.AreEqual(1, results.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(3, results.Count(r => r.StatusCode == HttpStatusCode.OK));
        foreach (var response in results)
        {
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            var subscription = body.GetProperty("subscription").Deserialize<Subscription>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Assert.AreEqual(42L, subscription.Id);
            Assert.AreEqual(990L, subscription.Plan.PriceInCents);
            Assert.AreEqual("active", subscription.State);
            Assert.AreEqual(DateTimeOffset.Parse("2030-03-01T10:00:00-05:00"), subscription.NextBillingAt);
        }
        Assert.AreEqual(1, _provider.CustomerPosts);
        Assert.AreEqual(1, _provider.SubscriptionPosts);
        _provider.State = "past_due";
        Assert.AreEqual("past_due", (await AccountAsync()).Single().State);
        await LoginAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await AccountAsync()).Length);
        Assert.AreEqual(1, _provider.CustomerPosts);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Conflict)]
    [DataRow(HttpStatusCode.GatewayTimeout)]
    public async Task RecoversFromLostWriteResponsesByReadingInsteadOfReposting(HttpStatusCode status)
    {
        await LoginAsync();
        _provider.LostWriteResponse = status;
        var response = await _client.PostAsJsonAsync(Subscribe, Selection);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(42L, (await AccountAsync()).Single().Id);
        Assert.AreEqual(1, _provider.CustomerPosts);
        Assert.AreEqual(1, _provider.SubscriptionPosts);
    }

    [TestMethod]
    public async Task DoesNotReportSuccessOrRetryWhenConflictCannotBeReconciled()
    {
        await LoginAsync();
        _provider.HideEnrollment = true;
        _provider.LostWriteResponse = HttpStatusCode.Conflict;
        var response = await _client.PostAsJsonAsync(Subscribe, Selection);
        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
        Assert.AreEqual(1, _provider.SubscriptionPosts);
        Assert.AreEqual(0, (await AccountAsync()).Length);
    }

    [TestMethod]
    public async Task ReadsNextCatalogPageEvenWhenFirstPageIsFilteredOut()
    {
        await LoginAsync();
        _provider.ArchivedFirstPage = true;
        var plans = (await _client.GetFromJsonAsync<JsonElement>(Plans)).GetProperty("plans");
        Assert.AreEqual("reader", plans[0].GetProperty("handle").GetString());
        Assert.AreEqual(2, _provider.Requests);
    }

    [TestMethod]
    public async Task ThrottlingPausesRequestsAndNeverForwardsProviderBody()
    {
        await LoginAsync();
        _provider.Throttle = true;
        var response = await _client.GetAsync(Plans);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("sensitive detail"));
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await _client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(1, _provider.Requests);
    }

    private async Task<Subscription[]> AccountAsync() =>
        (await _client.GetFromJsonAsync<JsonElement>(Mine)).GetProperty("subscriptions")
            .Deserialize<Subscription[]>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    private sealed class BillingHandler : HttpMessageHandler
    {
        public string Key { get; } = Guid.NewGuid().ToString();
        public int Requests;
        public int CustomerPosts;
        public int SubscriptionPosts;
        public string State = "active";
        public HttpStatusCode? LostWriteResponse;
        public bool Throttle;
        public bool HideEnrollment;
        public bool ArchivedFirstPage;
        private string? _reference;
        private string? _customerToken;

        private static object Product(string handle, string family = "journals", bool card = false, string? archived = null) =>
            new { handle, name = "Reader", product_family = new { handle = family }, price_in_cents = 1234, interval = 1,
                interval_unit = "month", require_credit_card = card, archived_at = archived };

        private object Customer => new { id = 7, reference = _reference };
        private object Enrollment => new { subscription = new { id = 42, customer = Customer, product = Product("reader"),
            product_price_in_cents = 990, currency = "CAD", state = State, next_assessment_at = "2030-03-01T10:00:00-05:00" } };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            Assert.AreEqual("billing.invalid", request.RequestUri!.Host);
            Assert.IsTrue(request.Headers.Authorization?.Scheme == "Basic" &&
                request.Headers.Authorization.Parameter == Convert.ToBase64String(Encoding.UTF8.GetBytes(Key + ":X")));
            if (Throttle) return new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("sensitive detail") };
            var path = request.RequestUri.AbsolutePath;
            if (request.Method == HttpMethod.Get)
            {
                return path switch
                {
                    "/prefix/product_families/handle:journals/products.json" when ArchivedFirstPage && request.RequestUri.Query.StartsWith("?page=1&") =>
                        Json(Enumerable.Range(1, 200).Select(i => new { product = Product($"old-{i}", archived: "2025-01-01T00:00:00Z") })),
                    "/prefix/product_families/handle:journals/products.json" => Json(new[]
                    {
                        new { product = Product("reader") }, new { product = Product("other", "unrelated") },
                        new { product = Product("card", card: true) }, new { product = Product("archived", archived: "2025-01-01T00:00:00Z") }
                    }),
                    "/prefix/customers/lookup.json" => _reference != null && request.RequestUri.Query == "?reference=" + _reference
                        ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound),
                    "/prefix/customers/7/subscriptions.json" => Json(SubscriptionPosts > 0 && !HideEnrollment ? new[] { Enrollment } : Array.Empty<object>()),
                    _ => throw new AssertFailedException(path)
                };
            }

            Assert.AreEqual(HttpMethod.Post, request.Method);
            var json = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: cancellationToken);
            var token = json.GetProperty("uniqueness_token").GetString();
            Assert.IsFalse(string.IsNullOrWhiteSpace(token));
            if (path == "/prefix/customers.json")
            {
                Interlocked.Increment(ref CustomerPosts);
                _customerToken = token;
                var customer = json.GetProperty("customer");
                Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                _reference = customer.GetProperty("reference").GetString();
                Assert.IsFalse(string.IsNullOrWhiteSpace(_reference) || _reference.Contains('@'));
                return Json(new { customer = Customer }, LostWriteResponse ?? HttpStatusCode.OK);
            }
            Assert.AreEqual("/prefix/subscriptions.json", path);
            Assert.AreNotEqual(_customerToken, token);
            var signup = json.GetProperty("subscription");
            Assert.AreEqual(7, signup.GetProperty("customer_id").GetInt32());
            Assert.AreEqual("reader", signup.GetProperty("product_handle").GetString());
            Assert.AreEqual("remittance", signup.GetProperty("payment_collection_method").GetString());
            await Task.Delay(20, cancellationToken);
            Interlocked.Increment(ref SubscriptionPosts);
            return Json(Enrollment, LostWriteResponse ?? HttpStatusCode.Created);
        }

        private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(body) };
    }
}
