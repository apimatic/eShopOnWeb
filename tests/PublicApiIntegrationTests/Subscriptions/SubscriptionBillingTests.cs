using System;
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
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions;

[TestClass]
public class SubscriptionBillingTests
{
    [TestMethod]
    public async Task BrowseEnrollAndReplayConcurrentlyWithoutDuplicateWrites()
    {
        var provider = new ProviderStub();
        using var app = CreateApp(provider);
        using var anonymous = CreateHttpsClient(app);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync("api/subscriptions", new { planHandle = "monthly" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/my-subscriptions")).StatusCode);
        using var shopper = await ShopperAsync(app);
        var plans = await shopper.GetFromJsonAsync<SubscriptionPlansResponse>("api/subscription-plans");
        Assert.IsFalse(plans!.IsPartial);
        Assert.AreEqual("monthly", plans.Items.Single().Handle);
        Assert.AreEqual(2900L, plans.Items.Single().PriceInCents);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(shopper, "hidden")).StatusCode);
        Assert.AreEqual(0, provider.CustomerPosts);

        var both = await Task.WhenAll(SubscribeAsync(shopper), SubscribeAsync(shopper));
        Assert.AreEqual(1, both.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.IsTrue(both.All(r => r.StatusCode is HttpStatusCode.Created or HttpStatusCode.Accepted or HttpStatusCode.OK));
        var replay = await SubscribeAsync(shopper);
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        var account = (await shopper.GetFromJsonAsync<MySubscriptionsResponse>("api/my-subscriptions"))!;
        var item = account.Items.Single();
        Assert.IsFalse(account.IsPartial);
        Assert.AreEqual(2400L, item.PriceInCents); // The enrolled price is not today's catalog price.
        Assert.AreEqual("active", item.State);
        Assert.AreEqual(DateTimeOffset.Parse("2027-01-04T00:00:00Z"), item.NextBillingAt);
        Assert.AreEqual(1, provider.CustomerPosts);
        Assert.AreEqual(1, provider.SubscriptionPosts);

        using var second = await ShopperAsync(app, "admin@microsoft.com");
        Assert.AreEqual(0, (await second.GetFromJsonAsync<MySubscriptionsResponse>("api/my-subscriptions"))!.Items.Count);
    }

    [TestMethod]
    public async Task ReconcilesCustomerWhenConnectionDropsAfterDispatch()
    {
        var provider = new ProviderStub { DropCustomerResponse = true };
        using var app = CreateApp(provider);
        using var shopper = await ShopperAsync(app);
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync(shopper)).StatusCode);
        Assert.AreEqual(1, provider.CustomerPosts);
        Assert.AreEqual(1, provider.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ReconcilesSubscriptionByCustomerAndPlanWhenConnectionDrops()
    {
        var provider = new ProviderStub { DropSubscriptionResponse = true, HideSubscriptionLookup = true };
        using var app = CreateApp(provider);
        using var shopper = await ShopperAsync(app);
        var enrolled = await SubscribeAsync(shopper);
        Assert.AreEqual(HttpStatusCode.OK, enrolled.StatusCode);
        Assert.AreEqual(42, (await enrolled.Content.ReadFromJsonAsync<SubscriptionDetails>())!.Id);
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync(shopper)).StatusCode);
        Assert.AreEqual(1, provider.SubscriptionPosts);
    }

    [TestMethod]
    public async Task UnconfirmedWriteRemainsPendingUntilProviderShowsIt()
    {
        var provider = new ProviderStub { DropSubscriptionResponse = true, HideSubscription = true };
        using var app = CreateApp(provider);
        using var shopper = await ShopperAsync(app);
        Assert.AreEqual(HttpStatusCode.Accepted, (await SubscribeAsync(shopper)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Accepted, (await SubscribeAsync(shopper)).StatusCode);
        var pending = (await shopper.GetFromJsonAsync<MySubscriptionsResponse>("api/my-subscriptions"))!;
        CollectionAssert.AreEqual(new[] { "monthly" }, pending.PendingPlanHandles.ToArray());
        Assert.AreEqual(0, pending.Items.Count);
        provider.HideSubscription = false;
        var settled = (await shopper.GetFromJsonAsync<MySubscriptionsResponse>("api/my-subscriptions"))!;
        Assert.AreEqual(0, settled.PendingPlanHandles.Count);
        Assert.AreEqual(42, settled.Items.Single().Id);
        Assert.AreEqual(1, provider.SubscriptionPosts);
    }

    [TestMethod]
    public async Task TruncatedCatalogIsSignaledAndDoesNotAuthorizeEnrollment()
    {
        var provider = new ProviderStub { RepeatCatalogPage = true };
        using var app = CreateApp(provider);
        using var shopper = await ShopperAsync(app);
        Assert.IsTrue((await shopper.GetFromJsonAsync<SubscriptionPlansResponse>("api/subscription-plans"))!.IsPartial);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await SubscribeAsync(shopper)).StatusCode);
        Assert.AreEqual(0, provider.CustomerPosts);
    }

    [TestMethod]
    public async Task DefiniteRefusalReleasesTheEnrollmentClaim()
    {
        var provider = new ProviderStub { DeclineSubscription = true };
        using var app = CreateApp(provider);
        using var shopper = await ShopperAsync(app);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await SubscribeAsync(shopper)).StatusCode);
        provider.DeclineSubscription = false;
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync(shopper)).StatusCode);
        Assert.AreEqual(1, provider.CustomerPosts);
        Assert.AreEqual(2, provider.SubscriptionPosts);
    }

    [TestMethod]
    public async Task InvalidSuccessfulResponseTriggersReconciliationRatherThanResending()
    {
        var provider = new ProviderStub { MalformSubscriptionResponse = true };
        using var app = CreateApp(provider);
        using var shopper = await ShopperAsync(app);
        var enrolled = await SubscribeAsync(shopper);
        Assert.AreEqual(HttpStatusCode.OK, enrolled.StatusCode);
        Assert.AreEqual(42, (await enrolled.Content.ReadFromJsonAsync<SubscriptionDetails>())!.Id);
        Assert.AreEqual(1, provider.SubscriptionPosts);
    }

    private static WebApplicationFactory<Program> CreateApp(ProviderStub provider) => new BillingTestApp(provider);

    private sealed class BillingTestApp(ProviderStub provider) : WebApplicationFactory<Program>
    {
        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureHostConfiguration(config => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["UseOnlyInMemoryDatabase"] = "true", ["Maxio:ApiKey"] = "fixture-key", ["Maxio:Subdomain"] = "fixture-site",
                ["Maxio:BaseUrl"] = "https://fixture.invalid/sandbox", ["Maxio:ProductFamilyHandle"] = "fixture-family"
            }));
            return base.CreateHost(builder);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            var name = Guid.NewGuid().ToString("N");
            builder.ConfigureServices(services =>
            {
                services.AddScoped(_ => new DbContextOptionsBuilder<CatalogContext>()
                    .UseInMemoryDatabase("catalog-" + name).Options);
                services.AddScoped(_ => new DbContextOptionsBuilder<Microsoft.eShopWeb.Infrastructure.Identity.AppIdentityDbContext>()
                    .UseInMemoryDatabase("identity-" + name).Options);
                services.AddHttpClient("MaxioBilling").ConfigurePrimaryHttpMessageHandler(sp =>
                {
                    provider.Services = sp;
                    return provider;
                });
            });
        }
    }

    private static HttpClient CreateHttpsClient(WebApplicationFactory<Program> app) => app.CreateClient(new()
    {
        BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false
    });

    private static async Task<HttpClient> ShopperAsync(WebApplicationFactory<Program> app, string username = "demouser@microsoft.com")
    {
        var client = CreateHttpsClient(app);
        var login = await client.PostAsJsonAsync("api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var response = await login.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(response!.Result);
        client.DefaultRequestHeaders.Authorization = new("Bearer", response.Token);
        return client;
    }

    private static Task<HttpResponseMessage> SubscribeAsync(HttpClient shopper, string planHandle = "monthly") =>
        shopper.PostAsJsonAsync("api/subscriptions", new { planHandle, customerId = 999, priceInCents = 1 });

    private sealed class ProviderStub : HttpMessageHandler
    {
        public IServiceProvider Services { get; set; } = null!;
        public int CustomerPosts;
        public int SubscriptionPosts;
        public bool DropCustomerResponse, DropSubscriptionResponse, HideSubscriptionLookup, HideSubscription, RepeatCatalogPage, DeclineSubscription, MalformSubscriptionResponse;
        private volatile string? _customer;
        private volatile string? _subscription;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.AreEqual("fixture.invalid", request.RequestUri!.Host);
            Assert.AreEqual(new AuthenticationHeaderValue("Basic", "Zml4dHVyZS1rZXk6eA=="), request.Headers.Authorization);
            Assert.IsTrue(request.RequestUri.AbsolutePath.StartsWith("/sandbox/", StringComparison.Ordinal));
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.RequestUri.Query);
            switch (request.RequestUri.AbsolutePath[8..])
            {
                case "/site.json":
                    return Reply(new { site = new { subdomain = "fixture-site", currency = "USD", test = true, relationship_invoicing_enabled = true } });
                case "/products.json":
                    if (!RepeatCatalogPage && query["page"] != "1") return Reply(Array.Empty<object>());
                    return Reply(new[] { Offer("monthly", "fixture-family", 1), Offer("hidden", "another-family", 2) });
                case "/customers/lookup.json":
                    return _customer is { } customer && query["reference"] == customer ? Customer(customer) : Missing();
                case "/customers.json":
                    Assert.AreEqual(HttpMethod.Post, request.Method);
                    Interlocked.Increment(ref CustomerPosts);
                    using (var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)))
                    {
                        var body = json.RootElement.GetProperty("customer");
                        var reference = body.GetProperty("reference").GetString()!;
                        Assert.AreEqual("demouser@microsoft.com", body.GetProperty("email").GetString());
                        await AssertClaimWasCommittedAsync(reference, ct);
                        await Task.Delay(40, ct);
                        _customer = reference;
                        if (DropCustomerResponse) throw new HttpRequestException("fixture connection reset after customer creation");
                        return Customer(reference);
                    }
                case "/subscriptions/lookup.json":
                    return !HideSubscription && !HideSubscriptionLookup && _subscription is { } subscription && query["reference"] == subscription
                        ? Reply(Subscription(subscription)) : Missing();
                case "/subscriptions.json" when request.Method == HttpMethod.Get:
                    Assert.AreEqual("11", query["customer_id"].ToString());
                    return !HideSubscription && _subscription is { } saved && query["page"] == "1"
                        ? Reply(new[] { Subscription(HideSubscriptionLookup ? null : saved) }) : Reply(Array.Empty<object>());
                case "/subscriptions.json":
                    Assert.AreEqual(HttpMethod.Post, request.Method);
                    Interlocked.Increment(ref SubscriptionPosts);
                    using (var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)))
                    {
                        var body = json.RootElement.GetProperty("subscription");
                        var reference = body.GetProperty("reference").GetString()!;
                        Assert.AreEqual(11, body.GetProperty("customer_id").GetInt32());
                        Assert.AreEqual("monthly", body.GetProperty("product_handle").GetString());
                        Assert.AreEqual("remittance", body.GetProperty("payment_collection_method").GetString());
                        await AssertClaimWasCommittedAsync(reference, ct);
                        await Task.Delay(40, ct);
                        if (DeclineSubscription) return Reply(new { errors = new[] { "declined" } }, HttpStatusCode.UnprocessableEntity);
                        _subscription = reference;
                        if (DropSubscriptionResponse) throw new HttpRequestException("fixture connection reset after subscription creation");
                        if (MalformSubscriptionResponse) return Reply(new { subscription = "invalid" });
                        return Reply(Subscription(reference));
                    }
                default: throw new AssertFailedException("Unexpected fixture route.");
            }
        }

        private async Task AssertClaimWasCommittedAsync(string reference, CancellationToken ct)
        {
            using var scope = Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
            Assert.IsTrue(await db.BillingClaims.AsNoTracking().AnyAsync(c => c.Reference == reference && c.ProviderId == null, ct));
        }

        private static object Offer(string handle, string family, int id) => new { product = new
        {
            id, handle, name = handle, price_in_cents = 2900, interval = 1, interval_unit = "month",
            product_family = new { handle = family }, require_credit_card = false, taxable = false
        } };

        private static HttpResponseMessage Customer(string reference) => Reply(new { customer = new { id = 11, reference } });
        private static object Subscription(string? reference) => new { subscription = new
        {
            id = 42, reference, customer = new { id = 11 }, product = new { name = "Monthly", handle = "monthly" },
            product_price_in_cents = 2400, currency = "USD", state = "active", next_assessment_at = "2027-01-04T00:00:00Z"
        } };
        private static HttpResponseMessage Missing() => new(HttpStatusCode.NotFound);
        private static HttpResponseMessage Reply(object payload, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = JsonContent.Create(payload) };
    }
}
