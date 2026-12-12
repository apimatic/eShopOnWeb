using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.Infrastructure.Data;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Billing;

public class SubscriptionServiceTests
{
    private const string User = "DemoUser@Microsoft.com";
    private const string UserKey = "demouser@microsoft.com";
    private const string Email = "demouser@microsoft.com";

    private readonly InMemoryDatabaseRoot _root = new();
    private readonly string _dbName = "Subscriptions-" + Guid.NewGuid();
    private readonly ISubscriptionBillingGateway _gateway = Substitute.For<ISubscriptionBillingGateway>();
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero));
    private readonly SubscriptionServiceOptions _options = new();

    public SubscriptionServiceTests()
    {
        _gateway.ListPlansAsync(Arg.Any<CancellationToken>()).Returns(new SubscriptionPlanCatalog(new[]
        {
            new SubscriptionPlan("eshop-pro", "Pro Plan", null, 29900, 1, "month", false),
            new SubscriptionPlan("basic-plan", "Basic Plan", null, 2900, 1, "month", false),
        }, IsPartial: false));
        _gateway.EnsureCustomerAsync(Arg.Any<BillingCustomerProfile>(), Arg.Any<CancellationToken>()).Returns(42);
        _gateway.ListCustomerSubscriptionsAsync(42, Arg.Any<CancellationToken>()).Returns(Array.Empty<BillingSubscription>());
    }

    private CatalogContext NewContext() =>
        new(new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(_dbName, _root).Options);

    /// <summary>A service over its own DbContext — like one HTTP request scope.</summary>
    private SubscriptionService NewService(out CatalogContext context)
    {
        context = NewContext();
        return new SubscriptionService(_gateway, new SubscriptionEnrollmentStore(context),
            Substitute.For<IAppLogger<SubscriptionService>>(), _clock, _options);
    }

    private SubscriptionEnrollment? StoredEnrollment()
    {
        using var context = NewContext();
        return context.SubscriptionEnrollments.AsNoTracking().SingleOrDefault(e => e.UserKey == UserKey);
    }

    private static BillingSubscription Subscription(int id, string reference, string plan = "eshop-pro", string state = "active") =>
        new(id, reference, plan, "Pro Plan", 29900, "USD", 1, "month", state,
            new DateTimeOffset(2027, 1, 12, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 12, 0, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task Subscribe_EnsuresCustomer_CreatesSubscription_AndRecordsActiveClaim()
    {
        _gateway.CreateSubscriptionAsync(42, "eshop-pro", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Subscription(900, call.ArgAt<string>(2)));

        var result = await NewService(out _).SubscribeAsync(User, Email, "eshop-pro", CancellationToken.None);

        Assert.Equal(SubscribeOutcome.Created, result.Outcome);
        Assert.Equal(900, result.Subscription!.Id);
        await _gateway.Received(1).EnsureCustomerAsync(
            Arg.Is<BillingCustomerProfile>(p => p.Reference == UserKey && p.Email == Email), Arg.Any<CancellationToken>());
        var stored = StoredEnrollment()!;
        Assert.Equal(SubscriptionEnrollmentStatus.Active, stored.Status);
        Assert.Equal(900, stored.BillingSubscriptionId);
        Assert.Equal(42, stored.BillingCustomerId);
        Assert.StartsWith("eshop-sub-", stored.SubscriptionReference);
    }

    [Fact]
    public async Task ConcurrentDoubleSubscribe_ReachesTheProviderOnce()
    {
        var createStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCreate = new TaskCompletionSource<BillingSubscription>(TaskCreationOptions.RunContinuationsAsynchronously);
        _gateway.CreateSubscriptionAsync(42, "eshop-pro", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => { createStarted.TrySetResult(); return releaseCreate.Task; });

        var first = NewService(out _).SubscribeAsync(User, Email, "eshop-pro", CancellationToken.None);
        await createStarted.Task;
        var second = await NewService(out _).SubscribeAsync(User, Email, "eshop-pro", CancellationToken.None);
        releaseCreate.SetResult(Subscription(901, "ref"));
        var firstResult = await first;

        Assert.Equal(SubscribeOutcome.Created, firstResult.Outcome);
        Assert.Equal(SubscribeOutcome.Pending, second.Outcome);
        await _gateway.Received(1).CreateSubscriptionAsync(Arg.Any<int>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _gateway.Received(1).EnsureCustomerAsync(Arg.Any<BillingCustomerProfile>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RepeatSubscribe_SamePlan_ReturnsExisting_WithoutAnotherWrite()
    {
        _gateway.CreateSubscriptionAsync(42, "eshop-pro", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Subscription(902, call.ArgAt<string>(2)));
        _gateway.ReadSubscriptionAsync(902, Arg.Any<CancellationToken>()).Returns(Subscription(902, "ref"));
        await NewService(out _).SubscribeAsync(User, Email, "eshop-pro", CancellationToken.None);

        var again = await NewService(out _).SubscribeAsync(User, Email, "eshop-pro", CancellationToken.None);

        Assert.Equal(SubscribeOutcome.AlreadySubscribed, again.Outcome);
        Assert.Equal(902, again.Subscription!.Id);
        await _gateway.Received(1).CreateSubscriptionAsync(Arg.Any<int>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Subscribe_DifferentPlan_WhileActive_IsConflict()
    {
        _gateway.CreateSubscriptionAsync(42, "eshop-pro", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Subscription(903, call.ArgAt<string>(2)));
        await NewService(out _).SubscribeAsync(User, Email, "eshop-pro", CancellationToken.None);

        await Assert.ThrowsAsync<DuplicateException>(
            () => NewService(out _).SubscribeAsync(User, Email, "basic-plan", CancellationToken.None));
    }

    [Fact]
    public async Task Subscribe_UnknownPlan_IsRejectedBeforeAnyClaimOrWrite()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(
            () => NewService(out _).SubscribeAsync(User, Email, "EShop-Pro", CancellationToken.None)); // handles are case-exact

        Assert.Null(StoredEnrollment());
        await _gateway.DidNotReceiveWithAnyArgs().EnsureCustomerAsync(default!, default);
    }

    [Fact]
    public async Task Subscribe_PlanMissingFromPartialCatalog_CannotBeConfirmed()
    {
        _gateway.ListPlansAsync(Arg.Any<CancellationToken>())
            .Returns(new SubscriptionPlanCatalog(Array.Empty<SubscriptionPlan>(), IsPartial: true));

        var ex = await Assert.ThrowsAsync<BillingProviderException>(
            () => NewService(out _).SubscribeAsync(User, Email, "eshop-pro", CancellationToken.None));

        Assert.Equal(BillingFailureKind.Unavailable, ex.Kind);
        Assert.Null(StoredEnrollment());
    }

    [Fact]
    public async Task ProviderRejection_ReleasesTheClaim_SoTheShopperCanRetry()
    {
        _gateway.CreateSubscriptionAsync(42, "eshop-pro", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new BillingProviderException(BillingFailureKind.Rejected, "rejected", 422));

        await Assert.ThrowsAsync<BillingProviderException>(
            () => NewService(out _).SubscribeAsync(User, Email, "eshop-pro", CancellationToken.None));

        Assert.Null(StoredEnrollment());
    }

    [Fact]
    public async Task UnknownOutcome_KeepsTheClaim_AndIsSettledOnTheNextRead()
    {
        string? sentReference = null;
        _gateway.CreateSubscriptionAsync(42, "eshop-pro", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<BillingSubscription>>(call =>
            {
                sentReference = call.ArgAt<string>(2);
                throw new BillingOutcomeUnknownException("timeout");
            });

        var result = await NewService(out _).SubscribeAsync(User, Email, "eshop-pro", CancellationToken.None);

        Assert.Equal(SubscribeOutcome.Pending, result.Outcome);
        Assert.Equal(SubscriptionEnrollmentStatus.Unknown, StoredEnrollment()!.Status);

        // The create had in fact landed: the next read settles it by the reference that was sent.
        var landed = Subscription(904, sentReference!);
        _gateway.FindSubscriptionByReferenceAsync(sentReference!, Arg.Any<CancellationToken>()).Returns(landed);
        _gateway.ListCustomerSubscriptionsAsync(42, Arg.Any<CancellationToken>()).Returns(new[] { landed });

        var mine = await NewService(out _).GetMySubscriptionsAsync(User, CancellationToken.None);

        Assert.False(mine.HasPendingEnrollment);
        Assert.Equal(904, Assert.Single(mine.Subscriptions).Id);
        Assert.Equal(SubscriptionEnrollmentStatus.Active, StoredEnrollment()!.Status);
        Assert.Equal(904, StoredEnrollment()!.BillingSubscriptionId);
    }

    [Fact]
    public async Task UnknownOutcome_NotFoundAfterTheLease_IsReleased_AndANewSubscribeProceeds()
    {
        _gateway.CreateSubscriptionAsync(42, "eshop-pro", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new BillingOutcomeUnknownException("timeout"));
        await NewService(out _).SubscribeAsync(User, Email, "eshop-pro", CancellationToken.None);
        _gateway.FindSubscriptionByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((BillingSubscription?)null);

        // Within the lease, "not found" is not conclusive: still pending, claim kept, no second create.
        var early = await NewService(out _).SubscribeAsync(User, Email, "eshop-pro", CancellationToken.None);
        Assert.Equal(SubscribeOutcome.Pending, early.Outcome);
        await _gateway.Received(1).CreateSubscriptionAsync(Arg.Any<int>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());

        // After the lease, "not found" settles it as never created: the claim is released and re-taken.
        _clock.Advance(_options.ClaimLease + TimeSpan.FromSeconds(1));
        _gateway.CreateSubscriptionAsync(42, "eshop-pro", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Subscription(905, call.ArgAt<string>(2)));

        var retried = await NewService(out _).SubscribeAsync(User, Email, "eshop-pro", CancellationToken.None);

        Assert.Equal(SubscribeOutcome.Created, retried.Outcome);
        Assert.Equal(905, StoredEnrollment()!.BillingSubscriptionId);
    }

    [Fact]
    public async Task LiveSubscriptionAlreadyAtProvider_IsAdopted_InsteadOfCreatingAnother()
    {
        // e.g. the in-memory claim store was lost on restart but Maxio still holds the subscription.
        _gateway.ListCustomerSubscriptionsAsync(42, Arg.Any<CancellationToken>()).Returns(new[]
        {
            Subscription(800, "old-ref", state: "canceled"),
            Subscription(906, "eshop-sub-earlier"),
        });

        var result = await NewService(out _).SubscribeAsync(User, Email, "eshop-pro", CancellationToken.None);

        Assert.Equal(SubscribeOutcome.AlreadySubscribed, result.Outcome);
        Assert.Equal(906, result.Subscription!.Id);
        await _gateway.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default, default!, default!, default);
        Assert.Equal("eshop-sub-earlier", StoredEnrollment()!.SubscriptionReference);
    }

    [Fact]
    public async Task MySubscriptions_WithoutLocalClaim_FindsCustomerByOwnReference()
    {
        _gateway.FindCustomerIdAsync(UserKey, Arg.Any<CancellationToken>()).Returns(42);
        _gateway.ListCustomerSubscriptionsAsync(42, Arg.Any<CancellationToken>()).Returns(new[] { Subscription(907, "r") });

        var mine = await NewService(out _).GetMySubscriptionsAsync(User, CancellationToken.None);

        Assert.Equal(907, Assert.Single(mine.Subscriptions).Id);
    }

    [Fact]
    public async Task MySubscriptions_NoCustomer_IsEmpty()
    {
        _gateway.FindCustomerIdAsync(UserKey, Arg.Any<CancellationToken>()).Returns((int?)null);

        var mine = await NewService(out _).GetMySubscriptionsAsync(User, CancellationToken.None);

        Assert.Empty(mine.Subscriptions);
        await _gateway.DidNotReceiveWithAnyArgs().ListCustomerSubscriptionsAsync(default, default);
    }

    [Theory]
    [InlineData("jane.doe@example.com", "Jane", "Doe")]
    [InlineData("demouser@microsoft.com", "Demouser", "Shopper")]
    [InlineData("a_b-c@x.io", "A", "B C")]
    public void CustomerProfile_DerivesNamesFromEmail(string email, string first, string last)
    {
        var profile = SubscriptionService.BuildCustomerProfile("key", email);

        Assert.Equal(first, profile.FirstName);
        Assert.Equal(last, profile.LastName);
        Assert.Equal("key", profile.Reference);
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now;
        public ManualClock(DateTimeOffset now) => _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}
