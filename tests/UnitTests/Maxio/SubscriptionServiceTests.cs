using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Maxio;

public class SubscriptionServiceTests
{
    private const string User = "demouser@microsoft.com";
    private const string ProHandle = "eshop-pro";

    private sealed class TestContext
    {
        public required SubscriptionService Service { get; init; }
        public required FakeMaxioSite Site { get; init; }
        public required StubHandler Handler { get; init; }
        public required CatalogContext Catalog { get; init; }
        public required string DbName { get; init; }

        /// <summary>
        /// A second context over the same in-memory store — models another request's claim
        /// existing in the store while this request's own context has not tracked it. This
        /// is the production race: each request owns a scoped <see cref="CatalogContext"/>,
        /// so a duplicate claim surfaces as a store rejection (DbUpdateException) at
        /// SaveChanges, never as a change-tracker conflict at Add.
        /// </summary>
        public CatalogContext OtherContext() =>
            new(new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(DbName).Options);
    }

    private static async Task<TestContext> CreateContextAsync()
    {
        var site = new FakeMaxioSite();
        site.AddProduct(7126957, ProHandle, "Pro Plan", 29900);
        site.AddProduct(7126958, "basic-plan", "Basic Plan", 2900);

        var client = MaxioTestHelpers.CreateClient(site, out var handler);
        var dbName = "maxio-tests-" + Guid.NewGuid();
        var catalog = new CatalogContext(
            new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(dbName).Options);
        var userManager = await MaxioTestHelpers.CreateUserManagerAsync(User);
        var planService = new SubscriptionPlanService(
            client, MaxioTestHelpers.Settings(), NullLogger<SubscriptionPlanService>.Instance);
        var service = new SubscriptionService(
            client, catalog, userManager, planService, NullLogger<SubscriptionService>.Instance);

        return new TestContext { Service = service, Site = site, Handler = handler, Catalog = catalog, DbName = dbName };
    }

    // ------------------------------------------------------------------
    // Hero flow
    // ------------------------------------------------------------------

    [Fact]
    public async Task Subscribe_HappyPath_CreatesCustomerAndSubscription()
    {
        var ctx = await CreateContextAsync();

        var result = await ctx.Service.SubscribeAsync(User, ProHandle, Guid.NewGuid(), CancellationToken.None);

        Assert.False(result.AlreadyExisted);
        Assert.Equal(501, result.Subscription.Id);
        Assert.Equal(ProHandle, result.Subscription.PlanHandle);
        Assert.Equal("Pro Plan", result.Subscription.PlanName);
        Assert.Equal("active", result.Subscription.State);
        Assert.Equal(29900, result.Subscription.PriceInCents);
        Assert.Equal("USD", result.Subscription.Currency);
        Assert.NotNull(result.Subscription.NextBillingDate);
        Assert.False(string.IsNullOrEmpty(result.Subscription.Reference));

        // One customer create, one subscription create.
        Assert.Equal(1, ctx.Site.CreateCustomerPosts);
        Assert.Equal(1, ctx.Site.CreateSubscriptionPosts);

        // The customer's reference is the app user id — the reconciliation key.
        Assert.NotNull(ctx.Site.Customer);
        Assert.Equal(User, ctx.Site.Customer!.Reference);

        // Both claims recorded their results.
        var customerClaim = await ctx.Catalog.MaxioCustomerClaims.FindAsync(User);
        Assert.NotNull(customerClaim);
        Assert.Equal(42, customerClaim!.MaxioCustomerId);

        var subscriptionClaim = await ctx.Catalog.MaxioSubscriptionClaims.FindAsync(User, ProHandle);
        Assert.NotNull(subscriptionClaim);
        Assert.Equal(501, subscriptionClaim!.MaxioSubscriptionId);
        Assert.Equal("active", subscriptionClaim.State);
        Assert.Equal(result.Subscription.Reference, subscriptionClaim.Reference);
    }

