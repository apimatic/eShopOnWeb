using System.Net;
using System.Text;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services;

public class SubscriptionServiceTests
{
    private static readonly SubscriberIdentity User = new("user-1", "demo", "demo@example.com");

    private const string PlanJson = """{"product":{"id":1,"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month"}}""";
    private const string SubJson = """{"subscription":{"id":77,"state":"active","product_price_in_cents":29900,"next_assessment_at":"2027-01-01T00:00:00Z","current_period_ends_at":"2027-01-01T00:00:00Z","reference":"eshop:user-1:eshop-pro","product":{"id":1,"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900}}}""";
    private const string CustomerJson = """{"customer":{"id":10,"reference":"user-1"}}""";

    /// <summary>Scriptable Maxio stand-in. Each route has a responder that may throw to fail the connection.</summary>
    private sealed class FakeMaxio : HttpMessageHandler
    {
        public Func<HttpResponseMessage> Plans = () => Json(HttpStatusCode.OK, "[" + PlanJson + "]");
        public Func<HttpResponseMessage> CustomerLookup = () => Json(HttpStatusCode.NotFound, "{}");
        public Func<HttpResponseMessage> CustomerCreate = () => Json(HttpStatusCode.Created, CustomerJson);
        public Func<HttpResponseMessage> SubscriptionFind = () => Json(HttpStatusCode.NotFound, "");
        public Func<HttpResponseMessage> SubscriptionCreate = () => Json(HttpStatusCode.Created, SubJson);
        public Func<HttpResponseMessage> SubscriptionRead = () => Json(HttpStatusCode.OK, SubJson);

        private int _customerPosts, _subscriptionPosts, _planGets;
        public int CustomerPosts => _customerPosts;
        public int SubscriptionPosts => _subscriptionPosts;
        public int PlanGets => _planGets;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var post = request.Method == HttpMethod.Post;
            Func<HttpResponseMessage> responder;
            if (path.EndsWith("/products.json")) { Interlocked.Increment(ref _planGets); responder = Plans; }
            else if (path.EndsWith("/customers/lookup.json")) responder = CustomerLookup;
            else if (path.EndsWith("/customers.json") && post) { Interlocked.Increment(ref _customerPosts); responder = CustomerCreate; }
            else if (path.EndsWith("/subscriptions/lookup.json")) responder = SubscriptionFind;
            else if (path.EndsWith("/subscriptions.json") && post) { Interlocked.Increment(ref _subscriptionPosts); responder = SubscriptionCreate; }
            else if (path.Contains("/subscriptions/")) responder = SubscriptionRead;
            else throw new InvalidOperationException("Unexpected call " + request.Method + " " + path);

            var response = responder();
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Fail() => throw new HttpRequestException("connection reset");

    private static SubscriptionService NewService(FakeMaxio maxio, string dbName, MaxioSettings? settings = null)
    {
        var client = new MaxioAdvancedBillingClient(
            new HttpClient(maxio) { Timeout = Timeout.InfiniteTimeSpan },
            new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
                Retry = MaxioAdvancedBilling.Core.Configuration.RetryOptions.Disabled(),
            });
        var db = new CatalogContext(new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(dbName).Options);
        settings ??= new MaxioSettings { ProductFamilyHandle = "fam", StaleClaimSeconds = 3600 };
        return new SubscriptionService(client, db, Options.Create(settings), NullLogger<SubscriptionService>.Instance);
    }

    private static CatalogContext Db(string name) =>
        new(new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(name).Options);

    [Fact]
    public async Task Subscribe_creates_customer_and_subscription_once_and_records_the_claim()
    {
        var maxio = new FakeMaxio();
        var db = nameof(Subscribe_creates_customer_and_subscription_once_and_records_the_claim);
        var result = await NewService(maxio, db).SubscribeAsync(User, "eshop-pro");

        Assert.False(result.AlreadySubscribed);
        Assert.Equal(77, result.Subscription.SubscriptionId);
        Assert.Equal("active", result.Subscription.State);
        Assert.Equal(299m, result.Subscription.Price);
        Assert.NotNull(result.Subscription.NextBillingDate);
        Assert.Equal(1, maxio.CustomerPosts);
        Assert.Equal(1, maxio.SubscriptionPosts);

        var claim = await Db(db).SubscriptionClaims.SingleAsync();
        Assert.Equal(ClaimStatus.Completed, claim.Status);
        Assert.Equal(77, claim.MaxioSubscriptionId);
    }

