using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// In-memory fake of the Maxio Billing API client used to test the subscription
/// endpoints without contacting a real Maxio site.
/// </summary>
public class FakeMaxioBillingClient : IMaxioBillingClient
{
    public List<MaxioProduct> Products { get; } = new()
    {
        new MaxioProduct
        {
            Id = 7126957,
            Name = "Pro Plan",
            Handle = "eshop-pro",
            Description = "Pro subscription",
            PriceInCents = 29900,
            Interval = 1,
            IntervalUnit = "month",
            RequireCreditCard = false,
            Taxable = false,
            ProductFamily = new MaxioProductFamily { Id = 1, Name = "Test Family", Handle = "test-family" }
        },
        new MaxioProduct
        {
            Id = 7126958,
            Name = "Basic Plan",
            Handle = "basic-plan",
            Description = "Basic subscription",
            PriceInCents = 2900,
            Interval = 1,
            IntervalUnit = "month",
            RequireCreditCard = false,
            Taxable = false,
            ProductFamily = new MaxioProductFamily { Id = 1, Name = "Test Family", Handle = "test-family" }
        },
        new MaxioProduct
        {
            Id = 9999999,
            Name = "Archived Plan",
            Handle = "archived-plan",
            PriceInCents = 1000,
            Interval = 1,
            IntervalUnit = "month",
            ArchivedAt = DateTimeOffset.UtcNow.AddDays(-1)
        }
    };

    private readonly Dictionary<string, MaxioCustomer> _customersByReference = new(StringComparer.Ordinal);
    private readonly Dictionary<long, List<MaxioSubscription>> _subscriptionsByCustomer = new();
    private long _nextCustomerId = 1001;
    private long _nextSubscriptionId = 5001;

    public int CreateCustomerCallCount { get; private set; }
    public int CreateSubscriptionCallCount { get; private set; }

    public Task<IReadOnlyList<MaxioProduct>> GetProductsAsync(string productFamilyIdOrHandle, CancellationToken cancellationToken = default)
    {
        return Task.FromResult<IReadOnlyList<MaxioProduct>>(Products.ToList());
    }

    public Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        _customersByReference.TryGetValue(reference, out var customer);
        return Task.FromResult(customer);
    }

    public Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerCreate customer, CancellationToken cancellationToken = default)
    {
        CreateCustomerCallCount++;

        if (!string.IsNullOrEmpty(customer.Reference) && _customersByReference.ContainsKey(customer.Reference))
        {
            throw new MaxioApiException(HttpStatusCode.UnprocessableEntity,
                new[] { "Reference has already been taken" });
        }

        var created = new MaxioCustomer
        {
            Id = _nextCustomerId++,
            FirstName = customer.FirstName,
            LastName = customer.LastName,
            Email = customer.Email,
            Reference = customer.Reference,
            CreatedAt = DateTimeOffset.UtcNow
        };

        if (!string.IsNullOrEmpty(customer.Reference))
        {
            _customersByReference[customer.Reference] = created;
        }

        return Task.FromResult(created);
    }

    public Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        _subscriptionsByCustomer.TryGetValue(customerId, out var subscriptions);
        return Task.FromResult<IReadOnlyList<MaxioSubscription>>(
            (subscriptions ?? new List<MaxioSubscription>()).ToList());
    }

    public Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionCreate subscription, CancellationToken cancellationToken = default)
    {
        CreateSubscriptionCallCount++;

        var product = subscription.ProductId.HasValue
            ? Products.FirstOrDefault(p => p.Id == subscription.ProductId.Value)
            : Products.FirstOrDefault(p => string.Equals(p.Handle, subscription.ProductHandle, StringComparison.OrdinalIgnoreCase));

        // The customer dictionary is keyed by reference; resolve the customer by id.
        var customer = !string.IsNullOrEmpty(subscription.CustomerReference)
            ? _customersByReference.GetValueOrDefault(subscription.CustomerReference)
            : _customersByReference.Values.FirstOrDefault(c => c.Id == subscription.CustomerId);

        if (product is null || customer is null)
        {
            throw new MaxioApiException(HttpStatusCode.UnprocessableEntity,
                new[] { "Product or customer not found" });
        }

        var now = DateTimeOffset.UtcNow;
        var created = new MaxioSubscription
        {
            Id = _nextSubscriptionId++,
            State = "active",
            Product = product,
            ProductPriceInCents = product.PriceInCents,
            Currency = "USD",
            Customer = customer,
            CustomerId = customer.Id,
            CreatedAt = now,
            ActivatedAt = now,
            CurrentPeriodStartedAt = now,
            CurrentPeriodEndsAt = now.AddDays(30),
            NextAssessmentAt = now.AddDays(30)
        };

        if (!_subscriptionsByCustomer.TryGetValue(customer.Id, out var list))
        {
            list = new List<MaxioSubscription>();
            _subscriptionsByCustomer[customer.Id] = list;
        }

        list.Add(created);

        return Task.FromResult(created);
    }
}