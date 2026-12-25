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
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private const string Shopper = "demouser@microsoft.com";
    private const string Plans = "/api/subscription-plans";
    private const string Mine = "/api/my-subscriptions";
    private const string Signup = "/api/subscriptions";

    private static WebApplicationFactory<Program> CreateApp(HttpMessageHandler handler) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.PostConfigure<MaxioOptions>(options =>
            {
                options.ApiKey = "fake-test-key";
                options.ProductFamilyHandle = "test-family";
                options.Subdomain = null;
                options.BaseUrl = "https://billing.invalid/prefix";
            });
            services.AddHttpClient(nameof(MaxioClient)).ConfigurePrimaryHttpMessageHandler(() => handler);
        }));

    private static async Task LoginAsync(HttpClient client, string username = Shopper)
    {
        var login = await client.PostAsJsonAsync("/api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var body = await login.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", body.GetProperty("token").GetString());
    }

    [TestMethod]
    public async Task RequiresBearerEvenWithSignInCookie()
    {
        var site = new BillingSite();
        using var app = CreateApp(site);
        using var client = ProgramTest.CreateClient(app);
        await LoginAsync(client);
        client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync(Plans)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(Signup, new { productHandle = "monthly" })).StatusCode);
        Assert.AreEqual(0, site.Calls);
    }

    [TestMethod]
    public async Task RejectsUnavailablePlansBeforeCustomerCreation()
    {
        var site = new BillingSite();
        using var app = CreateApp(site);
        using var client = ProgramTest.CreateClient(app);
        await LoginAsync(client);
        var plans = (await client.GetFromJsonAsync<JsonElement>(Plans)).GetProperty("plans");
        Assert.AreEqual(1, plans.GetArrayLength());
        Assert.AreEqual(1250, plans[0].GetProperty("priceInCents").GetInt32());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Signup, new { productHandle = " " })).StatusCode);
        foreach (var handle in new[] { "archived", "outside", "unknown" })
            Assert.AreEqual(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(Signup, new { productHandle = handle })).StatusCode);
        Assert.AreEqual(0, site.CustomerPosts);
        Assert.AreEqual(0, site.SignupPosts);
    }

    [TestMethod]
    public async Task PlansIncludeLaterPages()
    {
        using var app = CreateApp(new BillingSite { Paginate = true });
        using var client = ProgramTest.CreateClient(app);
        await LoginAsync(client);
        var plans = (await client.GetFromJsonAsync<JsonElement>(Plans)).GetProperty("plans");
        Assert.AreEqual(201, plans.GetArrayLength());
        Assert.AreEqual("monthly", plans[200].GetProperty("handle").GetString());
    }

    [TestMethod]
    public async Task DoubleClickUsesIdentityAndReadsCurrentSubscriptionOnlyForItsOwner()
    {
        var site = new BillingSite();
        using var app = CreateApp(site);
        using var client = ProgramTest.CreateClient(app);
        await LoginAsync(client);
        Assert.AreEqual(0, (await client.GetFromJsonAsync<JsonElement>(Mine)).GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(0, site.CustomerPosts);
        var payload = new { productHandle = "monthly", userId = "other", email = "other@example.org", customerId = 88 };
        var results = await Task.WhenAll(client.PostAsJsonAsync(Signup, payload), client.PostAsJsonAsync(Signup, payload));
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, results.Select(r => r.StatusCode).ToArray());
        foreach (var result in results)
        {
            var subscription = (await result.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
            Assert.AreEqual(33, subscription.GetProperty("id").GetInt32());
            Assert.AreEqual(1150, subscription.GetProperty("plan").GetProperty("priceInCents").GetInt32());
            Assert.AreEqual("active", subscription.GetProperty("state").GetString());
            Assert.AreEqual("2030-05-01T00:00:00+00:00", subscription.GetProperty("nextBillingAt").GetString());
        }
        Assert.AreEqual(1, site.CustomerPosts);
        Assert.AreEqual(1, site.SignupPosts);
        site.State = "on_hold";
        var mine = (await client.GetFromJsonAsync<JsonElement>(Mine)).GetProperty("subscriptions");
        Assert.AreEqual(1, mine.GetArrayLength());
        Assert.AreEqual("on_hold", mine[0].GetProperty("state").GetString());
        await LoginAsync(client, "admin@microsoft.com");
        Assert.AreEqual(0, (await client.GetFromJsonAsync<JsonElement>(Mine + "?customerId=22")).GetProperty("subscriptions").GetArrayLength());
    }

    [DataTestMethod]
    [DataRow("conflict")]
    [DataRow("timeout")]
    public async Task ReconcilesLostWritesWithoutReplaying(string failure)
    {
        var site = new BillingSite { Failure = failure };
        using var app = CreateApp(site);
        using var client = ProgramTest.CreateClient(app);
        await LoginAsync(client);
        var result = await client.PostAsJsonAsync(Signup, new { productHandle = "monthly" });
        Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
        Assert.AreEqual(1, site.CustomerPosts);
        Assert.AreEqual(1, site.SignupPosts);
        Assert.AreEqual(33, (await result.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription").GetProperty("id").GetInt32());
    }

    [DataTestMethod]
    [DataRow("throttled", 503)]
    [DataRow("invalid", 502)]
    [DataRow("wrong-owner", 502)]
    [DataRow("rejected", 422)]
    [DataRow("unconfirmed", 409)]
    public async Task FailsClosedWithSanitizedErrors(string failure, int status)
    {
        var site = new BillingSite { Failure = failure };
        using var app = CreateApp(site);
        using var client = ProgramTest.CreateClient(app);
        await LoginAsync(client);
        var result = await client.PostAsJsonAsync(Signup, new { productHandle = "monthly" });
        Assert.AreEqual(status, (int)result.StatusCode);
        Assert.IsFalse((await result.Content.ReadAsStringAsync()).Contains("sensitive"));
        if (failure == "throttled")
        {
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await client.GetAsync(Plans)).StatusCode);
            Assert.AreEqual(1, site.Calls);
        }
    }

    private sealed class BillingSite : HttpMessageHandler
    {
        public int Calls;
        public int CustomerPosts;
        public int SignupPosts;
        public string State = "active";
        public bool Paginate { get; init; }
        public string? Failure { get; init; }
        private string? _owner;
        private object Customer => new { id = 22, reference = _owner };
        private static object Product(string handle, string family = "test-family", string? archived = null) => new
        {
            handle, name = "Monthly", price_in_cents = 1250, interval = 1, interval_unit = "month",
            product_family = new { handle = family }, archived_at = archived
        };
        private object Record => new
        {
            subscription = new
            {
                id = 33, customer = Customer, product = Product("monthly"), product_price_in_cents = 1150,
                state = State, next_assessment_at = "2030-05-01T00:00:00Z", current_period_ends_at = "2030-06-01T00:00:00Z"
            }
        };

        private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(body) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("fake-test-key:X")), request.Headers.Authorization?.ToString());
            if (Failure == "throttled") return Json("sensitive", HttpStatusCode.TooManyRequests);
            if (Failure == "invalid") return Json("sensitive");
            if (request.Method == HttpMethod.Get)
            {
                switch (uri.AbsolutePath)
                {
                    case "/prefix/product_families/handle:test-family/products.json":
                        if (Paginate && QueryHelpers.ParseQuery(uri.Query)["page"] == "1")
                            return Json(Enumerable.Range(1, 200).Select(i => new { product = Product($"tier-{i}") }));
                        return Json(new[]
                        {
                            new { product = Product("monthly") }, new { product = Product("outside", "different") },
                            new { product = Product("archived", archived: "2020-01-01T00:00:00Z") }
                        });
                    case "/prefix/customers/lookup.json":
                        if (Failure == "wrong-owner") return Json(new { customer = new { id = 88, reference = "sensitive" } });
                        var reference = QueryHelpers.ParseQuery(uri.Query)["reference"].ToString();
                        return reference == _owner ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                    case "/prefix/customers/22/subscriptions.json":
                        return Json(SignupPosts == 0 || Failure is "unconfirmed" or "rejected" ? Array.Empty<object>() : new[] { Record });
                    case "/prefix/subscriptions/33.json":
                        return Json(Record);
                    default:
                        throw new AssertFailedException("Unexpected GET path");
                }
            }

            Assert.AreEqual(HttpMethod.Post, request.Method);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: cancellationToken);
            Assert.IsFalse(string.IsNullOrEmpty(body.GetProperty("uniqueness_token").GetString()));
            if (uri.AbsolutePath == "/prefix/customers.json")
            {
                Interlocked.Increment(ref CustomerPosts);
                var customer = body.GetProperty("customer");
                Assert.AreEqual(Shopper, customer.GetProperty("email").GetString());
                await Task.Delay(20, cancellationToken);
                _owner = customer.GetProperty("reference").GetString();
                Assert.IsTrue(Guid.TryParse(_owner, out _));
                if (Failure == "conflict") return Json("sensitive", HttpStatusCode.UnprocessableEntity);
                return Json(new { customer = Customer });
            }
            Assert.AreEqual("/prefix/subscriptions.json", uri.AbsolutePath);
            var subscription = body.GetProperty("subscription");
            Assert.AreEqual("monthly", subscription.GetProperty("product_handle").GetString());
            Assert.AreEqual(22, subscription.GetProperty("customer_id").GetInt32());
            Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
            Interlocked.Increment(ref SignupPosts);
            return Failure switch
            {
                "timeout" => throw new TaskCanceledException("sensitive"),
                "conflict" or "unconfirmed" => Json("sensitive", HttpStatusCode.Conflict),
                "rejected" => Json("sensitive", HttpStatusCode.UnprocessableEntity),
                _ => Json(Record, HttpStatusCode.Created)
            };
        }
    }
}
