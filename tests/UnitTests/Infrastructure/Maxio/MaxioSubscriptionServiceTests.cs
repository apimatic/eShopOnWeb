using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

/// <summary>
/// Covers the rules that keep a shopper from ending up with two Maxio customers or two
/// subscriptions for the same plan.
/// </summary>
public class MaxioSubscriptionServiceTests
{
    private static readonly Subscriber Shopper = new()
    {
        Key = "shopper@microsoft.com",
        Email = "shopper@microsoft.com",
        FirstName = "shopper",
        LastName = "microsoft.com",
    };

    private readonly FakeMaxioClient _client = new();
    private readonly MaxioSubscriptionService _service;

    public MaxioSubscriptionServiceTests()
    {
        _client.Plans.Add(new MaxioPlan { Id = 1, Handle = "eshop-pro", Name = "Pro Plan", PriceInCents = 29900, IntervalUnit = "month" });
        _client.Plans.Add(new MaxioPlan { Id = 2, Handle = "basic-plan", Name = "Basic Plan", PriceInCents = 2900, IntervalUnit = "month" });

        _service = new MaxioSubscriptionService(
            _client,
            Options.Create(new MaxioOptions
            {
                ApiKey = "test-key",
                Subdomain = "test-site",
                ProductFamilyHandle = "eshop-subscribe",
            }),
            NullLogger<MaxioSubscriptionService>.Instance);
    }

    [Fact]
    public async Task GetPlans_ReturnsThePlansOfTheConfiguredFamily()
    {
        var plans = await _service.GetPlansAsync();

        Assert.Equal(new[] { "eshop-pro", "basic-plan" }, plans.Select(plan => plan.Handle));
    }

    [Fact]
    public async Task Subscribe_CreatesACustomerWhenTheShopperHasNone()
    {
        var subscription = await _service.SubscribeAsync(Shopper, "eshop-pro");

        Assert.Equal(1, _client.CreateCustomerCalls);
        Assert.Single(_client.Customers);
        Assert.Equal("eshop-cust-shopper-microsoft-com", _client.Customers.Keys.Single());
        Assert.Equal("eshop-pro", subscription.Product?.Handle);
        Assert.Equal("active", subscription.State);
    }

    [Fact]
    public async Task Subscribe_ReusesTheExistingCustomerOnASecondSubscription()
    {
        await _service.SubscribeAsync(Shopper, "eshop-pro");
        await _service.SubscribeAsync(Shopper, "basic-plan");

        Assert.Equal(1, _client.CreateCustomerCalls);
        Assert.Equal(2, _client.CreateSubscriptionCalls);
    }

    [Fact]
    public async Task Subscribe_ReturnsTheExistingSubscriptionInsteadOfCreatingAnother()
    {
        var first = await _service.SubscribeAsync(Shopper, "eshop-pro");
        var second = await _service.SubscribeAsync(Shopper, "eshop-pro");

        Assert.Equal(first.Id, second.Id);
        Assert.Equal(1, _client.CreateSubscriptionCalls);
    }

    [Fact]
    public async Task Subscribe_CreatesANewSubscriptionWhenThePreviousOneWasTerminated()
    {
        var first = await _service.SubscribeAsync(Shopper, "eshop-pro");
        _client.Subscriptions.Single().State = "canceled";

        var resubscribed = await _service.SubscribeAsync(Shopper, "eshop-pro");

        Assert.NotEqual(first.Id, resubscribed.Id);
        Assert.Equal("active", resubscribed.State);

        // The uniqueness token is derived from the shopper and the plan, so resubscribing to the
        // same plan inside Maxio's token-retention window is first rejected as a duplicate. The
        // service recovers by reading back, finding nothing live, and retrying with a fresh token.
        Assert.Equal(3, _client.CreateSubscriptionCalls);
        Assert.Single(_client.Subscriptions.Where(subscription => subscription.State == "active"));
    }

    [Fact]
    public async Task Subscribe_RecoversTheSubscriptionCreatedbyAConcurrentRequest()
    {
        // The shopper's first attempt landed but its response was lost, and this request cannot yet
        // see it. Maxio rejects the retry as a duplicate submission; the service must read the
        // subscription the first attempt created rather than failing or enrolling twice.
        await _service.SubscribeAsync(Shopper, "eshop-pro");
        var created = _client.Subscriptions.Single();

        _client.HideSubscriptionsOnNextList = true;
        _client.NextCreateSubscriptionFailure = new MaxioApiException(
            HttpStatusCode.Conflict, "POST", "/subscriptions.json", new[] { "DuplicatePrevention::DuplicateSubmissionError" });

        var recovered = await _service.SubscribeAsync(Shopper, "eshop-pro");

        Assert.Equal(created.Id, recovered.Id);
        Assert.Equal(2, _client.CreateSubscriptionCalls);
    }

