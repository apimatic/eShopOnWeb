using System;
using System.Collections.Concurrent;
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
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionEndpointsTests
{
    [TestMethod]
    public async Task JwtCatalogEnrollmentReplayAndAccountIsolation()
    {
        var provider = new MaxioStub();
        using var app = CreateApp(provider);
        using var shopper = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        foreach (var path in new[] { "subscription-plans", "my-subscriptions" })
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await shopper.GetAsync("/api/" + path)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync(shopper)).StatusCode);
        Assert.AreEqual(0, provider.Calls);

        await SignInAsync(shopper, "demouser@microsoft.com");
        var plans = await shopper.GetFromJsonAsync<SubscriptionPlan[]>("/api/subscription-plans");
        Assert.IsNotNull(plans);
        Assert.AreEqual(1, plans.Length);
        Assert.AreEqual("example-plan", plans[0].Handle);
        Assert.AreEqual("EUR", plans[0].Currency);
        var initiallyEmpty = await shopper.GetFromJsonAsync<SubscriptionDetails[]>("/api/my-subscriptions");
        Assert.AreEqual(0, initiallyEmpty!.Length);

        using var invalid = await shopper.PostAsJsonAsync("/api/subscriptions", new SubscribeRequest(null));
        Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var outOfFamily = await shopper.PostAsJsonAsync("/api/subscriptions", new SubscribeRequest("other-plan"));
        Assert.AreEqual(HttpStatusCode.NotFound, outOfFamily.StatusCode);
        Assert.AreEqual(0, provider.CustomerCount);

        var responses = await Task.WhenAll(SubscribeAsync(shopper), SubscribeAsync(shopper));
        try
        {
            Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
            Assert.IsTrue(responses.All(r => r.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK or HttpStatusCode.Conflict));
        }
        finally
        {
            foreach (var response in responses) response.Dispose();
        }

        using var replay = await SubscribeAsync(shopper);
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        var subscription = await replay.Content.ReadFromJsonAsync<SubscriptionDetails>();
        Assert.IsNotNull(subscription);
        Assert.AreEqual(1299L, subscription.PriceInCents);
        Assert.AreEqual("active", subscription.State);
        Assert.AreEqual(new DateTimeOffset(2030, 1, 2, 0, 0, 0, TimeSpan.Zero), subscription.NextBillingAt);
        var mine = await shopper.GetFromJsonAsync<SubscriptionDetails[]>("/api/my-subscriptions");
        Assert.AreEqual(subscription, mine!.Single());
        Assert.AreEqual(1, provider.CustomerCount);
        Assert.AreEqual(1, provider.SubscriptionWrites);

        using var otherShopper = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await SignInAsync(otherShopper, "admin@microsoft.com");
        Assert.AreEqual(0, (await otherShopper.GetFromJsonAsync<SubscriptionDetails[]>("/api/my-subscriptions"))!.Length);
    }

    [DataTestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task AmbiguousWriteIsReconciledOrFencedRatherThanResent(bool commits)
    {
        var provider = new MaxioStub { FailWrite = true, CommitFailedWrite = commits };
        using var app = CreateApp(provider);
        using var shopper = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await SignInAsync(shopper, "demouser@microsoft.com");
        using var first = await SubscribeAsync(shopper);
        Assert.AreEqual(commits ? HttpStatusCode.OK : HttpStatusCode.BadGateway, first.StatusCode);
        Assert.IsFalse((await first.Content.ReadAsStringAsync()).Contains("private upstream payload", StringComparison.Ordinal));
        using var replay = await SubscribeAsync(shopper);
        Assert.AreEqual(commits ? HttpStatusCode.OK : HttpStatusCode.Conflict, replay.StatusCode);
        Assert.AreEqual(1, provider.SubscriptionWrites);
    }

    private static WebApplicationFactory<Program> CreateApp(MaxioStub provider) => new WebApplicationFactory<Program>()
        .WithWebHostBuilder(web =>
        {
            web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Maxio:BaseUrl"] = "https://example.invalid/vendor",
                ["Maxio:Subdomain"] = "not-used",
                ["Maxio:ApiKey"] = provider.FakeKey,
                ["Maxio:ProductFamilyHandle"] = "example-family"
            }));
            var database = Guid.NewGuid().ToString("N");
            web.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<CatalogContext>>();
                services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
                services.AddScoped(_ => new DbContextOptionsBuilder<CatalogContext>()
                    .UseInMemoryDatabase("Catalog-" + database).Options);
                services.AddScoped(_ => new DbContextOptionsBuilder<AppIdentityDbContext>()
                    .UseInMemoryDatabase("Identity-" + database).Options);
                services.AddHttpClient("MaxioClient").ConfigurePrimaryHttpMessageHandler(() => provider);
            });
        });

    private static async Task SignInAsync(HttpClient client, string user)
    {
        using var response = await client.PostAsJsonAsync("/api/authenticate", new { username = user, password = AuthorizationConstants.DEFAULT_PASSWORD });
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", result.GetProperty("token").GetString());
    }

    private static Task<HttpResponseMessage> SubscribeAsync(HttpClient client) =>
        client.PostAsJsonAsync("/api/subscriptions", new SubscribeRequest("example-plan"));

    private sealed class MaxioStub : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, long> _customers = new();
        private readonly ConcurrentDictionary<string, (long CustomerId, object Envelope)> _subscriptions = new();
        private long _id = 10;
        private int _subscriptionWrites;
        private int _calls;
        public string FakeKey { get; } = Guid.NewGuid().ToString("N");
        public int CustomerCount => _customers.Count;
        public int SubscriptionWrites => _subscriptionWrites;
        public int Calls => _calls;
        public bool FailWrite { get; init; }
        public bool CommitFailedWrite { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            var uri = request.RequestUri!;
            Assert.AreEqual("example.invalid", uri.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            Assert.AreEqual(FakeKey + ":x", Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization!.Parameter!)));
            switch (uri.AbsolutePath)
            {
                case "/vendor/site.json":
                    return Response(HttpStatusCode.OK, new { site = new { id = 10, currency = "EUR", relationship_invoicing_enabled = true } });
                case "/vendor/product_families/handle:example-family/products.json":
                    Assert.AreEqual("?page=1&per_page=200", uri.Query);
                    return Response(HttpStatusCode.OK, new[] { new { product = Product("example-plan") }, new { product = Product("out-of-family") } });
                case "/vendor/products/handle/example-plan.json":
                    return Response(HttpStatusCode.OK, new { product = Product("example-plan") });
                case "/vendor/products/handle/other-plan.json":
                    return Response(HttpStatusCode.OK, new { product = Product("other-plan") });
                case "/vendor/customers/lookup.json":
                    var customerReference = Reference(uri);
                    return _customers.TryGetValue(customerReference, out var id)
                        ? Response(HttpStatusCode.OK, new { customer = new { id, reference = customerReference } })
                        : Response(HttpStatusCode.NotFound);
                case "/vendor/customers.json":
                    Assert.AreEqual(HttpMethod.Post, request.Method);
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: ct)).GetProperty("customer");
                    var reference = customer.GetProperty("reference").GetString()!;
                    Assert.IsFalse(reference.Contains('@'));
                    var customerId = Interlocked.Increment(ref _id);
                    return _customers.TryAdd(reference, customerId)
                        ? Response(HttpStatusCode.OK, new { customer = new { id = customerId, reference } })
                        : Response(HttpStatusCode.UnprocessableEntity, new { errors = new[] { "Reference already taken." } });
                case "/vendor/subscriptions/lookup.json":
                    return _subscriptions.TryGetValue(Reference(uri), out var existing)
                        ? Response(HttpStatusCode.OK, existing.Envelope) : Response(HttpStatusCode.NotFound);
                case "/vendor/subscriptions.json":
                    Assert.AreEqual(HttpMethod.Post, request.Method);
                    Interlocked.Increment(ref _subscriptionWrites);
                    var enrollment = (await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: ct)).GetProperty("subscription");
                    Assert.AreEqual("remittance", enrollment.GetProperty("payment_collection_method").GetString());
                    var plan = enrollment.GetProperty("product_handle").GetString()!;
                    var owner = enrollment.GetProperty("customer_id").GetInt64();
                    var enrollmentReference = enrollment.GetProperty("reference").GetString()!;
                    await Task.Delay(50, ct);
                    var result = new { subscription = new { id = Interlocked.Increment(ref _id), customer = new { id = owner }, reference = enrollmentReference,
                        state = "active", product = Product(plan), product_price_in_cents = 1299, currency = "EUR", next_assessment_at = "2030-01-02T00:00:00Z" } };
                    if (!FailWrite || CommitFailedWrite) _subscriptions[enrollmentReference] = (owner, result);
                    return FailWrite ? Response(HttpStatusCode.InternalServerError, "private upstream payload") : Response(HttpStatusCode.Created, result);
                default:
                    var segments = uri.AbsolutePath.Split('/');
                    Assert.IsTrue(segments.Length == 5 && segments[2] == "customers" && segments[4] == "subscriptions.json");
                    return Response(HttpStatusCode.OK, _subscriptions.Values.Where(s => s.CustomerId == long.Parse(segments[3])).Select(s => s.Envelope).ToArray());
            }
        }

        private static string Reference(Uri uri) => Uri.UnescapeDataString(uri.Query["?reference=".Length..]);
        private static object Product(string handle) => new { handle, name = "Example", price_in_cents = 1299, interval = 1, interval_unit = "month", require_credit_card = false,
            product_family = new { id = 3, handle = handle == "example-plan" ? "example-family" : "other-family" } };
        private static HttpResponseMessage Response(HttpStatusCode status, object? body = null) => new(status) { Content = JsonContent.Create(body) };
    }
}
