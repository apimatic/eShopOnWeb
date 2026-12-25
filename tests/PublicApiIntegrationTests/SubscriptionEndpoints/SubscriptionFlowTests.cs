using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionFlowTests
{
    [DataTestMethod]
    [DataRow("/api/subscription-plans", false)]
    [DataRow("/api/subscriptions", true)]
    [DataRow("/api/my-subscriptions", false)]
    public async Task RequiresJwt(string route, bool post)
    {
        using var maxio = new MaxioStub();
        using var host = CreateHost(maxio);
        using var client = CreateClient(host);
        using var response = post ? await client.PostAsJsonAsync(route, new { planHandle = "pro" }) : await client.GetAsync(route);
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, maxio.Calls);
    }

    [TestMethod]
    public async Task UsesConfiguredOfferSetAndNeverWritesForOutOfFamilyHandle()
    {
        using var maxio = new MaxioStub();
        using var host = CreateHost(maxio);
        using var client = CreateClient(host);
        await Login(client);
        var result = await client.GetFromJsonAsync<SubscriptionPlanList>("/api/subscription-plans");
        Assert.IsFalse(result!.IsPartial);
        Assert.AreEqual("pro", result.Items[0].PlanHandle);
        Assert.AreEqual(2499L, result.Items[0].PriceInCents);
        Assert.AreEqual("standard", result.Items[1].PlanHandle);
        Assert.AreEqual(2, result.Items.Count);
        using var invalid = await Subscribe(client, "not-offered");
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        Assert.AreEqual(0, maxio.CustomerWrites + maxio.SubscriptionWrites);
    }

    [TestMethod]
    public async Task DoesNotEnrollFromAPartialCatalog()
    {
        using var maxio = new MaxioStub { EndlessCatalog = true };
        using var host = CreateHost(maxio);
        using var client = CreateClient(host);
        await Login(client);
        var result = await client.GetFromJsonAsync<SubscriptionPlanList>("/api/subscription-plans");
        Assert.IsTrue(result!.IsPartial);
        Assert.AreEqual(10, maxio.CatalogReads);
        using var response = await Subscribe(client, "pro");
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.AreEqual(0, maxio.CustomerWrites + maxio.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ConcurrentEnrollmentSendsOneWritePerResourceAndIsolatesShoppers()
    {
        using var maxio = new MaxioStub { PauseCustomer = true };
        using var host = CreateHost(maxio);
        using var client = CreateClient(host);
        using var other = CreateClient(host);
        await Login(client);
        await Login(other, "admin@microsoft.com");
        var first = Subscribe(client, "pro");
        await maxio.CustomerStarted.Task.WaitAsync(TimeSpan.FromSeconds(8));
        using var concurrent = await Subscribe(client, "pro");
        Assert.AreEqual(HttpStatusCode.Accepted, concurrent.StatusCode);
        maxio.CustomerMayFinish.TrySetResult();
        using var created = await first;
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var subscription = await created.Content.ReadFromJsonAsync<ShopperSubscription>();
        Assert.AreEqual(2399L, subscription!.PriceInCents); // Subscription price, not the current catalog price.
        Assert.AreEqual("active", subscription.State);
        Assert.AreEqual(DateTimeOffset.Parse("2030-01-25T08:00:00Z"), subscription.NextBillingAt);
        using var replay = await Subscribe(client, "pro");
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        Assert.AreEqual(subscription.Id, (await replay.Content.ReadFromJsonAsync<ShopperSubscription>())!.Id);
        using var different = await Subscribe(client, "standard");
        Assert.AreEqual(HttpStatusCode.Conflict, different.StatusCode);
        Assert.AreEqual(1, maxio.CustomerWrites);
        Assert.AreEqual(1, maxio.SubscriptionWrites);
        Assert.AreEqual(0, (await Account(other)).Items.Count);
        var own = await Account(client);
        Assert.AreEqual(subscription.Id, own.Items[0].Id);
        Assert.IsFalse(own.ReconciliationPending);
    }

    [TestMethod]
    public async Task CustomerCommitThenDisconnectIsReconciledWithoutASecondWrite()
    {
        using var maxio = new MaxioStub { DropCustomerResponse = true };
        using var host = CreateHost(maxio);
        using var client = CreateClient(host);
        await Login(client);
        using var response = await Subscribe(client, "pro");
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, maxio.CustomerWrites);
        Assert.AreEqual(1, maxio.SubscriptionWrites);
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SubscriptionCommitThenDisconnectOrMalformedSuccessIsReconciledWithoutASecondWrite(bool malformed)
    {
        using var maxio = new MaxioStub { DropSubscriptionResponse = !malformed, MalformedSubscriptionResponse = malformed };
        using var host = CreateHost(maxio);
        using var client = CreateClient(host);
        await Login(client);
        using var response = await Subscribe(client, "pro");
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, maxio.SubscriptionWrites);
        Assert.IsFalse((await Account(client)).ReconciliationPending);
    }

    [TestMethod]
    public async Task UncertainUnavailableWriteStaysPendingUntilProviderMakesItVisible()
    {
        using var maxio = new MaxioStub { SubscriptionUnavailable = true, HideSubscription = true };
        using var host = CreateHost(maxio);
        using var client = CreateClient(host);
        await Login(client);
        using var response = await Subscribe(client, "pro");
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode);
        Assert.AreEqual("/api/my-subscriptions", response.Headers.Location!.OriginalString);
        Assert.IsTrue((await Account(client)).ReconciliationPending);
        using var replay = await Subscribe(client, "pro");
        Assert.AreEqual(HttpStatusCode.Accepted, replay.StatusCode);
        Assert.AreEqual(1, maxio.SubscriptionWrites);
        maxio.HideSubscription = false;
        var account = await Account(client);
        Assert.AreEqual(1, account.Items.Count);
        Assert.IsFalse(account.ReconciliationPending);
        Assert.AreEqual(1, maxio.SubscriptionWrites);
    }

    [TestMethod]
    public async Task DevelopmentRejectsNonSandboxBeforeReadingTheCatalog()
    {
        using var maxio = new MaxioStub { IsSandbox = false };
        using var host = CreateHost(maxio);
        using var client = CreateClient(host);
        await Login(client);
        using var result = await client.GetAsync("/api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.BadGateway, result.StatusCode);
        Assert.AreEqual(0, maxio.CatalogReads);
    }

    private static WebApplicationFactory<Program> CreateHost(MaxioStub maxio) => new WebApplicationFactory<Program>()
        .WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Maxio:ApiKey"] = "stub-only-key",
                ["Maxio:BaseUrl"] = "https://billing.invalid/provider",
                ["Maxio:Subdomain"] = "ignored-when-overridden",
                ["Maxio:ProductFamilyHandle"] = "test-family",
                ["UseOnlyInMemoryDatabase"] = "true"
            }));
            var database = Guid.NewGuid().ToString();
            builder.ConfigureTestServices(services =>
            {
                services.AddScoped(_ => new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(database).Options);
                services.AddScoped(_ => new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(database + "-identity").Options);
                services.AddHttpClient("MaxioBilling").ConfigurePrimaryHttpMessageHandler(() => maxio);
            });
        });

    private static HttpClient CreateClient(WebApplicationFactory<Program> host) => host.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://localhost"), HandleCookies = false });

    private static async Task Login(HttpClient client, string username = "demouser@microsoft.com")
    {
        using var response = await client.PostAsJsonAsync("/api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        response.EnsureSuccessStatusCode();
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", payload.GetProperty("token").GetString());
    }

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string handle) => client.PostAsJsonAsync("/api/subscriptions", new { planHandle = handle });
    private static async Task<ShopperSubscriptionList> Account(HttpClient client) => (await client.GetFromJsonAsync<ShopperSubscriptionList>("/api/my-subscriptions"))!;

    private sealed class MaxioStub : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, object> _customers = new();
        private int _customerId = 40;
        private object? _subscription;
        private int _owner;
        public int Calls, CustomerWrites, SubscriptionWrites, CatalogReads;
        public bool IsSandbox = true;
        public bool EndlessCatalog, PauseCustomer, DropCustomerResponse, DropSubscriptionResponse, MalformedSubscriptionResponse, SubscriptionUnavailable;
        public volatile bool HideSubscription;
        public TaskCompletionSource CustomerStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CustomerMayFinish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            Assert.IsTrue(Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization!.Parameter!)) == "stub-only-key:x",
                "Expected the test-only Basic credential.");
            switch (Uri.UnescapeDataString(uri.AbsolutePath))
            {
                case "/provider/site.json":
                    return Reply(new { site = new { currency = "USD", subdomain = "fixture", test = IsSandbox, relationship_invoicing_enabled = true } });
                case "/provider/product_families/handle:test-family/products.json":
                    Interlocked.Increment(ref CatalogReads);
                    Assert.IsTrue(uri.Query.Contains("include_archived=false", StringComparison.OrdinalIgnoreCase));
                    return EndlessCatalog || Array.Exists(uri.Query.Split('&', '?'), part => part == "page=1")
                        ? Reply(new[] { Product("pro"), Product("standard"), Product("card-required", true) }) : Reply(Array.Empty<object>());
                case "/provider/customers/lookup.json":
                    var reference = Uri.UnescapeDataString(uri.Query.Split('=')[1]);
                    return _customers.TryGetValue(reference, out var existing) ? Reply(existing) : Reply(new {}, HttpStatusCode.NotFound);
                case "/provider/customers.json":
                {
                    Assert.AreEqual(HttpMethod.Post, request.Method);
                    Interlocked.Increment(ref CustomerWrites);
                    CustomerStarted.TrySetResult();
                    if (PauseCustomer) await CustomerMayFinish.Task.WaitAsync(ct);
                    using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                    var customer = json.RootElement.GetProperty("customer");
                    var referenceKey = customer.GetProperty("reference").GetString()!;
                    var saved = new { customer = new { id = Interlocked.Increment(ref _customerId), reference = referenceKey } };
                    Assert.IsTrue(_customers.TryAdd(referenceKey, saved));
                    if (DropCustomerResponse) throw new HttpRequestException("test: connection dropped after commit");
                    return Reply(saved, HttpStatusCode.Created);
                }
                case "/provider/subscriptions.json":
                {
                    Assert.AreEqual(HttpMethod.Post, request.Method);
                    Interlocked.Increment(ref SubscriptionWrites);
                    using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                    var sub = json.RootElement.GetProperty("subscription");
                    Assert.IsFalse(sub.TryGetProperty("credit_card_attributes", out _));
                    Assert.AreEqual("remittance", sub.GetProperty("payment_collection_method").GetString());
                    _owner = sub.GetProperty("customer_id").GetInt32();
                    _subscription = new { subscription = new { id = 200, reference = sub.GetProperty("reference").GetString(),
                        state = "active", product_price_in_cents = 2399, currency = "USD", next_assessment_at = "2030-01-25T08:00:00Z",
                        customer = new { id = _owner }, product = new { handle = sub.GetProperty("product_handle").GetString(), name = "Fixture" } } };
                    if (DropSubscriptionResponse) throw new HttpRequestException("test: connection dropped after commit");
                    if (MalformedSubscriptionResponse) return Reply(new { subscription = "invalid" }, HttpStatusCode.Created);
                    if (SubscriptionUnavailable) return Reply(new {}, HttpStatusCode.ServiceUnavailable);
                    return Reply(_subscription, HttpStatusCode.Created);
                }
                default:
                    if (uri.AbsolutePath == $"/provider/customers/{_owner}/subscriptions.json" && _subscription is { } enrolled && !HideSubscription)
                        return Reply(new[] { enrolled });
                    if (uri.AbsolutePath.StartsWith("/provider/customers/", StringComparison.Ordinal) && uri.AbsolutePath.EndsWith("/subscriptions.json", StringComparison.Ordinal))
                        return Reply(Array.Empty<object>());
                    throw new AssertFailedException("Unexpected provider operation: " + uri.AbsolutePath);
            }
        }

        private static object Product(string handle, bool card = false) => new { product = new { handle, name = "Fixture", price_in_cents = 2499, interval = 1, interval_unit = "month", require_credit_card = card } };
        private static HttpResponseMessage Reply(object body, HttpStatusCode status = HttpStatusCode.OK) => new(status)
        { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
    }
}