    [Fact]
    public async Task Subscribe_PlanOutsideConfiguredFamily_RejectsWithoutAnyMaxioWrite()
    {
        var ctx = await CreateContextAsync();

        var ex = await Assert.ThrowsAsync<MaxioBillingException>(
            () => ctx.Service.SubscribeAsync(User, "bogus-plan", Guid.NewGuid(), CancellationToken.None));

        Assert.Equal(404, ex.StatusCode);
        Assert.Equal(0, ctx.Site.CreateCustomerPosts);
        Assert.Equal(0, ctx.Site.CreateSubscriptionPosts);
        Assert.Empty(await ctx.Catalog.MaxioCustomerClaims.ToListAsync());
        Assert.Empty(await ctx.Catalog.MaxioSubscriptionClaims.ToListAsync());
    }

    [Fact]
    public async Task Subscribe_Twice_ReturnsExistingSubscriptionWithoutSecondCreate()
    {
        var ctx = await CreateContextAsync();

        var first = await ctx.Service.SubscribeAsync(User, ProHandle, Guid.NewGuid(), CancellationToken.None);
        var second = await ctx.Service.SubscribeAsync(User, ProHandle, Guid.NewGuid(), CancellationToken.None);

        Assert.True(second.AlreadyExisted);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Equal(1, ctx.Site.CreateSubscriptionPosts);

        // One customer only — the second call resolved it by reference.
        Assert.Equal(1, ctx.Site.CreateCustomerPosts);
    }

    [Fact]
    public async Task Subscribe_ExistingCanceledSubscription_AllowsANewOne()
    {
        var ctx = await CreateContextAsync();
        ctx.Site.Customer = new FakeCustomer { Id = 42, Reference = User };
        ctx.Site.Subscriptions.Add(new FakeSubscription { Id = 400, Reference = "old-ref", ProductHandle = ProHandle, State = "canceled" });

        var result = await ctx.Service.SubscribeAsync(User, ProHandle, Guid.NewGuid(), CancellationToken.None);

        Assert.False(result.AlreadyExisted);
        Assert.Equal(1, ctx.Site.CreateSubscriptionPosts);
        Assert.NotEqual(400, result.Subscription.Id);
    }

