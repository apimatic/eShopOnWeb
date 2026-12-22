using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Maxio;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

/// <summary>
/// In-memory <see cref="IMaxioClient"/> double for unit testing
/// <see cref="MaxioSubscriptionService"/> without network access. Records the create
/// calls made by the service and can simulate the concurrent-request races the service
/// is designed to survive (a 422 on create where the "other" request has, in the
/// meantime, created the record).
/// </summary>
public sealed class FakeMaxioClient : IMaxioClient
{
    public List<MaxioProduct> Products { get; } = new();
    public List<MaxioCustomer> Customers { get; } = new();
    public List<MaxioSubscription> Subscriptions { get; } = new();

    /// <summary>Every customer payload the service asked to create, in call order.</summary>
    public List<MaxioCreateCustomer> CreatedCustomerRequests { get; } = new();

    /// <summary>Every subscription payload the service asked to create, in call order.</summary>
    public List<MaxioCreateSubscription> CreatedSubscriptionRequests { get; } = new();

    public int CreateCustomerCallCount { get; private set; }
    public int CreateSubscriptionCallCount { get; private set; }
    public int ListProductsCallCount { get; private set; }

    /// <summary>When true, the first CreateCustomerAsync throws 422 after simulating a concurrent create.</summary>
    public bool FailFirstCustomerCreateWith422 { get; set; }

    /// <summary>When true, the first CreateSubscriptionAsync throws 422 after simulating a concurrent create.</summary>
    public bool FailFirstSubscriptionCreateWith422 { get; set; }

    /// <summary>
    /// Optional delay applied inside ListCustomerSubscriptionsAsync so a test can force two
    /// concurrent subscribe calls to overlap (zero by default, so other tests are unaffected).
    /// </summary>
    public TimeSpan ListSubscriptionsDelay { get; set; } = TimeSpan.Zero;

    private long _nextCustomerId = 1000;
    private long _nextSubscriptionId = 5000;
    private bool _customerCreateFailed;
    private bool _subscriptionCreateFailed;

    public Task<MaxioCustomer?> LookupCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
        => Task.FromResult(Customers.FirstOrDefault(c => c.Reference == reference));

    public Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken = default)
    {
        CreateCustomerCallCount++;
        CreatedCustomerRequests.Add(customer);

        if (FailFirstCustomerCreateWith422 && !_customerCreateFailed)
        {
            _customerCreateFailed = true;

            // Simulate the losing side of a race: the "other" request already created it.
            Customers.Add(new MaxioCustomer
            {
                Id = _nextCustomerId++,
                FirstName = customer.FirstName,
                LastName = customer.LastName,
                Email = customer.Email,
                Reference = customer.Reference
            });

            throw new MaxioApiException(422, "conflict", new[] { "Reference has already been taken" });
        }

        var created = new MaxioCustomer
        {
            Id = _nextCustomerId++,
            FirstName = customer.FirstName,
            LastName = customer.LastName,
            Email = customer.Email,
            Reference = customer.Reference
        };
        Customers.Add(created);
        return Task.FromResult(created);
    }

    public Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken = default)
    {
        ListProductsCallCount++;
        return Task.FromResult<IReadOnlyList<MaxioProduct>>(Products.ToList());
    }

    public Task<MaxioSubscription?> LookupSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
        => Task.FromResult(Subscriptions.FirstOrDefault(s => s.Reference == reference));

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        if (ListSubscriptionsDelay > TimeSpan.Zero)
        {
            await Task.Delay(ListSubscriptionsDelay, cancellationToken);
        }

        return Subscriptions.Where(s => s.Customer?.Id == customerId).ToList();
    }

    public Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscription subscription, CancellationToken cancellationToken = default)
    {
        CreateSubscriptionCallCount++;
        CreatedSubscriptionRequests.Add(subscription);

        if (FailFirstSubscriptionCreateWith422 && !_subscriptionCreateFailed)
        {
            _subscriptionCreateFailed = true;

            // Simulate the losing side of a race: the "other" request already created it.
            Subscriptions.Add(new MaxioSubscription
            {
                Id = _nextSubscriptionId++,
                State = "active",
                Reference = subscription.Reference,
                Product = Products.FirstOrDefault(p => p.Handle == subscription.ProductHandle),
                Customer = Customers.FirstOrDefault(c => c.Id == subscription.CustomerId)
            });

            throw new MaxioApiException(422, "conflict", new[] { "Reference has already been taken" });
        }

        var created = new MaxioSubscription
        {
            Id = _nextSubscriptionId++,
            State = "active",
            Reference = subscription.Reference,
            Product = Products.FirstOrDefault(p => p.Handle == subscription.ProductHandle),
            Customer = Customers.FirstOrDefault(c => c.Id == subscription.CustomerId),
            CurrentPeriodEndsAt = DateTime.UtcNow.AddDays(30)
        };
        Subscriptions.Add(created);
        return Task.FromResult(created);
    }
}