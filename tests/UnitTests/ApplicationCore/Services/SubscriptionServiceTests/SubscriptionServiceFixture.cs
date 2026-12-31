using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

/// <summary>The service over the real claim store (in-memory database) and a fake billing system.</summary>
public sealed class SubscriptionServiceFixture : IDisposable
{
    private readonly ServiceProvider _provider;

    public SubscriptionServiceFixture()
    {
        var database = Guid.NewGuid().ToString();
        _provider = new ServiceCollection()
            .AddDbContext<CatalogContext>(options => options.UseInMemoryDatabase(database))
            .BuildServiceProvider();
        Claims = new EfBillingClaimStore(_provider.GetRequiredService<IServiceScopeFactory>());
        Service = new SubscriptionService(Billing, Claims,
            Substitute.For<IAppLogger<SubscriptionService>>(), Clock);
    }

    public FakeBillingGateway Billing { get; } = new();
    public AdjustableClock Clock { get; } = new();
    public EfBillingClaimStore Claims { get; }
    public SubscriptionService Service { get; }
    public Subscriber Shopper { get; } = new("Shopper@Example.com", "shopper@example.com");

    public Task<SubscribeResult> Subscribe(string plan = "pro") =>
        Service.SubscribeAsync(Shopper, plan, CancellationToken.None);

    public void Dispose() => _provider.Dispose();
}

public class AdjustableClock : TimeProvider
{
    private TimeSpan _offset;

    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + _offset;

    public void Advance(TimeSpan by) => _offset += by;
}

/// <summary>Behaves like the billing system: unique customer references, subscriptions that persist.</summary>
public class FakeBillingGateway : IBillingGateway
{
    private int _nextId;

    public ConcurrentDictionary<string, BillingCustomer> Customers { get; } = new();
    public List<(int CustomerId, CustomerSubscription Subscription)> Subscriptions { get; } = new();

    public int CustomerCreates { get; private set; }
    public int SubscriptionCreates { get; private set; }

    /// <summary>Delay applied to writes, to hold them open while another request arrives.</summary>
    public TimeSpan WriteDelay { get; set; }

    /// <summary>Thrown by the next subscription create, after it is stored when <see cref="FailureStillLands"/>.</summary>
    public BillingException? NextSubscriptionFailure { get; set; }

    public bool FailureStillLands { get; set; }

    /// <summary>Thrown by the next customer create, which stores nothing.</summary>
    public BillingException? NextCustomerFailure { get; set; }

    public Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new PlanCatalog(new[]
        {
            new SubscriptionPlan("pro", "Pro Plan", null, 29900, 1, "month"),
            new SubscriptionPlan("basic", "Basic Plan", null, 2900, 1, "month")
        }, false));

    public Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken) =>
        Task.FromResult(Customers.GetValueOrDefault(reference));

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer,
        CancellationToken cancellationToken)
    {
        CustomerCreates++;
        await Task.Delay(WriteDelay, cancellationToken);
        if (NextCustomerFailure is { } failure)
        {
            NextCustomerFailure = null;
            throw failure;
        }
        var created = new BillingCustomer(Interlocked.Increment(ref _nextId), customer.Reference);
        if (!Customers.TryAdd(customer.Reference, created))
        {
            throw new BillingException(BillingError.Rejected, "Reference has already been taken.");
        }

        return created;
    }

    public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId,
        CancellationToken cancellationToken)
    {
        lock (Subscriptions)
        {
            return Task.FromResult<IReadOnlyList<CustomerSubscription>>(
                Subscriptions.Where(s => s.CustomerId == customerId).Select(s => s.Subscription).ToList());
        }
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, string planHandle,
        string reference, CancellationToken cancellationToken)
    {
        SubscriptionCreates++;
        await Task.Delay(WriteDelay, cancellationToken);

        var failure = NextSubscriptionFailure;
        NextSubscriptionFailure = null;
        if (failure is not null && !FailureStillLands)
        {
            throw failure;
        }

        var created = new CustomerSubscription(Interlocked.Increment(ref _nextId), planHandle, planHandle, 29900,
            "USD", 1, "month", "active", DateTimeOffset.UtcNow.AddMonths(1), DateTimeOffset.UtcNow, reference, false);
        lock (Subscriptions)
        {
            Subscriptions.Add((customerId, created));
        }

        return failure is null ? created : throw failure;
    }

    public Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        lock (Subscriptions)
        {
            return Task.FromResult(Subscriptions.Select(s => s.Subscription)
                .FirstOrDefault(s => s.Reference == reference));
        }
    }

    public void EndAllSubscriptions()
    {
        lock (Subscriptions)
        {
            for (var i = 0; i < Subscriptions.Count; i++)
            {
                var (customerId, subscription) = Subscriptions[i];
                Subscriptions[i] = (customerId,
                    subscription with { State = "canceled", HasEnded = true, NextBillingAt = null });
            }
        }
    }
}