    [Fact]
    public async Task Subscribe_RecoversWhenTheCustomerReferenceIsAlreadyTaken()
    {
        // Another request creates the customer between this one's lookup and its create, so Maxio
        // rejects the create because the reference is unique. The existing customer must be used.
        var existing = new MaxioCustomer { Id = 4242, Reference = "eshop-cust-shopper-microsoft-com", Email = Shopper.Email };
        _client.Customers[existing.Reference] = existing;

        _client.HideCustomerOnNextLookup = true;
        _client.NextCreateCustomerFailure = new MaxioApiException(
            HttpStatusCode.UnprocessableEntity, "POST", "/customers.json", new[] { "Reference has already been taken" });

        await _service.SubscribeAsync(Shopper, "eshop-pro");

        Assert.Equal(1, _client.CreateCustomerCalls);
        Assert.Single(_client.Customers);
        Assert.Equal(existing.Id, _client.Subscriptions.Single().Customer?.Id);
    }

    [Fact]
    public async Task Subscribe_ThrowsWhenThePlanIsNotInTheConfiguredFamily()
    {
        await Assert.ThrowsAsync<MaxioPlanNotFoundException>(() => _service.SubscribeAsync(Shopper, "does-not-exist"));

        Assert.Empty(_client.Customers);
        Assert.Empty(_client.Subscriptions);
    }

    [Fact]
    public async Task GetSubscriptions_ReturnsEmptyWhenTheShopperHasNoCustomer()
    {
        var subscriptions = await _service.GetSubscriptionsAsync(Shopper);

        Assert.Empty(subscriptions);
        Assert.Equal(0, _client.CreateCustomerCalls);
    }

    [Fact]
    public async Task GetSubscriptions_ReturnsTheShoppersSubscriptions()
    {
        await _service.SubscribeAsync(Shopper, "eshop-pro");
        await _service.SubscribeAsync(Shopper, "basic-plan");

        var subscriptions = await _service.GetSubscriptionsAsync(Shopper);

        Assert.Equal(2, subscriptions.Count);
        Assert.All(subscriptions, subscription => Assert.Equal(Shopper.Email, subscription.Customer?.Email));
    }

    [Fact]
    public async Task Subscribe_DoesNotTouchMaxioWhenItIsNotConfigured()
    {
        var unconfigured = new MaxioSubscriptionService(
            _client,
            Options.Create(new MaxioOptions()),
            NullLogger<MaxioSubscriptionService>.Instance);

        await Assert.ThrowsAsync<MaxioNotConfiguredException>(() => unconfigured.GetPlansAsync());
        await Assert.ThrowsAsync<MaxioNotConfiguredException>(() => unconfigured.SubscribeAsync(Shopper, "eshop-pro"));
        await Assert.ThrowsAsync<MaxioNotConfiguredException>(() => unconfigured.GetSubscriptionsAsync(Shopper));
    }

    [Fact]
    public void Options_DeriveTheApiHostFromTheSubdomainAndHonourTheBaseUrlOverride()
    {
        var derived = new MaxioOptions { ApiKey = "k", Subdomain = "cp-exp-1" };
        Assert.Equal("https://cp-exp-1.chargify.com/", derived.ResolveBaseUri().ToString());

        var overridden = new MaxioOptions { ApiKey = "k", Subdomain = "cp-exp-1", BaseUrl = "https://billing.example.com/api" };
        Assert.Equal("https://billing.example.com/api", overridden.ResolveBaseUri().ToString());
    }

    [Fact]
    public void Options_ReferenceAProductFamilyByHandleNotByNumericId()
    {
        var options = new MaxioOptions { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "eshop-subscribe" };

        Assert.Equal("handle:eshop-subscribe", options.ProductFamilyReference);
    }

    [Fact]
    public void Options_AreUnconfiguredWithoutACredential()
    {
        Assert.False(new MaxioOptions().IsConfigured);
        Assert.False(new MaxioOptions { ApiKey = "k" }.IsConfigured);
        Assert.True(new MaxioOptions { ApiKey = "k", Subdomain = "s" }.IsConfigured);
        Assert.True(new MaxioOptions { ApiKey = "k", BaseUrl = "https://x.example" }.IsConfigured);
    }
}