using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Billing;

public class BillingClaimTests
{
    private const string User = "shopper@example.com";

    private readonly Clock _clock = new();
    private readonly BillingClaimStore _store;
    private readonly IBillingGateway _gateway = Substitute.For<IBillingGateway>();
    private readonly SubscriptionService _service;

    public BillingClaimTests()
    {
        var database = Guid.NewGuid().ToString();
        var services = new ServiceCollection()
            .AddDbContext<CatalogContext>(options => options.UseInMemoryDatabase(database))
            .BuildServiceProvider();
        _store = new BillingClaimStore(services.GetRequiredService<IServiceScopeFactory>());
        _service = new SubscriptionService(_gateway, _store, Substitute.For<IShopperEmailLookup>(),
            Substitute.For<IAppLogger<SubscriptionService>>(), _clock);

        _gateway.ListPlansAsync(default).ReturnsForAnyArgs(
            new PlanCatalog(new[] { new SubscriptionPlan { Id = 1, Handle = "pro", Name = "Pro" } }, IsTruncated: false));
        _gateway.FindCustomerAsync(default, default).ReturnsForAnyArgs(new BillingCustomer(7));
        _gateway.ListSubscriptionsAsync(default, default).ReturnsForAnyArgs(new List<CustomerSubscription>());
    }

    [Fact]
    public async Task OnlyOneOfManyConcurrentClaimsIsAccepted()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => _store.TryClaimAsync(NewClaim(), default))));

        Assert.Equal(1, results.Count(accepted => accepted));
    }

    [Fact]
    public async Task AStaleCopyOfAClaimCannotReleaseIt()
    {
        var claim = NewClaim();
        await _store.TryClaimAsync(claim, default);
        var stale = await _store.FindAsync(claim.Key, default);
        await _store.TryUpdateAsync(claim, c => c.Complete(5, _clock.GetUtcNow()), default);

        Assert.False(await _store.TryReleaseAsync(stale, default));
        Assert.Equal(BillingClaimState.Completed, (await _store.FindAsync(claim.Key, default)).State);
    }

    [Fact]
    public async Task AnOpenClaimIsCompletedOnceTheProviderHasTheRecord()
    {
        var claim = await OpenClaimAsync(SubscriptionService.SettlingWindow + TimeSpan.FromSeconds(1));
        _gateway.FindSubscriptionAsync(claim.Reference, Arg.Any<CancellationToken>()).Returns(new CustomerSubscription { Id = 42 });

        await _service.SettleOpenClaimsAsync();

        var settled = await _store.FindAsync(claim.Key, default);
        Assert.Equal(BillingClaimState.Completed, settled.State);
        Assert.Equal(42, settled.ProviderId);
    }

    [Fact]
    public async Task AnOpenClaimIsReleasedWhenTheProviderNeverGotTheWrite()
    {
        var claim = await OpenClaimAsync(SubscriptionService.SettlingWindow + TimeSpan.FromSeconds(1));

        await _service.SettleOpenClaimsAsync();

        Assert.Null(await _store.FindAsync(claim.Key, default));
    }

    [Fact]
    public async Task AnOpenClaimIsKeptWhileItIsRecentOrTheProviderCannotBeAsked()
    {
        var claim = await OpenClaimAsync(SubscriptionService.SettlingWindow - TimeSpan.FromSeconds(1));
        await _service.SettleOpenClaimsAsync();
        Assert.NotNull(await _store.FindAsync(claim.Key, default));

        _clock.Advance(TimeSpan.FromMinutes(5));
        _gateway.FindSubscriptionAsync(default, default).ThrowsAsyncForAnyArgs(new BillingException(BillingFailure.ProviderUnavailable, "down"));
        await _service.SettleOpenClaimsAsync();
        Assert.NotNull(await _store.FindAsync(claim.Key, default));
    }

    [Fact]
    public async Task SubscribingTakesOverAClaimWhoseWriteNeverHappened()
    {
        _gateway.CreateSubscriptionAsync(default, default, default, default)
            .ThrowsAsyncForAnyArgs(new BillingException(BillingFailure.ProviderUnavailable, "lost", outcomeUnknown: true));
        Assert.Equal(SubscribeStatus.Pending, (await _service.SubscribeAsync(User, "pro")).Status);
        Assert.Equal(SubscribeStatus.Pending, (await _service.SubscribeAsync(User, "pro")).Status);
        await _gateway.ReceivedWithAnyArgs(1).CreateSubscriptionAsync(default, default, default, default);

        _clock.Advance(SubscriptionService.SettlingWindow + TimeSpan.FromSeconds(1));
        _gateway.CreateSubscriptionAsync(default, default, default, default).ReturnsForAnyArgs(new CustomerSubscription { Id = 42 });

        Assert.Equal(SubscribeStatus.Created, (await _service.SubscribeAsync(User, "pro")).Status);
    }

    [Fact]
    public async Task AWriteContinuesAfterTheShopperDisconnects()
    {
        using var request = new CancellationTokenSource();
        CancellationToken writeToken = default;
        _gateway.CreateSubscriptionAsync(default, default, default, default).ReturnsForAnyArgs(call =>
        {
            request.Cancel();
            writeToken = call.ArgAt<CancellationToken>(3);
            return new CustomerSubscription { Id = 42 };
        });

        var result = await _service.SubscribeAsync(User, "pro", request.Token);

        Assert.Equal(SubscribeStatus.Created, result.Status);
        Assert.False(writeToken.IsCancellationRequested);
    }

    private BillingClaim NewClaim() => new(BillingClaimKind.Subscription, "ref", _clock.GetUtcNow());

    private async Task<BillingClaim> OpenClaimAsync(TimeSpan age)
    {
        var claim = NewClaim();
        await _store.TryClaimAsync(claim, default);
        await _store.TryUpdateAsync(claim, c => c.MarkUnknown(_clock.GetUtcNow()), default);
        _clock.Advance(age);
        return claim;
    }

    private class Clock : TimeProvider
    {
        private TimeSpan _offset;
        public void Advance(TimeSpan by) => _offset += by;
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + _offset;
    }
}
