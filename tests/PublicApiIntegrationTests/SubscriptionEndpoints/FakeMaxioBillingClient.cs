using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Subscriptions;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

internal sealed class FakeMaxioBillingClient : IMaxioBillingClient
{
    private readonly object _sync = new();
    private long _nextCustomerId = 1000;
    private long _nextSubscriptionId = 5000;

    public List<MaxioProduct> Products { get; } = new()
    {
        new MaxioProduct
        {
            Id = 101,
            Name = "Pro Plan",
            Handle = "eshop-pro",
            Description = "Pro plan",
            PriceInCents = 29900,
            Interval = 1,
            IntervalUnit = "month",
            RequireCreditCard = false
        },
        new MaxioProduct
        {
            Id = 102,
            Name = "Basic Plan",
            Handle = "basic-plan",
            Description = "Basic plan",
            PriceInCents = 2900,
            Interval = 1,
            IntervalUnit = "month",
            RequireCreditCard = false
        }
    };

    public List<MaxioCustomer> Customers { get; } = new();
    public List<MaxioSubscription> Subscriptions { get; } = new();

    public Task<IReadOnlyList<MaxioProduct>> ListProductsForFamilyAsync(string productFamilyHandle, CancellationToken cancellationToken = default)
    {
        return Task.FromResult<IReadOnlyList<MaxioProduct>>(Products.ToList());
    }

    public Task<MaxioCustomer?> GetCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            return Task.FromResult(Customers.FirstOrDefault(c =>
                string.Equals(c.Reference, reference, StringComparison.OrdinalIgnoreCase)));
        }
    }

    public Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomerRequest request, CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            var existing = Customers.FirstOrDefault(c =>
                string.Equals(c.Reference, request.Customer.Reference, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                return Task.FromResult(existing);
            }

            var customer = new MaxioCustomer
            {
                Id = _nextCustomerId++,
                FirstName = request.Customer.FirstName,
                LastName = request.Customer.LastName,
                Email = request.Customer.Email,
                Reference = request.Customer.Reference
            };
            Customers.Add(customer);
            return Task.FromResult(customer);
        }
    }

    public Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            IReadOnlyList<MaxioSubscription> result = Subscriptions
                .Where(s => s.Customer?.Id == customerId)
                .Select(CloneSubscription)
                .ToList();
            return Task.FromResult(result);
        }
    }

    public Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscriptionRequest request, CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            var customer = Customers.Single(c => c.Id == request.Subscription.CustomerId);
            var product = Products.Single(p =>
                string.Equals(p.Handle, request.Subscription.ProductHandle, StringComparison.OrdinalIgnoreCase));
            var now = DateTimeOffset.UtcNow;
            var subscription = new MaxioSubscription
            {
                Id = _nextSubscriptionId++,
                State = "active",
                ProductPriceInCents = product.PriceInCents,
                CurrentPeriodStartedAt = now,
                CurrentPeriodEndsAt = now.AddMonths(1),
                NextAssessmentAt = now.AddMonths(1),
                CreatedAt = now,
                ActivatedAt = now,
                Currency = "USD",
                Product = product,
                Customer = customer
            };
            Subscriptions.Add(subscription);
            return Task.FromResult(CloneSubscription(subscription));
        }
    }

    private static MaxioSubscription CloneSubscription(MaxioSubscription subscription) => new()
    {
        Id = subscription.Id,
        State = subscription.State,
        ProductPriceInCents = subscription.ProductPriceInCents,
        CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
        NextAssessmentAt = subscription.NextAssessmentAt,
        CreatedAt = subscription.CreatedAt,
        ActivatedAt = subscription.ActivatedAt,
        Currency = subscription.Currency,
        Reference = subscription.Reference,
        Product = subscription.Product,
        Customer = subscription.Customer
    };
}
