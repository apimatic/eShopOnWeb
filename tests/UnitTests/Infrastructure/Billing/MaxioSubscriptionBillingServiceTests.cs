using System.Net;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.eShopWeb.TestSupport;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioSubscriptionBillingServiceTests
{
    private static readonly Subscriber Shopper = new("shopper@example.com", "shopper@example.com");

    private readonly FakeMaxio _maxio = new();
    private readonly SubscriberLock _lock = new();
    private readonly MaxioSettings _settings = new() { ApiKey = "test-key", Subdomain = "test-site", ProductFamilyHandle = "test-family" };

    private MaxioSubscriptionBillingService CreateService(FakeMaxio? maxio = null, SubscriberLock? subscriberLock = null)
    {
        var http = new HttpClient(new MaxioRetryHandler { InnerHandler = maxio ?? _maxio });
        var client = new MaxioClient(http, Options.Create(_settings), NullLogger<MaxioClient>.Instance);
        return new MaxioSubscriptionBillingService(client, subscriberLock ?? _lock,
            new MemoryCache(new MemoryCacheOptions()), NullLogger<MaxioSubscriptionBillingService>.Instance);
    }

    [Fact]
    public async Task ListsUnarchivedPlansOfConfiguredFamilyByPrice()
    {
        _maxio.Plans.Add(new("retired", 100, Archived: true));

        var plans = await CreateService().ListPlansAsync();

        Assert.Equal(new[] { "basic", "pro" }, plans.Select(p => p.Handle));
        var request = Assert.Single(_maxio.Requests);
        Assert.Equal("https://test-site.chargify.com/product_families/handle:test-family/products.json?page=1&per_page=200", request.Uri.AbsoluteUri);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:x")), request.Authorization);
    }

    [Fact]
    public async Task BaseUrlOverrideIsUsedAsTheBaseAddress()
    {
        _settings.BaseUrl = "http://localhost:9999/mock/maxio";
        _settings.Subdomain = null;

        await CreateService().ListPlansAsync();

        Assert.StartsWith("http://localhost:9999/mock/maxio/product_families/", _maxio.Requests.Single().Uri.AbsoluteUri);
    }

    [Fact]
    public async Task SubscribingCreatesOneCustomerAndSubscriptionHoweverOftenRepeated()
    {
        var service = CreateService();

        var first = await service.SubscribeAsync(Shopper, "pro");
        var second = await service.SubscribeAsync(Shopper, "pro");

        Assert.True(first.Created);
        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Equal(29900, first.Subscription.PriceInCents);
        Assert.Equal("active", first.Subscription.State);
        Assert.NotNull(first.Subscription.NextBillingAt);
        Assert.Single(_maxio.Customers);
        Assert.Equal("remittance", Assert.Single(_maxio.Subscriptions).CollectionMethod);
    }

    [Fact]
    public async Task ConcurrentRequestsCreateOnlyOneSubscription()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => CreateService().SubscribeAsync(Shopper, "pro")));

        Assert.Single(results, r => r.Created);
        Assert.Single(_maxio.Customers);
        Assert.Single(_maxio.Subscriptions);
    }

    [Fact]
    public async Task SeparateInstancesAreStoppedByTheUniqueReferences()
    {
        // Two locks stand for two application instances, which cannot see each other's lock.
        var results = await Task.WhenAll(
            CreateService(subscriberLock: new SubscriberLock()).SubscribeAsync(Shopper, "pro"),
            CreateService(subscriberLock: new SubscriberLock()).SubscribeAsync(Shopper, "pro"));

        Assert.Equal(results[0].Subscription.Id, results[1].Subscription.Id);
        Assert.Single(_maxio.Customers);
        Assert.Single(_maxio.Subscriptions);
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    [InlineData("trial_ended")]
    public async Task AnEndedPlanCanBeSubscribedToAgain(string endedState)
    {
        var service = CreateService();
        await service.SubscribeAsync(Shopper, "pro");
        _maxio.Subscriptions[0].State = endedState;

        var again = await service.SubscribeAsync(Shopper, "pro");

        Assert.True(again.Created);
        Assert.Equal(new[] { "eshop:shopper@example.com:pro:1", "eshop:shopper@example.com:pro:2" },
            _maxio.Subscriptions.Select(s => s.Reference));
    }

    [Theory]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("suspended")]
    public async Task AStalledSubscriptionIsNotDuplicated(string state)
    {
        var service = CreateService();
        await service.SubscribeAsync(Shopper, "pro");
        _maxio.Subscriptions[0].State = state;

        var again = await service.SubscribeAsync(Shopper, "pro");

        Assert.False(again.Created);
        Assert.Equal(state, again.Subscription.State);
        Assert.Single(_maxio.Subscriptions);
    }

    [Fact]
    public async Task ASubscriptionWhoseResponseWasLostIsStillReported()
    {
        _maxio.LoseNextSubscriptionResponse = true;

        var result = await CreateService().SubscribeAsync(Shopper, "pro");

        Assert.Equal(Assert.Single(_maxio.Subscriptions).Id, result.Subscription.Id);
    }

    [Fact]
    public async Task LegacySitesAreBilledByInvoice()
    {
        var legacy = new FakeMaxio { RelationshipInvoicing = false };

        await CreateService(legacy).SubscribeAsync(Shopper, "pro");

        Assert.Equal("invoice", legacy.Subscriptions.Single().CollectionMethod);
    }

    [Fact]
    public async Task APlanNeedingACardReportsTheProvidersRefusal()
    {
        _maxio.Plans.Add(new("carded", 500, RequiresCard: true));

        var error = await Assert.ThrowsAsync<SubscriptionBillingException>(() => CreateService().SubscribeAsync(Shopper, "carded"));

        Assert.Equal(BillingFailure.Rejected, error.Failure);
        Assert.Contains("No payment method", error.Message);
    }

    [Fact]
    public async Task AnUnknownPlanCreatesNothing()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => CreateService().SubscribeAsync(Shopper, "nope"));

        Assert.Empty(_maxio.Customers);
    }

    [Fact]
    public async Task ReadsKeyedErrorObjects()
    {
        _maxio.Intercept = r => r.Method == HttpMethod.Post
            ? FakeMaxio.Reply(HttpStatusCode.UnprocessableEntity, new { errors = new { customer = "can't be blank" } })
            : null;

        var error = await Assert.ThrowsAsync<SubscriptionBillingException>(() => CreateService().SubscribeAsync(Shopper, "pro"));

        Assert.Equal(new[] { "can't be blank" }, error.Errors);
    }

    [Fact]
    public async Task ListingForAnUnknownCustomerIsEmptyAndCreatesNothing()
    {
        Assert.Empty(await CreateService().ListSubscriptionsAsync(Shopper));
        Assert.Empty(_maxio.Customers);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task ReadsAreRetried(HttpStatusCode status)
    {
        var failures = 2;
        _maxio.Intercept = _ => failures-- > 0 ? new HttpResponseMessage(status) : null;

        Assert.NotEmpty(await CreateService().ListPlansAsync());
        Assert.Equal(3, _maxio.Requests.Count);
    }

    [Fact]
    public async Task FailedWritesAreNotRepeated()
    {
        _maxio.Intercept = r => r.Method == HttpMethod.Post ? new HttpResponseMessage(HttpStatusCode.BadGateway) : null;

        var error = await Assert.ThrowsAsync<SubscriptionBillingException>(() => CreateService().SubscribeAsync(Shopper, "pro"));

        Assert.Equal(BillingFailure.Unavailable, error.Failure);
        Assert.Single(_maxio.Requests, r => r.Method == HttpMethod.Post);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, BillingFailure.Misconfigured)]
    [InlineData(HttpStatusCode.ServiceUnavailable, BillingFailure.Unavailable)]
    [InlineData(HttpStatusCode.BadRequest, BillingFailure.UnexpectedResponse)]
    public async Task ProviderFailuresAreClassified(HttpStatusCode status, BillingFailure expected)
    {
        _maxio.Intercept = _ => new HttpResponseMessage(status);

        var error = await Assert.ThrowsAsync<SubscriptionBillingException>(() => CreateService().ListPlansAsync());

        Assert.Equal(expected, error.Failure);
    }

    [Fact]
    public async Task AWrongProductFamilyIsAConfigurationError()
    {
        _settings.ProductFamilyHandle = "other";

        var error = await Assert.ThrowsAsync<SubscriptionBillingException>(() => CreateService().ListPlansAsync());

        Assert.Equal(BillingFailure.Misconfigured, error.Failure);
    }

    [Fact]
    public async Task MissingSettingsSendNothing()
    {
        _settings.ApiKey = null;

        var error = await Assert.ThrowsAsync<SubscriptionBillingException>(() => CreateService().ListPlansAsync());

        Assert.Equal(BillingFailure.Misconfigured, error.Failure);
        Assert.Empty(_maxio.Requests);
    }
}
