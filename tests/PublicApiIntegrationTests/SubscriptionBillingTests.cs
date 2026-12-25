using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionBillingTests
{
    [TestMethod]
    public async Task ListsPlansAndRestrictsEnrollmentToTheConfiguredOfferSet()
    {
        var stub = new BillingTransport();
        using var host = Host(stub);
        using var client = CreateClient(host);
        await AssertStatus(HttpStatusCode.Unauthorized, client.GetAsync("/api/subscription-plans"));
        await AssertStatus(HttpStatusCode.Unauthorized, client.GetAsync("/api/my-subscriptions"));
        await AssertStatus(HttpStatusCode.Unauthorized, client.PostAsJsonAsync("/api/subscriptions", new SubscribeRequest("pro")));
        Assert.AreEqual(0, stub.RequestCount);
        await SignInAsync(client);
        var plans = await client.GetFromJsonAsync<BillingList<SubscriptionPlan>>("/api/subscription-plans");
        Assert.IsFalse(plans!.IsTruncated);
        CollectionAssert.AreEqual(new[] { "pro", "basic" }, plans.Items.Select(p => p.Handle).ToArray());
        Assert.AreEqual(29900L, plans.Items[0].PriceInCents);
        Assert.AreEqual("USD", plans.Items[0].Currency);
        await AssertStatus(HttpStatusCode.BadRequest, client.PostAsJsonAsync("/api/subscriptions", new SubscribeRequest("outside-family")));
        Assert.AreEqual(0, stub.CustomerPosts + stub.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ConcurrentEnrollmentSendsOneCustomerAndOneSubscription()
    {
        var stub = new BillingTransport { HoldSubscription = true };
        using var host = Host(stub);
        using var buyer = CreateClient(host);
        await SignInAsync(buyer);
        var first = buyer.PostAsJsonAsync("/api/subscriptions", new SubscribeRequest("pro"));
        try
        {
            await stub.SubscriptionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await AssertStatus(HttpStatusCode.Accepted, buyer.PostAsJsonAsync("/api/subscriptions", new SubscribeRequest("pro")));
        }
        finally { stub.AllowSubscription.TrySetResult(); }
        using var created = await first;
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var subscription = await created.Content.ReadFromJsonAsync<ShopperSubscription>();
        Assert.AreEqual(29900L, subscription!.PriceInCents);
        Assert.AreEqual("active", subscription.State);
        Assert.IsNotNull(subscription.NextBillingDate);
        using var replay = await buyer.PostAsJsonAsync("/api/subscriptions", new SubscribeRequest("pro"));
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        Assert.AreEqual(subscription.Id, (await replay.Content.ReadFromJsonAsync<ShopperSubscription>())!.Id);
        var account = await buyer.GetFromJsonAsync<BillingList<ShopperSubscription>>("/api/my-subscriptions");
        Assert.AreEqual(subscription.Id, account!.Items.Single().Id);
        using var other = CreateClient(host);
        await SignInAsync(other, "admin@microsoft.com");
        Assert.AreEqual(0, (await other.GetFromJsonAsync<BillingList<ShopperSubscription>>("/api/my-subscriptions"))!.Items.Count);
        Assert.AreEqual(1, stub.CustomerPosts);
        Assert.AreEqual(1, stub.SubscriptionPosts);
    }

    [TestMethod]
    public async Task CommittedWritesWithDroppedConnectionsAreRecoveredWithoutResending()
    {
        var stub = new BillingTransport { DropCustomerReply = true, DropSubscriptionReply = true };
        using var host = Host(stub);
        using var client = CreateClient(host);
        await SignInAsync(client);
        await AssertStatus(HttpStatusCode.Created, client.PostAsJsonAsync("/api/subscriptions", new SubscribeRequest("basic")));
        var account = await client.GetFromJsonAsync<BillingList<ShopperSubscription>>("/api/my-subscriptions");
        Assert.AreEqual(2900L, account!.Items.Single().PriceInCents);
        Assert.AreEqual(1, stub.CustomerPosts);
        Assert.AreEqual(1, stub.SubscriptionPosts);
        Assert.IsTrue(stub.CustomerLookups >= 3);
        Assert.IsTrue(stub.SubscriptionLookups >= 2);
    }

    [TestMethod]
    public async Task UnknownWriteStaysPendingAndDoesNotResendBeforeVisibility()
    {
        var stub = new BillingTransport { HideSubscriptions = true, DropSubscriptionReply = true };
        using var host = Host(stub);
        using var client = CreateClient(host);
        await SignInAsync(client);
        await AssertStatus(HttpStatusCode.Accepted, client.PostAsJsonAsync("/api/subscriptions", new SubscribeRequest("pro")));
        await AssertStatus(HttpStatusCode.Accepted, client.PostAsJsonAsync("/api/subscriptions", new SubscribeRequest("pro")));
        Assert.AreEqual(1, stub.SubscriptionPosts);
        stub.HideSubscriptions = false;
        await AssertStatus(HttpStatusCode.OK, client.PostAsJsonAsync("/api/subscriptions", new SubscribeRequest("pro")));
        Assert.AreEqual(1, stub.SubscriptionPosts);
    }

    [TestMethod]
    public async Task WorkerReconcilesPendingClaimsWithReadsOnly()
    {
        var stub = new BillingTransport { HideSubscriptions = true, DropSubscriptionReply = true };
        using var host = Host(stub);
        using var client = CreateClient(host);
        await SignInAsync(client);
        await AssertStatus(HttpStatusCode.Accepted, client.PostAsJsonAsync("/api/subscriptions", new SubscribeRequest("pro")));
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
            var pending = await db.BillingClaims.SingleAsync(c => c.PlanHandle == "pro");
            Assert.IsNull(pending.ProviderId);
            pending.LastCheckedAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }
        stub.HideSubscriptions = false;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            await using var scope = host.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
            if (await db.BillingClaims.AnyAsync(c => c.PlanHandle == "pro" && c.ProviderId != null, timeout.Token)) break;
            await Task.Delay(100, timeout.Token);
        }
        Assert.AreEqual(1, stub.CustomerPosts);
        Assert.AreEqual(1, stub.SubscriptionPosts);
    }

    [TestMethod]
    public async Task MalformedLookupIsNotTreatedAsAbsence()
    {
        var stub = new BillingTransport { InvalidCustomerRead = true };
        using var host = Host(stub);
        using var client = CreateClient(host);
        await SignInAsync(client);
        await AssertStatus(HttpStatusCode.BadGateway, client.PostAsJsonAsync("/api/subscriptions", new SubscribeRequest("pro")));
        Assert.AreEqual(0, stub.CustomerPosts + stub.SubscriptionPosts);
    }

    [TestMethod]
    public async Task TruncatedOffersAreLabeledAndCannotBePurchased()
    {
        var stub = new BillingTransport { FullCatalog = true };
        using var host = Host(stub);
        using var client = CreateClient(host);
        await SignInAsync(client);
        var plans = await client.GetFromJsonAsync<BillingList<SubscriptionPlan>>("/api/subscription-plans");
        Assert.IsTrue(plans!.IsTruncated);
        Assert.AreEqual(10, plans.Items.Count);
        await AssertStatus(HttpStatusCode.ServiceUnavailable, client.PostAsJsonAsync("/api/subscriptions", new SubscribeRequest("plan-1")));
        Assert.AreEqual(0, stub.CustomerPosts + stub.SubscriptionPosts);
    }

    private static WebApplicationFactory<Program> Host(BillingTransport stub) => new WebApplicationFactory<Program>()
        .WithWebHostBuilder(builder => builder.UseEnvironment("Testing")
            .ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Maxio:ApiKey"] = "fake-transport-key",
                ["Maxio:Subdomain"] = "isolated-test",
                ["Maxio:ProductFamilyHandle"] = "offered",
                ["Maxio:BaseUrl"] = "https://test.invalid/billing-prefix"
            }))
            .ConfigureServices(services =>
            {
                var dbName = Guid.NewGuid().ToString();
                services.RemoveAll<DbContextOptions<CatalogContext>>();
                services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
                services.AddDbContext<CatalogContext>(options => options.UseInMemoryDatabase($"Catalog-{dbName}"));
                services.AddDbContext<AppIdentityDbContext>(options => options.UseInMemoryDatabase($"Identity-{dbName}"));
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => stub);
            }));

    private static HttpClient CreateClient(WebApplicationFactory<Program> host) =>
        host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

    private static async Task SignInAsync(HttpClient client, string user = "demouser@microsoft.com")
    {
        using var login = await client.PostAsJsonAsync("/api/authenticate", new { username = user, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var auth = await login.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(auth!.Result);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
    }

    private static async Task AssertStatus(HttpStatusCode expected, Task<HttpResponseMessage> request)
    {
        using var response = await request;
        Assert.AreEqual(expected, response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private sealed class BillingTransport : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, int> _customers = new();
        private readonly ConcurrentDictionary<string, object> _subscriptions = new();
        public TaskCompletionSource SubscriptionStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowSubscription { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int RequestCount, CustomerPosts, SubscriptionPosts, CustomerLookups, SubscriptionLookups;
        public bool DropCustomerReply, DropSubscriptionReply, HoldSubscription, InvalidCustomerRead, FullCatalog;
        public volatile bool HideSubscriptions;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Interlocked.Increment(ref RequestCount);
            Assert.AreEqual("Basic", req.Headers.Authorization?.Scheme);
            Assert.AreEqual("test.invalid", req.RequestUri!.Host);
            var path = Uri.UnescapeDataString(req.RequestUri.AbsolutePath);
            Assert.IsTrue(path.StartsWith("/billing-prefix/", StringComparison.Ordinal));
            var query = QueryHelpers.ParseQuery(req.RequestUri.Query);
            switch (path["/billing-prefix".Length..])
            {
                case "/site.json":
                    return Json(new { site = new { subdomain = "isolated-test", test = true, currency = "USD", relationship_invoicing_enabled = true } });
                case "/product_families/handle:offered/products.json":
                    var page = int.Parse(query["page"].ToString());
                    return Json(FullCatalog ? new[] { Product($"plan-{page}", 100) } : page switch
                    {
                        1 => new[] { Product("pro", 29900), Product("requires-card", 1400, true) },
                        2 => new[] { Product("basic", 2900) },
                        _ => Array.Empty<object>()
                    });
                case "/customers/lookup.json":
                    Interlocked.Increment(ref CustomerLookups);
                    if (InvalidCustomerRead) return Json(new { });
                    var customerRef = query["reference"].ToString();
                    return _customers.TryGetValue(customerRef, out var id) ? Json(Customer(id, customerRef)) : Missing();
                case "/customers.json" when req.Method == HttpMethod.Post:
                    var customer = await Body(req, "customer", ct);
                    var reference = customer.GetProperty("reference").GetString()!;
                    Assert.IsTrue(reference.StartsWith("eshop-c1-", StringComparison.Ordinal));
                    var customerId = Interlocked.Increment(ref CustomerPosts);
                    Assert.IsTrue(_customers.TryAdd(reference, customerId));
                    if (DropCustomerReply) throw new HttpRequestException("Simulated connection loss after customer commit");
                    return Json(Customer(customerId, reference), HttpStatusCode.Created);
                case "/subscriptions/lookup.json":
                    Interlocked.Increment(ref SubscriptionLookups);
                    return !HideSubscriptions && _subscriptions.TryGetValue(query["reference"].ToString(), out var found) ? Json(found) : Missing();
                case "/subscriptions.json" when req.Method == HttpMethod.Post:
                    var newSub = await Body(req, "subscription", ct);
                    var handle = newSub.GetProperty("product_handle").GetString()!;
                    var subRef = newSub.GetProperty("reference").GetString()!;
                    Assert.AreEqual("remittance", newSub.GetProperty("payment_collection_method").GetString());
                    Assert.IsFalse(newSub.TryGetProperty("payment_profile_attributes", out _));
                    var owner = _customers[newSub.GetProperty("customer_reference").GetString()!];
                    var subId = Interlocked.Increment(ref SubscriptionPosts);
                    SubscriptionStarted.TrySetResult();
                    if (HoldSubscription) await AllowSubscription.Task.WaitAsync(ct);
                    var created = new
                    {
                        subscription = new
                        {
                            id = subId, reference = subRef, customer = new { id = owner }, product = new { handle, name = handle, interval = 1, interval_unit = "month" },
                            product_price_in_cents = handle == "pro" ? 29900 : 2900, currency = "USD", state = "active", next_assessment_at = "2027-01-25T12:00:00Z"
                        }
                    };
                    Assert.IsTrue(_subscriptions.TryAdd(subRef, created));
                    if (DropSubscriptionReply) throw new HttpRequestException("Simulated connection loss after subscription commit");
                    return Json(created, HttpStatusCode.Created);
                case "/subscriptions.json":
                    return Json(!HideSubscriptions && query["page"] == "1" ? _subscriptions.Values.ToArray() : []);
                default: throw new InvalidOperationException($"Unexpected SDK route: {path}");
            }
        }

        private static object Customer(int id, string reference) => new { customer = new { id, reference } };
        private static object Product(string handle, int price, bool requiresCard = false) => new
        {
            product = new { handle, name = handle, product_family = new { handle = "offered" }, price_in_cents = price,
                interval = 1, interval_unit = "month", require_credit_card = requiresCard }
        };
        private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(body) };
        private static HttpResponseMessage Missing() => new(HttpStatusCode.NotFound);
        private static async Task<JsonElement> Body(HttpRequestMessage request, string key, CancellationToken ct)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            return body.RootElement.GetProperty(key).Clone();
        }
    }
}