    [Fact]
    public async Task Concurrent_double_submit_reaches_maxio_once()
    {
        var maxio = new FakeMaxio();
        // Slow the create so the second request meets the first one's Pending claim.
        maxio.SubscriptionCreate = () => { Thread.Sleep(300); return Json(HttpStatusCode.Created, SubJson); };
        // After the claim exists, lookups by reference find the subscription.
        maxio.SubscriptionFind = () => Json(HttpStatusCode.OK, SubJson);
        maxio.CustomerLookup = () => Json(HttpStatusCode.OK, CustomerJson);
        var db = nameof(Concurrent_double_submit_reaches_maxio_once);

        var results = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => Task.Run(() => NewService(maxio, db).SubscribeAsync(User, "eshop-pro"))));

        Assert.Equal(1, maxio.SubscriptionPosts);
        Assert.Equal(1, results.Count(r => !r.AlreadySubscribed));
        Assert.All(results, r => Assert.Equal(77, r.Subscription.SubscriptionId));
        Assert.Equal(1, await Db(db).SubscriptionClaims.CountAsync());
    }

    [Fact]
    public async Task Replay_returns_the_existing_subscription_without_a_second_create()
    {
        var maxio = new FakeMaxio();
        var db = nameof(Replay_returns_the_existing_subscription_without_a_second_create);
        await NewService(maxio, db).SubscribeAsync(User, "eshop-pro");
        var again = await NewService(maxio, db).SubscribeAsync(User, "eshop-pro");

        Assert.True(again.AlreadySubscribed);
        Assert.Equal(1, maxio.SubscriptionPosts);
        Assert.Equal(1, maxio.CustomerPosts);
    }

    [Fact]
    public async Task A_plan_that_is_not_in_the_listing_is_refused_before_any_write()
    {
        var maxio = new FakeMaxio();
        var db = nameof(A_plan_that_is_not_in_the_listing_is_refused_before_any_write);
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(
            () => NewService(maxio, db).SubscribeAsync(User, "some-other-product"));

        Assert.Equal(0, maxio.CustomerPosts);
        Assert.Equal(0, maxio.SubscriptionPosts);
        Assert.Empty(await Db(db).SubscriptionClaims.ToListAsync());
    }

    [Fact]
    public async Task Plan_listing_cut_short_by_the_page_cap_is_reported_incomplete()
    {
        var maxio = new FakeMaxio();
        var full = "[" + string.Join(",", Enumerable.Repeat(PlanJson, 200)) + "]";
        maxio.Plans = () => Json(HttpStatusCode.OK, full);
        var svc = NewService(maxio, nameof(Plan_listing_cut_short_by_the_page_cap_is_reported_incomplete),
            new MaxioSettings { ProductFamilyHandle = "fam", MaxPlanPages = 2 });

        var listing = await svc.ListPlansAsync();

        Assert.False(listing.IsComplete);
        Assert.Equal(2, maxio.PlanGets);

        // An unknown handle against an incomplete listing is "catalog incomplete", not "no such plan".
        await Assert.ThrowsAsync<SubscriptionCatalogIncompleteException>(() => svc.SubscribeAsync(User, "absent"));
    }

    [Fact]
    public async Task Lost_subscription_response_is_settled_by_reference_not_reported_as_failure()
    {
        var maxio = new FakeMaxio();
        maxio.SubscriptionCreate = Fail;                                   // connection dies after the write
        maxio.SubscriptionFind = () => Json(HttpStatusCode.OK, SubJson);   // ...but Maxio did create it
        var db = nameof(Lost_subscription_response_is_settled_by_reference_not_reported_as_failure);

        var result = await NewService(maxio, db).SubscribeAsync(User, "eshop-pro");

        Assert.Equal(77, result.Subscription.SubscriptionId);
        Assert.Equal(1, maxio.SubscriptionPosts);
        Assert.Equal(ClaimStatus.Completed, (await Db(db).SubscriptionClaims.SingleAsync()).Status);
    }

    [Fact]
    public async Task Lost_subscription_response_with_nothing_at_maxio_releases_the_claim_for_a_retry()
    {
        var maxio = new FakeMaxio();
        maxio.SubscriptionCreate = Fail;
        var db = nameof(Lost_subscription_response_with_nothing_at_maxio_releases_the_claim_for_a_retry);

        await Assert.ThrowsAsync<BillingProviderUnavailableException>(() => NewService(maxio, db).SubscribeAsync(User, "eshop-pro"));

        Assert.Empty(await Db(db).SubscriptionClaims.ToListAsync());
    }

    [Fact]
    public async Task Inconclusive_reread_keeps_the_claim_pending_and_reports_unknown_outcome()
    {
        var maxio = new FakeMaxio();
        maxio.SubscriptionCreate = Fail;
        maxio.SubscriptionFind = Fail;
        var db = nameof(Inconclusive_reread_keeps_the_claim_pending_and_reports_unknown_outcome);

        await Assert.ThrowsAsync<SubscriptionOutcomeUnknownException>(() => NewService(maxio, db).SubscribeAsync(User, "eshop-pro"));

        var claim = await Db(db).SubscriptionClaims.SingleAsync();
        Assert.Equal(ClaimStatus.Pending, claim.Status);

        // A second submit is held off, not sent to Maxio again.
        maxio.SubscriptionFind = Fail;
        await Assert.ThrowsAsync<BillingProviderUnavailableException>(() => NewService(maxio, db).SubscribeAsync(User, "eshop-pro"));
        Assert.Equal(1, maxio.SubscriptionPosts);
    }

    [Fact]
    public async Task Lost_customer_response_is_settled_by_reference()
    {
        var maxio = new FakeMaxio();
        var lookups = 0;
        maxio.CustomerCreate = Fail;
        // First lookup (before create): not found. Second (settle): found.
        maxio.CustomerLookup = () => ++lookups == 1 ? Json(HttpStatusCode.NotFound, "{}") : Json(HttpStatusCode.OK, CustomerJson);
        var db = nameof(Lost_customer_response_is_settled_by_reference);

        var result = await NewService(maxio, db).SubscribeAsync(User, "eshop-pro");

        Assert.Equal(1, maxio.CustomerPosts);
        Assert.Equal(1, maxio.SubscriptionPosts);
        var link = await Db(db).MaxioCustomerLinks.SingleAsync();
        Assert.Equal(ClaimStatus.Completed, link.Status);
        Assert.Equal(10, link.MaxioCustomerId);
        Assert.Equal(77, result.Subscription.SubscriptionId);
    }

    [Fact]
    public async Task Maxio_refusal_releases_the_claim_and_surfaces_the_reason()
    {
        var maxio = new FakeMaxio();
        maxio.SubscriptionCreate = () => Json(HttpStatusCode.UnprocessableEntity, """{"errors":["No payment method was on file."]}""");
        var db = nameof(Maxio_refusal_releases_the_claim_and_surfaces_the_reason);

        var ex = await Assert.ThrowsAsync<SubscriptionRejectedException>(() => NewService(maxio, db).SubscribeAsync(User, "eshop-pro"));

        Assert.Contains("No payment method", ex.Message);
        Assert.Empty(await Db(db).SubscriptionClaims.ToListAsync());
    }

    [Fact]
    public async Task My_subscriptions_reads_state_from_maxio()
    {
        var maxio = new FakeMaxio();
        var db = nameof(My_subscriptions_reads_state_from_maxio);
        await NewService(maxio, db).SubscribeAsync(User, "eshop-pro");

        var mine = await NewService(maxio, db).ListSubscriptionsAsync(User);
        var other = await NewService(maxio, db).ListSubscriptionsAsync(new SubscriberIdentity("user-2", "x", "x@example.com"));

        Assert.Single(mine);
        Assert.Equal("eshop-pro", mine[0].PlanHandle);
        Assert.Empty(other);
    }

    [Fact]
    public void Settings_validation_requires_every_credential_and_a_sane_base_url()
    {
        var v = new MaxioSettingsValidator();
        Assert.True(v.Validate(null, new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f" }).Succeeded);
        Assert.True(v.Validate(null, new MaxioSettings { ApiKey = " ", Subdomain = "s", ProductFamilyHandle = "f" }).Failed);
        Assert.True(v.Validate(null, new MaxioSettings { ApiKey = "k", Subdomain = null, ProductFamilyHandle = "f" }).Failed);
        Assert.True(v.Validate(null, new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "" }).Failed);
        Assert.True(v.Validate(null, new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f", BaseUrl = "not a url" }).Failed);
    }
}
