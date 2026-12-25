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
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions;

[TestClass]
public class SubscriptionEndpointTests
{
    [TestMethod]
    public async Task BrowsesValidPlansAndConcurrentlyEnrollsOnceForTheAuthenticatedShopper()
    {
        using var upstream = new MaxioStub();
        using var app = CreateApp(upstream);
        using var shopper = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await shopper.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await shopper.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await EnrollAsync(shopper)).StatusCode);

        await AuthenticateAsync(shopper, "demouser@microsoft.com");
        var plans = (await shopper.GetFromJsonAsync<SubscriptionPlan[]>("api/subscription-plans"))!;
        CollectionAssert.AreEquivalent(new[] { "starter", "another", "requires-card" }, plans.Select(plan => plan.Handle).ToArray());
        Assert.AreEqual(4200L, plans.Single(plan => plan.Handle == "starter").PriceInCents);
        Assert.AreEqual("EUR", plans[0].Currency);
        Assert.AreEqual(0, (await shopper.GetFromJsonAsync<ShopperSubscription[]>("api/my-subscriptions"))!.Length);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.PostAsJsonAsync("api/subscriptions", new { })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await EnrollAsync(shopper, "other-family")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await EnrollAsync(shopper, "archived")).StatusCode);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await EnrollAsync(shopper, "requires-card")).StatusCode);
        Assert.AreEqual(0, upstream.CustomerCreates);

        var attempts = await Task.WhenAll(EnrollAsync(shopper), EnrollAsync(shopper));
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, attempts.Select(r => r.StatusCode).ToArray());
        var created = (await attempts[0].Content.ReadFromJsonAsync<ShopperSubscription>())!;
        Assert.AreEqual(created, await attempts[1].Content.ReadFromJsonAsync<ShopperSubscription>());
        Assert.AreEqual("starter", created.PlanHandle);
        Assert.AreEqual("active", created.State);
        Assert.AreEqual(4200L, created.PriceInCents);
        Assert.AreEqual("EUR", created.Currency);
        Assert.AreEqual(DateTimeOffset.Parse("2027-02-01T09:00:00Z"), created.NextBillingDate);
        Assert.AreEqual(1, upstream.CustomerCreates);
        Assert.AreEqual(1, upstream.SubscriptionCreates);

        Assert.AreEqual(HttpStatusCode.Created, (await EnrollAsync(shopper, "another")).StatusCode);
        Assert.AreEqual(1, upstream.CustomerCreates);
        var mine = (await shopper.GetFromJsonAsync<ShopperSubscription[]>("api/my-subscriptions"))!;
        Assert.AreEqual(2, mine.Length);
        CollectionAssert.Contains(mine, created);

        using var anotherShopper = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        await AuthenticateAsync(anotherShopper, "admin@microsoft.com");
        Assert.AreEqual(0, (await anotherShopper.GetFromJsonAsync<ShopperSubscription[]>("api/my-subscriptions"))!.Length);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NeverResendsAnAmbiguousEnrollment(bool wasCommitted)
    {
        using var upstream = new MaxioStub { FailFirstSignup = true, CommitBeforeFailure = wasCommitted };
        using var app = CreateApp(upstream);
        using var shopper = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        await AuthenticateAsync(shopper, "demouser@microsoft.com");

        using var failed = await EnrollAsync(shopper);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.IsFalse((await failed.Content.ReadAsStringAsync()).Contains(MaxioStub.RawUpstreamDetail, StringComparison.Ordinal));
        using var retry = await EnrollAsync(shopper);
        Assert.AreEqual(wasCommitted ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable, retry.StatusCode);
        Assert.AreEqual(1, upstream.SubscriptionCreates);
    }

    private static Task<HttpResponseMessage> EnrollAsync(HttpClient client, string handle = "starter") =>
        client.PostAsJsonAsync("api/subscriptions", new { planHandle = handle, customerId = 9999, email = "not-the-shopper@example.test" });

    private static async Task AuthenticateAsync(HttpClient client, string username)
    {
        using var response = await client.PostAsJsonAsync("api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        response.EnsureSuccessStatusCode();
        var login = (await response.Content.ReadFromJsonAsync<AuthenticateResponse>())!;
        Assert.IsTrue(login.Result);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.Token);
    }

    private static WebApplicationFactory<Program> CreateApp(MaxioStub stub) => new WebApplicationFactory<Program>()
        .WithWebHostBuilder(host =>
        {
            host.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["UseOnlyInMemoryDatabase"] = "true",
                ["Maxio:ApiKey"] = MaxioStub.FakeApiKey,
                ["Maxio:BaseUrl"] = "https://billing.example.test/override/prefix",
                ["Maxio:Subdomain"] = "must-not-be-used",
                ["Maxio:ProductFamilyHandle"] = "configured-family"
            }));
            host.ConfigureServices(services => services.AddSingleton<IHttpMessageHandlerBuilderFilter>(new UseStub(stub)));
        });

    private sealed class UseStub(MaxioStub stub) : IHttpMessageHandlerBuilderFilter
    {
        public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next) => builder =>
        {
            next(builder);
            if (builder.Name == "MaxioClient")
            {
                builder.PrimaryHandler.Dispose();
                builder.PrimaryHandler = stub;
            }
        };
    }

    private sealed class MaxioStub : HttpMessageHandler
    {
        public const string FakeApiKey = "test-placeholder-only";
        public const string RawUpstreamDetail = "private upstream diagnostics";
        public bool FailFirstSignup { get; init; }
        public bool CommitBeforeFailure { get; init; }
        public int CustomerCreates => _customers.Count;
        public int SubscriptionCreates { get; private set; }
        private readonly Dictionary<string, int> _customers = new();
        private readonly Dictionary<string, (int CustomerId, object Envelope)> _subscriptions = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.example.test", uri.Host);
            StringAssert.StartsWith(uri.AbsolutePath, "/override/prefix/");
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            Assert.AreEqual(FakeApiKey + ":x", Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization!.Parameter!)));
            var path = uri.AbsolutePath["/override/prefix/".Length..];
            var query = QueryHelpers.ParseQuery(uri.Query);
            if (request.Method == HttpMethod.Get && path == "site.json")
                return Reply(new { site = new { id = 17, currency = "EUR", test = true } });
            if (request.Method == HttpMethod.Get && path == "products.json")
            {
                Assert.AreEqual("false", query["include_archived"].ToString());
                Assert.AreEqual("100", query["per_page"].ToString());
                return query["page"].ToString() == "1"
                    ? Reply(Enumerable.Range(0, 100).Select(i => new { product = Product($"unrelated-{i}", "elsewhere") }).ToArray())
                    : Reply(new[] { new { product = Product("starter") }, new { product = Product("another") },
                        new { product = Product("requires-card", card: true) }, new { product = Product("other-family", "elsewhere") },
                        new { product = Product("archived", archived: "2026-01-01T00:00:00Z") } });
            }
            if (request.Method == HttpMethod.Get && path == "customers.json")
            {
                var reference = query["q"].ToString();
                StringAssert.StartsWith(reference, "eshop-user-");
                var matches = new List<object> { new { customer = new { id = 99, reference = "not-an-exact-match" } } };
                if (_customers.TryGetValue(reference, out var id)) matches.Add(new { customer = new { id, reference } });
                return Reply(matches);
            }
            if (request.Method == HttpMethod.Post && path == "customers.json")
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var customer = body.RootElement.GetProperty("customer");
                var reference = customer.GetProperty("reference").GetString()!;
                Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                Assert.IsFalse(string.IsNullOrWhiteSpace(customer.GetProperty("first_name").GetString()));
                Assert.IsFalse(string.IsNullOrWhiteSpace(customer.GetProperty("last_name").GetString()));
                _customers.Add(reference, 1);
                return Reply(new { customer = new { id = 1, reference } });
            }
            if (request.Method == HttpMethod.Get && path == "subscriptions/lookup.json")
                return _subscriptions.TryGetValue(query["reference"].ToString(), out var found)
                    ? Reply(found.Envelope) : new HttpResponseMessage(HttpStatusCode.NotFound);
            if (request.Method == HttpMethod.Get && path == "customers/1/subscriptions.json")
                return Reply(_subscriptions.Values.Where(entry => entry.CustomerId == 1).Select(entry => entry.Envelope).ToArray());
            if (request.Method == HttpMethod.Post && path == "subscriptions.json")
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var subscription = body.RootElement.GetProperty("subscription");
                var id = subscription.GetProperty("customer_id").GetInt32();
                var handle = subscription.GetProperty("product_handle").GetString()!;
                var reference = subscription.GetProperty("reference").GetString()!;
                Assert.AreEqual(1, id);
                Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                var envelope = new { subscription = new { id = ++SubscriptionCreates, state = "active", reference,
                    product = Product(handle), customer = new { id, reference = _customers.Single().Key },
                    product_price_in_cents = 4200, currency = "EUR", next_assessment_at = "2027-02-01T09:00:00Z" } };
                var fail = FailFirstSignup && SubscriptionCreates == 1;
                if (!fail || CommitBeforeFailure) _subscriptions.Add(reference, (id, envelope));
                return fail ? Reply(new { errors = new[] { RawUpstreamDetail } }, HttpStatusCode.ServiceUnavailable)
                    : Reply(envelope, HttpStatusCode.Created);
            }
            throw new AssertFailedException($"Unexpected Maxio operation {request.Method} {path}");
        }

        private static object Product(string handle, string family = "configured-family", bool card = false, string? archived = null)
            => new { handle, name = handle, price_in_cents = 4200, interval = 1, interval_unit = "month",
                require_credit_card = card, product_family = new { handle = family }, archived_at = archived };

        private static HttpResponseMessage Reply(object body, HttpStatusCode status = HttpStatusCode.OK)
            => new(status) { Content = JsonContent.Create(body) };
    }
}
