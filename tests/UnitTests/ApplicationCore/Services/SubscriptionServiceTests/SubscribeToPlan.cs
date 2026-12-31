using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.Infrastructure.Data;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class SubscribeToPlan
{
    private const string Plan = "pro";

    private readonly Shopper _shopper = new("Shopper@Example.com", "shopper@example.com");
    private readonly FakeBilling _billing = new();
    private readonly ManualClock _clock = new();

    // The real store over the in-memory provider, so the claim is refused the way the app refuses it.
    private readonly SubscriptionClaimStore _claims = new(new DbContextOptionsBuilder<CatalogContext>()
        .UseInMemoryDatabase($"claims-{Guid.NewGuid()}")
        .Options);

    private SubscriptionService Service(TimeSpan? claimWait = null) => new(_billing,
        _claims,
        Substitute.For<IAppLogger<SubscriptionService>>(),
        _clock,
        new SubscriptionServiceTimings
        {
            ClaimWait = claimWait ?? TimeSpan.FromSeconds(10),
            ClaimPollInterval = TimeSpan.FromMilliseconds(10)
        });

    private Task<SubscribeResult> Subscribe(string plan = Plan) =>
        Service().SubscribeAsync(_shopper, plan, CancellationToken.None);

    private Task<SubscriptionClaim?> HeldClaim() => _claims.FindAsync(_shopper.BillingReference, CancellationToken.None);

    [Fact]
    public async Task CreatesTheCustomerAndSubscriptionOnce()
    {
        var first = await Subscribe();
        var second = await Subscribe();

        Assert.True(first.Created);
        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Equal(1, _billing.CustomerCreates);
        Assert.Equal(1, _billing.SubscriptionCreates);
        Assert.Null(await HeldClaim());
    }

    [Fact]
    public async Task CreatesOneSubscriptionGivenConcurrentRequests()
    {
        _billing.CreateDelay = TimeSpan.FromMilliseconds(100);

        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(() => Subscribe())));

        Assert.Single(results, r => r.Created);
        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
        Assert.Equal(1, _billing.CustomerCreates);
        Assert.Equal(1, _billing.SubscriptionCreates);
    }

    [Fact]
    public async Task WritesNothingGivenAPlanThatIsNotOffered()
    {
        var ex = await Assert.ThrowsAsync<BillingException>(() => Subscribe("not-a-plan"));

        Assert.Equal(BillingFailure.UnknownPlan, ex.Failure);
        Assert.Equal(0, _billing.CustomerCreates);
        Assert.Equal(0, _billing.SubscriptionCreates);
    }

    [Fact]
    public async Task SubscribesAgainAfterACancellation()
    {
        var first = await Subscribe();
        _billing.Subscriptions[0] = _billing.Subscriptions[0] with { State = "canceled" };

        var second = await Subscribe();

        Assert.True(second.Created);
        Assert.NotEqual(first.Subscription.Id, second.Subscription.Id);
    }

    [Fact]
    public async Task ReleasesTheClaimGivenARefusedCreate()
    {
        _billing.CreateFailure = BillingFailure.Rejected;

        var ex = await Assert.ThrowsAsync<BillingException>(() => Subscribe());

        Assert.Equal(BillingFailure.Rejected, ex.Failure);
        Assert.Null(await HeldClaim());

        _billing.CreateFailure = null;
        Assert.True((await Subscribe()).Created);
    }

    [Fact]
    public async Task UsesTheExistingCustomerGivenItsCreateResponseWasLost()
    {
        _billing.LoseCustomerResponse = true;

        var result = await Subscribe();

        Assert.True(result.Created);
        Assert.Equal(1, _billing.CustomerCreates);
    }

    [Fact]
    public async Task ReportsSuccessGivenALostResponseThatCanBeConfirmed()
    {
        _billing.CreateFailure = BillingFailure.OutcomeUnknown;
        _billing.CreateLandsDespiteFailure = true;

        var result = await Subscribe();

        Assert.True(result.Created);
        Assert.Equal(1, _billing.SubscriptionCreates);
        Assert.Null(await HeldClaim());
    }

    [Fact]
    public async Task HoldsTheClaimGivenAnUnconfirmedCreateThenAllowsARetryLater()
    {
        _billing.CreateFailure = BillingFailure.OutcomeUnknown;

        var first = await Assert.ThrowsAsync<BillingException>(() => Subscribe());
        Assert.Equal(BillingFailure.OutcomeUnknown, first.Failure);
        Assert.True((await HeldClaim())!.OutcomeUnknown);

        _billing.CreateFailure = null;
        var second = await Assert.ThrowsAsync<BillingException>(() => Subscribe());
        Assert.Equal(BillingFailure.OutcomeUnknown, second.Failure);
        Assert.Equal(1, _billing.SubscriptionCreates);

        _clock.Advance(TimeSpan.FromMinutes(3));
        Assert.True((await Subscribe()).Created);
        Assert.Null(await HeldClaim());
    }

    [Fact]
    public async Task ReturnsALateArrivingSubscriptionInsteadOfCreatingAnother()
    {
        _billing.CreateFailure = BillingFailure.OutcomeUnknown;
        await Assert.ThrowsAsync<BillingException>(() => Subscribe());

        // The create reaches the provider only after the request has given up on it.
        _billing.CreateFailure = null;
        _billing.LandLateCreate();
        var result = await Subscribe();

        Assert.False(result.Created);
        Assert.Equal(1, _billing.SubscriptionCreates);
    }

    [Fact]
    public async Task ReportsInProgressGivenAClaimThatIsNotReleasedInTime()
    {
        await _claims.TryAddAsync(new SubscriptionClaim(_shopper.BillingReference, Plan, _clock.GetUtcNow()), default);

        var ex = await Assert.ThrowsAsync<BillingException>(
            () => Service(claimWait: TimeSpan.Zero).SubscribeAsync(_shopper, Plan, default));

        Assert.Equal(BillingFailure.InProgress, ex.Failure);
        Assert.Equal(0, _billing.SubscriptionCreates);
    }

    [Fact]
    public async Task TakesOverAnAbandonedClaim()
    {
        await _claims.TryAddAsync(new SubscriptionClaim(_shopper.BillingReference, Plan, _clock.GetUtcNow()), default);
        _clock.Advance(TimeSpan.FromMinutes(6));

        Assert.True((await Subscribe()).Created);
    }

    [Fact]
    public async Task ClaimStoreRefusesASecondClaimAndAStaleToken()
    {
        var first = new SubscriptionClaim("eshop:someone", Plan, _clock.GetUtcNow());

        Assert.True(await _claims.TryAddAsync(first, default));
        Assert.False(await _claims.TryAddAsync(new SubscriptionClaim("eshop:someone", Plan, _clock.GetUtcNow()), default));
        Assert.False(await _claims.TryRemoveAsync("eshop:someone", Guid.NewGuid(), default));
        Assert.True(await _claims.TryRemoveAsync("eshop:someone", first.Token, default));
    }

    private sealed class ManualClock : TimeProvider
    {
        private TimeSpan _offset = TimeSpan.Zero;

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + _offset;

        public void Advance(TimeSpan by) => _offset += by;
    }

    private sealed class FakeBilling : IBillingGateway
    {
        private readonly Dictionary<string, int> _customers = new();
        private readonly Dictionary<string, CustomerSubscription> _byReference = new();
        private (string Reference, string Plan)? _lost;
        private int _nextId = 100;

        public List<CustomerSubscription> Subscriptions { get; } = new();
        public int CustomerCreates { get; private set; }
        public int SubscriptionCreates { get; private set; }
        public TimeSpan CreateDelay { get; set; }
        public BillingFailure? CreateFailure { get; set; }
        public bool CreateLandsDespiteFailure { get; set; }
        public bool LoseCustomerResponse { get; set; }

        public Task<PlanCatalog> GetPlansAsync(CancellationToken cancellationToken) => Task.FromResult(
            new PlanCatalog(new[] { new SubscriptionPlan(Plan, "Pro", null, 29900, 1, "month") }, false));

        public Task<int?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken) =>
            Task.FromResult(_customers.TryGetValue(reference, out var id) ? id : (int?)null);

        public Task<int> CreateCustomerAsync(NewBillingCustomer customer)
        {
            CustomerCreates++;
            _customers.Add(customer.Reference, ++_nextId);
            return LoseCustomerResponse
                ? throw new BillingException(BillingFailure.OutcomeUnknown, "lost")
                : Task.FromResult(_nextId);
        }

        public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CustomerSubscription>>(Subscriptions.ToList());

        public async Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, string planHandle,
            string reference)
        {
            SubscriptionCreates++;
            await Task.Delay(CreateDelay);
            if (CreateFailure is { } failure)
            {
                if (CreateLandsDespiteFailure)
                {
                    Add(reference, planHandle);
                }
                else if (failure == BillingFailure.OutcomeUnknown)
                {
                    _lost = (reference, planHandle);
                }

                throw new BillingException(failure, "create failed");
            }

            return Add(reference, planHandle);
        }

        public Task<CustomerSubscription?> FindSubscriptionAsync(string reference,
            CancellationToken cancellationToken) =>
            Task.FromResult(_byReference.GetValueOrDefault(reference));

        public void LandLateCreate() => Add(_lost!.Value.Reference, _lost.Value.Plan);

        private CustomerSubscription Add(string reference, string planHandle)
        {
            var subscription = new CustomerSubscription(++_nextId, planHandle, "Pro", 29900, "USD", "active",
                DateTimeOffset.UtcNow.AddMonths(1), DateTimeOffset.UtcNow);
            Subscriptions.Add(subscription);
            _byReference[reference] = subscription;
            return subscription;
        }
    }
}
