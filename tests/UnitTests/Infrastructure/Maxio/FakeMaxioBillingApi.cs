using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Maxio;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

/// <summary>
/// In-memory fake of the Maxio transport layer, including hooks to simulate
/// concurrency races (duplicate-reference and duplicate-submission errors).
/// </summary>
public class FakeMaxioBillingApi : IMaxioBillingApi
{
    public Dictionary<string, MaxioCustomer> CustomersByReference { get; } = new(StringComparer.Ordinal);
    public List<MaxioProduct> FamilyProducts { get; } = new();
    public List<MaxioSubscription> Subscriptions { get; } = new();

    public List<MaxioCustomerCreate> CreateCustomerCalls { get; } = new();
    public List<(MaxioSubscriptionCreate Subscription, string? UniquenessToken)> CreateSubscriptionCalls { get; } = new();

    public long NextCustomerId { get; set; } = 1000;
    public long NextSubscriptionId { get; set; } = 5000;

    /// <summary>Invoked before CreateCustomerAsync handles the request; throw to simulate an upstream failure.</summary>
    public Func<MaxioCustomerCreate, Exception?>? OnCreateCustomer { get; set; }

    /// <summary>Invoked before CreateSubscriptionAsync handles the request; throw to simulate an upstream failure.</summary>
    public Func<MaxioSubscriptionCreate, Exception?>? OnCreateSubscription { get; set; }

    public Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(CustomersByReference.TryGetValue(reference, out var customer) ? customer : null);
    }

    public Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerCreate customer, CancellationToken cancellationToken = default)
    {
        CreateCustomerCalls.Add(customer);

        var simulated = OnCreateCustomer?.Invoke(customer);
        if (simulated != null)
        {
            throw simulated;
        }

        if (customer.Reference != null && CustomersByReference.ContainsKey(customer.Reference))
        {
            throw new BillingApiException(422, "Reference: must be unique - that value has been taken.");
        }

        var created = new MaxioCustomer
        {
            Id = NextCustomerId++,
            Reference = customer.Reference,
            FirstName = customer.FirstName,
            LastName = customer.LastName,
            Email = customer.Email
        };

        if (created.Reference != null)
        {
            CustomersByReference[created.Reference] = created;
        }

        return Task.FromResult(created);
    }

    public Task<IReadOnlyList<MaxioProduct>> ListProductFamilyProductsAsync(string productFamilyHandle, CancellationToken cancellationToken = default)
    {
        return Task.FromResult<IReadOnlyList<MaxioProduct>>(FamilyProducts);
    }

    public Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionCreate subscription, string? uniquenessToken, CancellationToken cancellationToken = default)
    {
        CreateSubscriptionCalls.Add((subscription, uniquenessToken));

        var simulated = OnCreateSubscription?.Invoke(subscription);
        if (simulated != null)
        {
            throw simulated;
        }

        var created = BuildSubscription(subscription);
        Subscriptions.Add(created);
        return Task.FromResult(created);
    }

    public Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        return Task.FromResult<IReadOnlyList<MaxioSubscription>>(
            Subscriptions.Where(subscription => subscription.Customer?.Id == customerId).ToList());
    }

    public MaxioSubscription BuildSubscription(MaxioSubscriptionCreate subscription)
    {
        var customer = CustomersByReference.Values.FirstOrDefault(candidate => candidate.Id == subscription.CustomerId);
        var product = FamilyProducts.FirstOrDefault(candidate => candidate.Handle == subscription.ProductHandle);

        return new MaxioSubscription
        {
            Id = NextSubscriptionId++,
            State = "active",
            Customer = customer == null
                ? null
                : new MaxioSubscriptionCustomer { Id = customer.Id, Reference = customer.Reference },
            Product = product,
            ProductPriceInCents = product?.PriceInCents ?? 0,
            PaymentCollectionMethod = subscription.PaymentCollectionMethod ?? "remittance",
            CurrentPeriodStartedAt = DateTimeOffset.UtcNow,
            CurrentPeriodEndsAt = DateTimeOffset.UtcNow.AddDays(30),
            ActivatedAt = DateTimeOffset.UtcNow,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
    }

    public static MaxioProduct Product(string handle, long id, long priceInCents = 29900, bool archived = false) => new()
    {
        Id = id,
        Handle = handle,
        Name = handle,
        PriceInCents = priceInCents,
        Interval = 1,
        IntervalUnit = "month",
        ArchivedAt = archived ? DateTimeOffset.UtcNow : null
    };
}