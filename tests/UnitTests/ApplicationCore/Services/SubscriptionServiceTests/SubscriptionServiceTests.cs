using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class SubscriptionServiceTests
{
    private const string UserName = "Jane.Doe@Example.com";
    private const string UserKey = "jane.doe@example.com";
    private const string CustomerRef = "eshop-" + UserKey;
    private const string SubscriptionRef = "eshop-sub-" + UserKey;

    private static readonly BillingPlan Pro = new("eshop-pro", "Pro Plan", null, 29900, 1, "month");
    private static readonly BillingPlan Basic = new("basic-plan", "Basic Plan", null, 2900, 1, "month");

    private readonly ISubscriptionBillingGateway _gateway = Substitute.For<ISubscriptionBillingGateway>();
    private readonly FakeEnrollmentStore _store = new();
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly SubscriptionService _service;
    private readonly Subscriber _subscriber = new(UserName, UserName);

    public SubscriptionServiceTests()
    {
        _gateway.ListPlansAsync(Arg.Any<CancellationToken>())
            .Returns(new BillingPlanCatalog(new[] { Pro, Basic }, IsPartial: false));
        _service = new SubscriptionService(_gateway, _store, Substitute.For<IAppLogger<SubscriptionService>>(),
            _clock, new SubscriptionSettlementPolicy());
    }

    private static BillingSubscription Sub(int id = 501, string plan = "eshop-pro") => new(
        id, SubscriptionRef, 77, "active", plan, "Pro Plan", 29900, "USD", 1, "month",
        new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    [Fact]
    public async Task CreatesCustomerAndSubscriptionWhenNoneExist()
    {
        _gateway.FindCustomerByReferenceAsync(CustomerRef, Arg.Any<CancellationToken>()).Returns((BillingCustomer?)null);
        _gateway.CreateCustomerAsync(Arg.Any<NewBillingCustomer>(), Arg.Any<CancellationToken>())
            .Returns(new BillingCustomer(77, CustomerRef));
        _gateway.FindSubscriptionByReferenceAsync(SubscriptionRef, Arg.Any<CancellationToken>()).Returns((BillingSubscription?)null);
        _gateway.CreateSubscriptionAsync(77, "eshop-pro", SubscriptionRef, Arg.Any<CancellationToken>()).Returns(Sub());

        var result = await _service.SubscribeAsync(_subscriber, "eshop-pro", CancellationToken.None);

        Assert.Equal(SubscribeStatus.Created, result.Status);
        Assert.Equal(501, result.Subscription!.Id);
        await _gateway.Received(1).CreateCustomerAsync(
            Arg.Is<NewBillingCustomer>(c => c.Reference == CustomerRef && c.Email == UserName
                                            && c.FirstName == "Jane" && c.LastName == "Doe"),
            Arg.Any<CancellationToken>());
        var row = _store.Rows[UserKey];
        Assert.Equal(SubscriptionEnrollmentState.Active, row.State);
        Assert.Equal(77, row.BillingCustomerId);
        Assert.Equal(501, row.BillingSubscriptionId);
    }

    [Fact]
    public async Task RejectsPlanNotInConfiguredFamilyBeforeAnyWrite()
    {
        await Assert.ThrowsAsync<InvalidSubscriptionPlanException>(
            () => _service.SubscribeAsync(_subscriber, "some-other-product", CancellationToken.None));

        Assert.Empty(_store.Rows);
        await _gateway.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!, default);
        await _gateway.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default, default!, default!, default);
    }

    [Fact]
    public async Task PlanMissingFromPartialCatalogIsUnavailableNotInvalid()
    {
        _gateway.ListPlansAsync(Arg.Any<CancellationToken>()).Returns(new BillingPlanCatalog(new[] { Basic }, IsPartial: true));

        await Assert.ThrowsAsync<BillingUnavailableException>(
            () => _service.SubscribeAsync(_subscriber, "eshop-pro", CancellationToken.None));
        Assert.Empty(_store.Rows);
    }

    [Fact]
    public async Task RepeatAfterActiveReturnsExistingWithoutWriting()
    {
        _store.Seed(ActiveRow());
        _gateway.FindSubscriptionByReferenceAsync(SubscriptionRef, Arg.Any<CancellationToken>()).Returns(Sub());

        var result = await _service.SubscribeAsync(_subscriber, "eshop-pro", CancellationToken.None);

        Assert.Equal(SubscribeStatus.AlreadySubscribed, result.Status);
        await _gateway.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default, default!, default!, default);
        await _gateway.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!, default);
    }

    [Fact]
    public async Task DifferentPlanWhileActiveIsAConflict()
    {
        _store.Seed(ActiveRow());
        _gateway.FindSubscriptionByReferenceAsync(SubscriptionRef, Arg.Any<CancellationToken>()).Returns(Sub());

        await Assert.ThrowsAsync<SubscriptionConflictException>(
            () => _service.SubscribeAsync(_subscriber, "basic-plan", CancellationToken.None));
    }

    [Fact]
    public async Task ClaimHeldByInFlightRequestIsAConflict()
    {
        _store.Seed(SubscriptionEnrollment.Claim(UserKey, CustomerRef, SubscriptionRef, "eshop-pro", _clock.GetUtcNow()));

        await Assert.ThrowsAsync<SubscriptionConflictException>(
            () => _service.SubscribeAsync(_subscriber, "eshop-pro", CancellationToken.None));
        await _gateway.DidNotReceiveWithAnyArgs().FindCustomerByReferenceAsync(default!, default);
    }

    [Fact]
    public async Task AdoptsSubscriptionThatAlreadyExistsAtProvider()
    {
        // e.g. the local store was wiped by a restart but the provider has the subscription
        _gateway.FindCustomerByReferenceAsync(CustomerRef, Arg.Any<CancellationToken>()).Returns(new BillingCustomer(77, CustomerRef));
        _gateway.FindSubscriptionByReferenceAsync(SubscriptionRef, Arg.Any<CancellationToken>()).Returns(Sub());

        var result = await _service.SubscribeAsync(_subscriber, "eshop-pro", CancellationToken.None);

        Assert.Equal(SubscribeStatus.AlreadySubscribed, result.Status);
        await _gateway.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!, default);
        await _gateway.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default, default!, default!, default);
        Assert.Equal(SubscriptionEnrollmentState.Active, _store.Rows[UserKey].State);
    }

    [Fact]
    public async Task DefiniteRefusalReleasesTheClaim()
    {
        _gateway.FindCustomerByReferenceAsync(CustomerRef, Arg.Any<CancellationToken>()).Returns(new BillingCustomer(77, CustomerRef));
        _gateway.FindSubscriptionByReferenceAsync(SubscriptionRef, Arg.Any<CancellationToken>()).Returns((BillingSubscription?)null);
        _gateway.CreateSubscriptionAsync(77, "eshop-pro", SubscriptionRef, Arg.Any<CancellationToken>())
            .ThrowsAsync(new BillingRejectedException("rejected", new[] { "nope" }, 422));

        await Assert.ThrowsAsync<BillingRejectedException>(
            () => _service.SubscribeAsync(_subscriber, "eshop-pro", CancellationToken.None));
        Assert.Empty(_store.Rows);
    }

    [Fact]
    public async Task UnknownOutcomeIsRecordedNotReported()
    {
        _gateway.FindCustomerByReferenceAsync(CustomerRef, Arg.Any<CancellationToken>()).Returns(new BillingCustomer(77, CustomerRef));
        _gateway.FindSubscriptionByReferenceAsync(SubscriptionRef, Arg.Any<CancellationToken>()).Returns((BillingSubscription?)null);
        _gateway.CreateSubscriptionAsync(77, "eshop-pro", SubscriptionRef, Arg.Any<CancellationToken>())
            .ThrowsAsync(new BillingOutcomeUnknownException("unknown"));

        var result = await _service.SubscribeAsync(_subscriber, "eshop-pro", CancellationToken.None);

        Assert.Equal(SubscribeStatus.Pending, result.Status);
        Assert.Equal(SubscriptionEnrollmentState.OutcomeUnknown, _store.Rows[UserKey].State);
    }

    [Fact]
    public async Task UnknownOutcomeIsSettledWhenProviderHasTheSubscription()
    {
        var row = InFlightRow();
        row.MarkOutcomeUnknown(_clock.GetUtcNow());
        _store.Seed(row);
        _gateway.FindSubscriptionByReferenceAsync(SubscriptionRef, Arg.Any<CancellationToken>()).Returns(Sub());

        var result = await _service.SubscribeAsync(_subscriber, "eshop-pro", CancellationToken.None);

        Assert.Equal(SubscribeStatus.AlreadySubscribed, result.Status);
        Assert.Equal(SubscriptionEnrollmentState.Active, _store.Rows[UserKey].State);
        await _gateway.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default, default!, default!, default);
    }

    [Fact]
    public async Task UnknownOutcomeNotFoundStaysPendingInsideTheLateArrivalWindow()
    {
        var row = InFlightRow();
        row.MarkOutcomeUnknown(_clock.GetUtcNow());
        _store.Seed(row);
        _gateway.FindSubscriptionByReferenceAsync(SubscriptionRef, Arg.Any<CancellationToken>()).Returns((BillingSubscription?)null);

        _clock.Advance(TimeSpan.FromSeconds(30));
        var result = await _service.SubscribeAsync(_subscriber, "eshop-pro", CancellationToken.None);

        Assert.Equal(SubscribeStatus.Pending, result.Status);
        Assert.Equal(SubscriptionEnrollmentState.OutcomeUnknown, _store.Rows[UserKey].State);
        await _gateway.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default, default!, default!, default);
    }

    [Fact]
    public async Task UnknownOutcomeNotFoundAfterTheWindowIsReleasedAndRetried()
    {
        var row = InFlightRow();
        row.MarkOutcomeUnknown(_clock.GetUtcNow());
        _store.Seed(row);
        _gateway.FindSubscriptionByReferenceAsync(SubscriptionRef, Arg.Any<CancellationToken>()).Returns((BillingSubscription?)null);
        _gateway.FindCustomerByReferenceAsync(CustomerRef, Arg.Any<CancellationToken>()).Returns(new BillingCustomer(77, CustomerRef));
        _gateway.CreateSubscriptionAsync(77, "eshop-pro", SubscriptionRef, Arg.Any<CancellationToken>()).Returns(Sub());

        _clock.Advance(TimeSpan.FromMinutes(5));
        var result = await _service.SubscribeAsync(_subscriber, "eshop-pro", CancellationToken.None);

        Assert.Equal(SubscribeStatus.Created, result.Status);
        await _gateway.Received(1).CreateSubscriptionAsync(77, "eshop-pro", SubscriptionRef, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MySubscriptionsReadsThroughFromProvider()
    {
        _store.Seed(ActiveRow());
        _gateway.ListCustomerSubscriptionsAsync(77, Arg.Any<CancellationToken>()).Returns(new[] { Sub() });

        var result = await _service.GetMySubscriptionsAsync(_subscriber, CancellationToken.None);

        Assert.Single(result.Subscriptions);
        Assert.False(result.HasPendingSubscription);
    }

    [Fact]
    public async Task MySubscriptionsWithNoCustomerIsEmpty()
    {
        _gateway.FindCustomerByReferenceAsync(CustomerRef, Arg.Any<CancellationToken>()).Returns((BillingCustomer?)null);

        var result = await _service.GetMySubscriptionsAsync(_subscriber, CancellationToken.None);

        Assert.Empty(result.Subscriptions);
        await _gateway.DidNotReceiveWithAnyArgs().ListCustomerSubscriptionsAsync(default, default);
    }

    [Theory]
    [InlineData("demouser@microsoft.com", "Demouser", "Customer")]
    [InlineData("jane.doe@example.com", "Jane", "Doe")]
    [InlineData("mary_ann_lee@example.com", "Mary", "Ann lee")]
    public void BuildsNonBlankCustomerNames(string email, string first, string last)
    {
        var customer = SubscriptionService.BuildNewCustomer(new Subscriber(email, email), "ref");

        Assert.Equal(first, customer.FirstName);
        Assert.Equal(last, customer.LastName);
        Assert.Equal(email, customer.Email);
    }

    private SubscriptionEnrollment InFlightRow()
    {
        var row = SubscriptionEnrollment.Claim(UserKey, CustomerRef, SubscriptionRef, "eshop-pro", _clock.GetUtcNow());
        row.LinkCustomer(77, _clock.GetUtcNow());
        row.MarkSubscriptionRequested(_clock.GetUtcNow());
        return row;
    }

    private SubscriptionEnrollment ActiveRow()
    {
        var row = InFlightRow();
        row.Activate(501, 77, "eshop-pro", _clock.GetUtcNow());
        return row;
    }

    private sealed class FakeEnrollmentStore : ISubscriptionEnrollmentStore
    {
        public ConcurrentDictionary<string, SubscriptionEnrollment> Rows { get; } = new();

        public void Seed(SubscriptionEnrollment row) => Rows[row.UserKey] = row;

        public Task<bool> TryClaimAsync(SubscriptionEnrollment enrollment, CancellationToken cancellationToken) =>
            Task.FromResult(Rows.TryAdd(enrollment.UserKey, enrollment));

        public Task<SubscriptionEnrollment?> GetAsync(string userKey, CancellationToken cancellationToken) =>
            Task.FromResult(Rows.TryGetValue(userKey, out var row) ? row : null);

        public Task SaveAsync(SubscriptionEnrollment enrollment, CancellationToken cancellationToken)
        {
            Rows[enrollment.UserKey] = enrollment;
            return Task.CompletedTask;
        }

        public Task ReleaseAsync(SubscriptionEnrollment enrollment, CancellationToken cancellationToken)
        {
            Rows.TryRemove(new KeyValuePair<string, SubscriptionEnrollment>(enrollment.UserKey, enrollment));
            return Task.CompletedTask;
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now;
        public ManualClock(DateTimeOffset now) => _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}
