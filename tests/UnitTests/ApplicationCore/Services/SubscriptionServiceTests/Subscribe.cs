using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe
{
    private readonly Subscriber _shopper = new("shopper@example.com", "shopper@example.com");
    private readonly FakeBillingGateway _gateway = new();
    private readonly SubscriptionTimings _timings = new()
    {
        DuplicateWait = TimeSpan.FromSeconds(5),
        PollInterval = TimeSpan.FromMilliseconds(5)
    };
    private IBillingClaimStore _claims = NewClaimStore();

    private static IBillingClaimStore NewClaimStore()
    {
        var database = Guid.NewGuid().ToString();
        var services = new ServiceCollection()
            .AddDbContext<CatalogContext>(o => o.UseInMemoryDatabase(database))
            .BuildServiceProvider();
        return new BillingClaimStore(services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System,
            NullLogger<BillingClaimStore>.Instance);
    }

    private SubscriptionService Service(SubscriptionTimings? timings = null) =>
        new(_gateway, _claims, timings ?? _timings, TimeProvider.System, Substitute.For<IAppLogger<SubscriptionService>>());

    private string Reference(string plan, int number) => $"{SubscriptionService.CustomerReference(_shopper)}-{plan}-{number}";

    private Task<BillingClaim?> ClaimAsync(string plan) => _claims.FindAsync($"subscription:{Reference(plan, 1)}", default);

    [Fact]
    public async Task CreatesCustomerAndSubscription()
    {
        var result = await Service().SubscribeAsync(_shopper, "pro");

        Assert.True(result.Created);
        Assert.Equal("pro", result.Subscription.PlanHandle);
        Assert.Single(_gateway.Customers);
        Assert.Equal(BillingClaimState.Completed, (await ClaimAsync("pro"))!.State);
    }

    [Fact]
    public async Task CreatesOnlyOneOfEachForConcurrentRequests()
    {
        _gateway.CreateDelay = TimeSpan.FromMilliseconds(50);

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Service().SubscribeAsync(_shopper, "pro")));

        Assert.Single(_gateway.Customers);
        Assert.Single(_gateway.Subscriptions);
        Assert.Single(results, r => r.Created);
        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
    }

    [Fact]
    public async Task ReturnsExistingSubscriptionAfterLocalDataIsLost()
    {
        var first = await Service().SubscribeAsync(_shopper, "pro");
        _claims = NewClaimStore();

        var second = await Service().SubscribeAsync(_shopper, "pro");

        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Single(_gateway.Subscriptions);
    }

    [Fact]
    public async Task TreatsUserNameAsCaseInsensitive()
    {
        await Service().SubscribeAsync(_shopper, "pro");

        var result = await Service().SubscribeAsync(_shopper with { UserName = "Shopper@Example.com" }, "pro");

        Assert.False(result.Created);
        Assert.Single(_gateway.Customers);
    }

    [Fact]
    public async Task AllowsDifferentPlansForOneCustomer()
    {
        await Service().SubscribeAsync(_shopper, "pro");
        var result = await Service().SubscribeAsync(_shopper, "basic");

        Assert.True(result.Created);
        Assert.Single(_gateway.Customers);
        Assert.Equal(2, _gateway.Subscriptions.Count);
    }

    [Fact]
    public async Task CreatesNewSubscriptionWhenPreviousOneEnded()
    {
        _gateway.Subscriptions.Enqueue(FakeBillingGateway.Subscription(1, "pro", Reference("pro", 1), ended: true));

        var result = await Service().SubscribeAsync(_shopper, "pro");

        Assert.True(result.Created);
        Assert.Equal(Reference("pro", 2), result.Subscription.Reference);
    }

    [Theory]
    [InlineData(null, BillingErrorKind.InvalidRequest)]
    [InlineData(" ", BillingErrorKind.InvalidRequest)]
    [InlineData("not-offered", BillingErrorKind.PlanNotFound)]
    [InlineData("card-only", BillingErrorKind.PaymentMethodRequired)]
    public async Task RefusesUnsuitablePlanWithoutWriting(string? planHandle, BillingErrorKind expected)
    {
        var exception = await Assert.ThrowsAsync<BillingException>(() => Service().SubscribeAsync(_shopper, planHandle));

        Assert.Equal(expected, exception.Kind);
        Assert.Empty(_gateway.Customers);
        Assert.Equal(0, _gateway.CreateSubscriptionCalls);
    }

    [Fact]
    public async Task DoesNotDenyPlanWhenPlanListIsTruncated()
    {
        _gateway.PlansTruncated = true;

        var exception = await Assert.ThrowsAsync<BillingException>(() => Service().SubscribeAsync(_shopper, "not-listed"));

        Assert.Equal(BillingErrorKind.Unavailable, exception.Kind);
    }

    [Fact]
    public async Task ReturnsSubscriptionThatLandedDespiteLostConnection()
    {
        _gateway.ApplyBeforeFailing = true;
        _gateway.CustomerFailure = FakeBillingGateway.Failure(BillingErrorKind.OutcomeUnknown);
        _gateway.SubscriptionFailure = FakeBillingGateway.Failure(BillingErrorKind.OutcomeUnknown);

        var result = await Service().SubscribeAsync(_shopper, "pro");

        Assert.True(result.Created);
        Assert.Single(_gateway.Customers);
        Assert.Single(_gateway.Subscriptions);
        Assert.Equal(1, _gateway.CreateSubscriptionCalls);
        Assert.Equal(BillingClaimState.Completed, (await ClaimAsync("pro"))!.State);
    }

    [Fact]
    public async Task KeepsClaimWhenOutcomeStaysUnknownUntilItExpires()
    {
        _gateway.SubscriptionFailure = FakeBillingGateway.Failure(BillingErrorKind.OutcomeUnknown);

        var exception = await Assert.ThrowsAsync<BillingException>(() => Service().SubscribeAsync(_shopper, "pro"));
        Assert.Equal(BillingErrorKind.OutcomeUnknown, exception.Kind);
        Assert.Equal(BillingClaimState.Unknown, (await ClaimAsync("pro"))!.State);

        var impatient = _timings with { DuplicateWait = TimeSpan.Zero };
        await Assert.ThrowsAsync<DuplicateException>(() => Service(impatient).SubscribeAsync(_shopper, "pro"));
        Assert.Equal(1, _gateway.CreateSubscriptionCalls);

        var result = await Service(_timings with { ClaimExpiry = TimeSpan.Zero }).SubscribeAsync(_shopper, "pro");
        Assert.True(result.Created);
        Assert.Equal(2, _gateway.CreateSubscriptionCalls);
        Assert.Single(_gateway.Subscriptions);
    }

    [Fact]
    public async Task SettlesUnknownClaimWhenSubscriptionAppearsLater()
    {
        _gateway.ApplyBeforeFailing = true;
        _gateway.SubscriptionFailure = FakeBillingGateway.Failure(BillingErrorKind.OutcomeUnknown);
        _gateway.FindFailure = FakeBillingGateway.Failure(BillingErrorKind.Unavailable);
        await Assert.ThrowsAsync<BillingException>(() => Service().SubscribeAsync(_shopper, "pro"));
        _gateway.FindFailure = null;

        var result = await Service().SubscribeAsync(_shopper, "pro");

        Assert.False(result.Created);
        Assert.Equal(1, _gateway.CreateSubscriptionCalls);
        Assert.Equal(BillingClaimState.Completed, (await ClaimAsync("pro"))!.State);
    }

    [Fact]
    public async Task DoesNotTakeOverExpiredClaimWhenProviderCannotBeAsked()
    {
        _gateway.SubscriptionFailure = FakeBillingGateway.Failure(BillingErrorKind.OutcomeUnknown);
        await Assert.ThrowsAsync<BillingException>(() => Service().SubscribeAsync(_shopper, "pro"));
        _gateway.FindFailure = FakeBillingGateway.Failure(BillingErrorKind.Unavailable);

        await Assert.ThrowsAsync<BillingException>(
            () => Service(_timings with { ClaimExpiry = TimeSpan.Zero }).SubscribeAsync(_shopper, "pro"));

        Assert.Equal(1, _gateway.CreateSubscriptionCalls);
    }

    [Fact]
    public async Task ReleasesClaimWhenProviderRefuses()
    {
        _gateway.SubscriptionFailure = FakeBillingGateway.Failure(BillingErrorKind.Rejected);

        var exception = await Assert.ThrowsAsync<BillingException>(() => Service().SubscribeAsync(_shopper, "pro"));
        Assert.Equal(BillingErrorKind.Rejected, exception.Kind);
        Assert.Null(await ClaimAsync("pro"));

        Assert.True((await Service().SubscribeAsync(_shopper, "pro")).Created);
    }

    [Fact]
    public async Task WaitsForSubscriptionStillBeingCreated()
    {
        // The provider lists it already, but the request creating it has not finished.
        var reference = Reference("pro", 1);
        var halfDone = FakeBillingGateway.Subscription(7, "pro", reference) with { State = "pending" };
        _gateway.Subscriptions.Enqueue(halfDone);
        var claim = await _claims.TryClaimAsync($"subscription:{reference}");

        var duplicate = Service().SubscribeAsync(_shopper, "pro");
        await Task.Delay(50);
        Assert.False(duplicate.IsCompleted);

        _gateway.Subscriptions.Clear();
        _gateway.Subscriptions.Enqueue(halfDone with { State = "active" });
        await _claims.CompleteAsync(claim!, "7");

        Assert.Equal("active", (await duplicate).Subscription.State);
    }

    [Fact]
    public async Task OnlyOneOfCompetingTakeoversSucceeds()
    {
        await _claims.TryClaimAsync("key");
        var first = await _claims.FindAsync("key", default);
        var second = await _claims.FindAsync("key", default);

        Assert.NotNull(await _claims.TryTakeOverAsync(first!));
        Assert.Null(await _claims.TryTakeOverAsync(second!));
    }

    [Fact]
    public async Task ListsNothingForUnknownCustomer()
    {
        Assert.Empty(await Service().GetSubscriptionsAsync(_shopper));
        Assert.Empty(_gateway.Customers);
    }
}
