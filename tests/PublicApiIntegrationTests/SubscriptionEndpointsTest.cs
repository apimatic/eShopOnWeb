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
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionEndpointsTest
{
    [TestMethod]
    public async Task BrowsesEnrollsAndReplaysWithAnIsolatedAccount()
    {
        using var maxio = new MaxioStub();
        using var factory = CreateFactory(maxio);
        using var shopper = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using var other = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await shopper.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await shopper.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = "monthly" })).StatusCode);
        await AuthenticateAsync(shopper, "demouser@microsoft.com");
        await AuthenticateAsync(other, "admin@microsoft.com");

        var plans = await shopper.GetFromJsonAsync<SubscriptionPlan[]>("/api/subscription-plans");
        Assert.AreEqual("monthly", plans!.Single().Handle);
        Assert.AreEqual(2900L, plans!.Single().PriceInCents);
        Assert.AreEqual("USD", plans!.Single().Currency);
        Assert.AreEqual(2, maxio.PagesRead);

        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.PostAsJsonAsync("/api/subscriptions", new { })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = " " })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = "outside" })).StatusCode);
        Assert.AreEqual(0, maxio.CustomerWrites);
        Assert.AreEqual(0, maxio.SubscriptionWrites);
        Assert.AreEqual(0, (await shopper.GetFromJsonAsync<ShopperSubscription[]>("/api/my-subscriptions"))!.Length);

        // Body-supplied identity is ignored; both the customer and subscription use the JWT principal.
        var request = new { planHandle = "monthly", userId = "someone-else", email = "not-the-shopper@example.test" };
        using var first = await shopper.PostAsJsonAsync("/api/subscriptions", request);
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        var enrollment = await first.Content.ReadFromJsonAsync<ShopperSubscription>();
        Assert.AreEqual(new ShopperSubscription(61, "monthly", "Monthly plan", 3100, "USD", "active",
            DateTimeOffset.Parse("2030-02-20T12:00:00Z")), enrollment);

        using var replay = await shopper.PostAsJsonAsync("/api/subscriptions", request);
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        Assert.AreEqual(enrollment, await replay.Content.ReadFromJsonAsync<ShopperSubscription>());
        Assert.AreEqual(enrollment, (await shopper.GetFromJsonAsync<ShopperSubscription[]>("/api/my-subscriptions"))!.Single());
        Assert.AreEqual(0, (await other.GetFromJsonAsync<ShopperSubscription[]>("/api/my-subscriptions"))!.Length);
        Assert.AreEqual(1, maxio.CustomerWrites);
        Assert.AreEqual(1, maxio.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ReconcilesAConflictingWriteByReferenceWithoutRetryingThePost()
    {
        using var maxio = new MaxioStub { SimulateCompetingWrite = true };
        using var factory = CreateFactory(maxio);
        using var shopper = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await AuthenticateAsync(shopper, "demouser@microsoft.com");

        using var response = await shopper.PostAsJsonAsync("/api/subscriptions", new { planHandle = "monthly" });

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(61L, (await response.Content.ReadFromJsonAsync<ShopperSubscription>())!.Id);
        Assert.AreEqual(1, maxio.CustomerWrites);
        Assert.AreEqual(1, maxio.SubscriptionWrites);
    }

    [TestMethod]
    public async Task DoesNotExposeProviderErrorBodies()
    {
        using var maxio = new MaxioStub { SiteUnavailable = true };
        using var factory = CreateFactory(maxio);
        using var shopper = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await AuthenticateAsync(shopper, "demouser@microsoft.com");

        using var response = await shopper.GetAsync("/api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private upstream detail"));
    }

    private static WebApplicationFactory<Program> CreateFactory(MaxioStub maxio) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(host => host.ConfigureTestServices(services =>
        {
            services.RemoveAll<ISubscriptionBilling>();
            services.AddSingleton<ISubscriptionBilling>(new MaxioBilling(new HttpClient(maxio, disposeHandler: false),
                Options.Create(new MaxioSettings { ApiKey = "fake", BaseUrl = "http://localhost/billing/v1", ProductFamilyHandle = "demo-family" }),
                NullLogger<MaxioBilling>.Instance));
        }));

    private static async Task AuthenticateAsync(HttpClient client, string username)
    {
        using var response = await client.PostAsJsonAsync("/api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        response.EnsureSuccessStatusCode();
        var auth = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.IsTrue(auth.GetProperty("result").GetBoolean());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.GetProperty("token").GetString());
    }

    private sealed class MaxioStub : HttpMessageHandler
    {
        private string? _customerReference;
        private string? _subscriptionReference;
        private bool _reportedPending;
        public bool SimulateCompetingWrite { get; init; }
        public bool SiteUnavailable { get; init; }
        public int CustomerWrites { get; private set; }
        public int SubscriptionWrites { get; private set; }
        public int PagesRead { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual("Basic", request.Headers.Authorization!.Scheme);
            Assert.AreEqual("fake:X", System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization.Parameter!)));
            var uri = request.RequestUri!;
            Assert.AreEqual("localhost", uri.Host);
            var path = uri.AbsolutePath;
            Assert.IsTrue(path.StartsWith("/billing/v1/", StringComparison.Ordinal));
            path = path["/billing/v1/".Length..];

            if (path == "site.json")
                return SiteUnavailable ? Json(new { errors = new[] { "private upstream detail" } }, HttpStatusCode.ServiceUnavailable)
                    : Json(new { site = new { currency = "USD" } });
            if (path == "product_families/handle:demo-family/products.json")
            {
                PagesRead++;
                if (uri.Query == "?page=1&per_page=200&include_archived=false")
                    return Json(Enumerable.Repeat(new { product = Product("outside", "different-family") }, 200).ToArray());
                Assert.AreEqual("?page=2&per_page=200&include_archived=false", uri.Query);
                return Json(new[] { new { product = Product("monthly", "demo-family") } });
            }
            if (path == "products/handle/monthly.json") return Json(new { product = Product("monthly", "demo-family") });
            if (path == "products/handle/outside.json") return Json(new { product = Product("outside", "different-family") });
            if (path == "customers/lookup.json") return Matches(uri, _customerReference) ? Json(new { customer = Customer() }) : Missing();
            if (path == "subscriptions/lookup.json")
            {
                if (!Matches(uri, _subscriptionReference)) return Missing();
                var pending = SimulateCompetingWrite && !_reportedPending;
                _reportedPending = true;
                return Json(Subscription(pending));
            }
            if (path == "customers/42/subscriptions.json") return Json(new[] { Subscription() });

            Assert.AreEqual(HttpMethod.Post, request.Method);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: cancellationToken);
            if (path == "customers.json")
            {
                CustomerWrites++;
                var customer = body.GetProperty("customer");
                Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                _customerReference = customer.GetProperty("reference").GetString();
                return Json(new { customer = Customer() }, SimulateCompetingWrite ? HttpStatusCode.UnprocessableEntity : HttpStatusCode.Created);
            }

            Assert.AreEqual("subscriptions.json", path);
            SubscriptionWrites++;
            var subscription = body.GetProperty("subscription");
            Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
            Assert.AreEqual(42, subscription.GetProperty("customer_id").GetInt32());
            Assert.AreEqual(10, subscription.GetProperty("product_id").GetInt32());
            _subscriptionReference = subscription.GetProperty("reference").GetString();
            return Json(Subscription(), SimulateCompetingWrite ? HttpStatusCode.UnprocessableEntity : HttpStatusCode.Created);
        }

        private object Customer() => new { id = 42, reference = _customerReference };
        private object Subscription(bool pending = false) => new { subscription = new
        {
            id = 61, reference = _subscriptionReference, customer = Customer(), product = Product("monthly", "demo-family"),
            product_price_in_cents = 3100, currency = "USD", state = pending ? "pending" : "active",
            next_assessment_at = pending ? null : "2030-02-20T12:00:00Z"
        } };
        private static object Product(string handle, string family) => new
        {
            id = 10, handle, name = "Monthly plan", price_in_cents = 2900, interval = 1, interval_unit = "month",
            require_credit_card = false, product_family = new { handle = family }
        };
        private static bool Matches(Uri uri, string? reference) => reference is not null && uri.Query == $"?reference={reference}";
        private static HttpResponseMessage Missing() => new(HttpStatusCode.NotFound);
        private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = JsonContent.Create(body) };
    }
}
