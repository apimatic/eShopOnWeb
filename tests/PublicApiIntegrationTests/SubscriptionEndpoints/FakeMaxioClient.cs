using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// In-memory stand-in for the spec-driven Maxio client, used to exercise the HTTP
/// endpoints without real credentials or sandbox mutations.
/// </summary>
public sealed class FakeMaxioClient : IMaxioClient
{
    public int CreateCustomerCalls { get; private set; }
    public int CreateSubscriptionCalls { get; private set; }

    public List<MaxioProductFamily> Families { get; } = new()
    {
        new MaxioProductFamily { Id = 1, Handle = "test-family", Name = "Test Family" },
        new MaxioProductFamily { Id = 2, Handle = "other-family", Name = "Other Family" }
    };

    public List<MaxioProduct> Products { get; } = new()
    {
        new MaxioProduct
        {
            Id = 10, Handle = "pro-plan", Name = "Pro Plan", PriceInCents = 29900,
            Interval = 1, IntervalUnit = "month", ProductFamily = new MaxioProductFamily { Id = 1 }
        },
        new MaxioProduct
        {
            Id = 11, Handle = "basic-plan", Name = "Basic Plan", PriceInCents = 2900,
            Interval = 1, IntervalUnit = "month", ProductFamily = new MaxioProductFamily { Id = 1 }
        },
        new MaxioProduct
        {
            Id = 12, Handle = "unrelated", Name = "Unrelated", PriceInCents = 100,
            ProductFamily = new MaxioProductFamily { Id = 2 }
        },
        new MaxioProduct
        {
            Id = 13, Handle = "archived", Name = "Archived", PriceInCents = 100,
            ArchivedAt = DateTimeOffset.UtcNow.AddDays(-1), ProductFamily = new MaxioProductFamily { Id = 1 }
        }
    };

    private readonly Dictionary<string, MaxioCustomer> _customers = new();
    private readonly Dictionary<string, MaxioSubscription> _subscriptions = new();
    private int _nextCustomerId = 100;
    private int _nextSubscriptionId = 200;

    public Task<IReadOnlyList<MaxioProductFamily>> ListProductFamiliesAsync(CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<MaxioProductFamily>>(Families);

    public Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<MaxioProduct>>(Products);

    public Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
        => Task.FromResult(_customers.TryGetValue(reference, out var customer) ? customer : null);

    public Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomerRequest request, CancellationToken cancellationToken)
    {
        CreateCustomerCalls++;
        var attributes = request.Customer;
        if (_customers.TryGetValue(attributes.Reference, out var existing))
        {
            return Task.FromResult(existing);
        }

        var customer = new MaxioCustomer
        {
            Id = _nextCustomerId++,
            Email = attributes.Email,
            FirstName = attributes.FirstName,
            LastName = attributes.LastName,
            Reference = attributes.Reference
        };
        _customers[attributes.Reference] = customer;
        return Task.FromResult(customer);
    }

    public Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
        => Task.FromResult(_subscriptions.TryGetValue(reference, out var subscription) ? subscription : null);

    public Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscriptionRequest request, CancellationToken cancellationToken)
    {
        CreateSubscriptionCalls++;
        var attributes = request.Subscription;
        if (_subscriptions.TryGetValue(attributes.Reference, out var existing))
        {
            return Task.FromResult(existing);
        }

        var product = Products.First(product => product.Handle == attributes.ProductHandle);
        var subscription = new MaxioSubscription
        {
            Id = _nextSubscriptionId++,
            Reference = attributes.Reference,
            State = "active",
            Product = product,
            ProductPriceInCents = product.PriceInCents,
            PaymentCollectionMethod = attributes.PaymentCollectionMethod,
            Customer = _customers.Values.First(customer => customer.Id == attributes.CustomerId),
            Currency = "USD",
            CurrentPeriodEndsAt = DateTimeOffset.UtcNow.AddMonths(1),
            CreatedAt = DateTimeOffset.UtcNow
        };
        _subscriptions[attributes.Reference] = subscription;
        return Task.FromResult(subscription);
    }

    public Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        var subscriptions = _subscriptions.Values
            .Where(subscription => subscription.Customer?.Id == customerId)
            .ToList();
        return Task.FromResult<IReadOnlyList<MaxioSubscription>>(subscriptions);
    }
}