    // ------------------------------------------------------------------
    // Duplicate claims (concurrent double-click)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Subscribe_ClaimConflictWithCreateInProgress_Throws409()
    {
        var ctx = await CreateContextAsync();
        ctx.Site.Customer = new FakeCustomer { Id = 42, Reference = User };

        // An earlier request's claim, its create still in flight — written through a
        // second context, as the earlier request's own scoped context would have done.
        var other = ctx.OtherContext();
        other.MaxioSubscriptionClaims.Add(new MaxioSubscriptionClaim
        {
            UserId = User,
            ProductHandle = ProHandle,
            Reference = "in-flight-ref",
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await other.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<MaxioBillingException>(
            () => ctx.Service.SubscribeAsync(User, ProHandle, Guid.NewGuid(), CancellationToken.None));

        Assert.Equal(409, ex.StatusCode);
        Assert.Equal(0, ctx.Site.CreateSubscriptionPosts);
    }

    [Fact]
    public async Task Subscribe_ClaimConflictWithSettledSubscription_ReturnsIt()
    {
        var ctx = await CreateContextAsync();
        ctx.Site.Customer = new FakeCustomer { Id = 42, Reference = User };

        var other = ctx.OtherContext();
        other.MaxioSubscriptionClaims.Add(new MaxioSubscriptionClaim
        {
            UserId = User,
            ProductHandle = ProHandle,
            Reference = "settled-ref",
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await other.SaveChangesAsync();

        // The earlier request's subscription is findable by its reference (the list route
        // cannot see it yet — the race a concurrent caller hits).
        ctx.Site.FindSubscriptionOverrides["settled-ref"] = new FakeSubscription
        {
            Id = 555,
            Reference = "settled-ref",
            ProductHandle = ProHandle,
            State = "active",
        };

        var result = await ctx.Service.SubscribeAsync(User, ProHandle, Guid.NewGuid(), CancellationToken.None);

        Assert.True(result.AlreadyExisted);
        Assert.Equal(555, result.Subscription.Id);
        Assert.Equal(0, ctx.Site.CreateSubscriptionPosts);
    }

    [Fact]
    public async Task Subscribe_CustomerClaimConflictWithCreateInProgress_Throws409()
    {
        var ctx = await CreateContextAsync();
        // No customer on the site: the ensure step's read 404s and reaches the claim.

        var other = ctx.OtherContext();
        other.MaxioCustomerClaims.Add(new MaxioCustomerClaim
        {
            UserId = User,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await other.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<MaxioBillingException>(
            () => ctx.Service.SubscribeAsync(User, ProHandle, Guid.NewGuid(), CancellationToken.None));

        Assert.Equal(409, ex.StatusCode);
        Assert.Equal(0, ctx.Site.CreateCustomerPosts);
    }

    // ------------------------------------------------------------------
    // Unknown outcomes (a write whose connection fails after the provider may have acted)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Subscribe_CreateCustomerConnectionDrops_ReconcilesAndCompletes()
    {
        var ctx = await CreateContextAsync();

        // The create lands on the provider, but the connection drops before the response.
        ctx.Site.CreateCustomerInterceptor = request =>
        {
            var body = request.Content!.ReadAsStringAsync().Result;
            ctx.Site.Customer = new FakeCustomer
            {
                Id = 42,
                Reference = ExtractJsonString(body, "reference") ?? string.Empty,
                Email = ExtractJsonString(body, "email") ?? string.Empty,
            };
            throw new HttpRequestException("connection reset");
        };

        var result = await ctx.Service.SubscribeAsync(User, ProHandle, Guid.NewGuid(), CancellationToken.None);

        // Settled by the re-read by reference, then the flow completed.
        Assert.False(result.AlreadyExisted);
        Assert.Equal(1, ctx.Site.CreateCustomerPosts);
        Assert.Equal(1, ctx.Site.CreateSubscriptionPosts);

        var customerClaim = await ctx.Catalog.MaxioCustomerClaims.FindAsync(User);
        Assert.NotNull(customerClaim);
        Assert.Equal(42, customerClaim!.MaxioCustomerId);
    }

    [Fact]
    public async Task Subscribe_CreateSubscriptionConnectionDrops_ReconcilesViaFindSubscription()
    {
        var ctx = await CreateContextAsync();
        ctx.Site.Customer = new FakeCustomer { Id = 42, Reference = User };

        // The create lands on the provider, but the connection drops before the response.
        ctx.Site.CreateSubscriptionInterceptor = request =>
        {
            var body = request.Content!.ReadAsStringAsync().Result;
            ctx.Site.Subscriptions.Add(new FakeSubscription
            {
                Id = 501,
                Reference = ExtractJsonString(body, "reference") ?? string.Empty,
                ProductHandle = ExtractJsonString(body, "product_handle") ?? string.Empty,
                State = "active",
            });
            throw new HttpRequestException("connection reset");
        };

        var result = await ctx.Service.SubscribeAsync(User, ProHandle, Guid.NewGuid(), CancellationToken.None);

        Assert.True(result.AlreadyExisted); // settled by re-read, not by a fresh create
        Assert.Equal(1, ctx.Site.CreateSubscriptionPosts); // POST is not resent on transport failure
        Assert.Equal(501, result.Subscription.Id);

        var subscriptionClaim = await ctx.Catalog.MaxioSubscriptionClaims.FindAsync(User, ProHandle);
        Assert.NotNull(subscriptionClaim);
        Assert.Equal(501, subscriptionClaim!.MaxioSubscriptionId);
    }

    [Fact]
    public async Task Subscribe_CreateSubscriptionConnectionDropsAndLookupMisses_ReleasesClaimAndFails()
    {
        var ctx = await CreateContextAsync();
        ctx.Site.Customer = new FakeCustomer { Id = 42, Reference = User };

        // The create never landed: the re-read by reference 404s.
        ctx.Site.CreateSubscriptionInterceptor = _ => throw new HttpRequestException("connection reset");

        var ex = await Assert.ThrowsAsync<MaxioBillingException>(
            () => ctx.Service.SubscribeAsync(User, ProHandle, Guid.NewGuid(), CancellationToken.None));

        Assert.Equal(502, ex.StatusCode);

        // The claim was released so the caller can retry cleanly.
        Assert.Empty(await ctx.Catalog.MaxioSubscriptionClaims.ToListAsync());
    }

    [Fact]
    public async Task Subscribe_CreateSubscriptionRejected422_ReleasesClaimAndSurfaces422()
    {
        var ctx = await CreateContextAsync();
        ctx.Site.Customer = new FakeCustomer { Id = 42, Reference = User };

        ctx.Site.CreateSubscriptionInterceptor = _ => new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
        {
            Content = new StringContent("""{"errors":["Payment method required"]}""", System.Text.Encoding.UTF8, "application/json"),
        };

        var ex = await Assert.ThrowsAsync<MaxioBillingException>(
            () => ctx.Service.SubscribeAsync(User, ProHandle, Guid.NewGuid(), CancellationToken.None));

        Assert.Equal(422, ex.StatusCode);
        Assert.Equal(1, ctx.Site.CreateSubscriptionPosts);
        Assert.Empty(await ctx.Catalog.MaxioSubscriptionClaims.ToListAsync());
    }

    // ------------------------------------------------------------------
    // My subscriptions
    // ------------------------------------------------------------------

    [Fact]
    public async Task ListMySubscriptions_NoCustomer_ReturnsEmptyWithoutCreating()
    {
        var ctx = await CreateContextAsync();

        var subscriptions = await ctx.Service.ListMySubscriptionsAsync(User, Guid.NewGuid(), CancellationToken.None);

        Assert.Empty(subscriptions);
        Assert.Equal(0, ctx.Site.CreateCustomerPosts);
        Assert.Null(ctx.Site.Customer);
    }

    [Fact]
    public async Task ListMySubscriptions_CustomerWithSubscriptions_ReturnsThemMapped()
    {
        var ctx = await CreateContextAsync();
        ctx.Site.Customer = new FakeCustomer { Id = 42, Reference = User };
        ctx.Site.Subscriptions.Add(new FakeSubscription { Id = 501, Reference = "r1", ProductHandle = ProHandle, State = "active" });
        ctx.Site.Subscriptions.Add(new FakeSubscription { Id = 502, Reference = "r2", ProductHandle = "basic-plan", ProductName = "Basic Plan", State = "past_due", PriceInCents = 2900 });

        var subscriptions = await ctx.Service.ListMySubscriptionsAsync(User, Guid.NewGuid(), CancellationToken.None);

        Assert.Equal(2, subscriptions.Count);
        var pro = subscriptions.Single(s => s.PlanHandle == ProHandle);
        Assert.Equal(501, pro.Id);
        Assert.Equal("active", pro.State);
        Assert.Equal(29900, pro.PriceInCents);
        Assert.NotNull(pro.NextBillingDate);

        var basic = subscriptions.Single(s => s.PlanHandle == "basic-plan");
        Assert.Equal("past_due", basic.State);
        Assert.Equal(2900, basic.PriceInCents);
    }

    // ------------------------------------------------------------------

    private static string? ExtractJsonString(string json, string key)
    {
        var match = System.Text.RegularExpressions.Regex.Match(json, $"\"{key}\"\\s*:\\s*\"([^\"]*)\"");
        return match.Success ? match.Groups[1].Value : null;
    }
}