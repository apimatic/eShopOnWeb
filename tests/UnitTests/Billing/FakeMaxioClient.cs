// NOTE: This file is also compiled (via a linked file) into PublicApiIntegrationTests,
// which does not enable ImplicitUsings — hence the explicit using directives.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

namespace Microsoft.eShopWeb.UnitTests.Billing;

/// <summary>
/// In-memory fake of <see cref="IMaxioClient"/> for unit tests. Records every call so
/// tests can assert on idempotency (no duplicate creates) and reference-key derivation.
/// </summary>
public class FakeMaxioClient : IMaxioClient
{
    private int _nextCustomerId = 1000;
    private int _nextSubscriptionId = 5000;

    /// <summary>All products known to the fake, addressed by handle.</summary>
    public List<MaxioProduct> Products { get; } = new();

    public Dictionary<string, MaxioCustomer> CustomersByReference { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, MaxioSubscription> SubscriptionsByReference { get; } = new(StringComparer.Ordinal);

    public List<string> Calls { get; } = new();

    /// <summary>When true, the next CreateCustomerAsync throws a 422 (reference conflict) and stores a "racing" customer.</summary>
    public bool FailNextCustomerCreateWithConflict { get; set; }

    /// <summary>When true, the next CreateSubscriptionAsync throws a 422 and stores a "racing" subscription.</summary>
    public bool FailNextSubscriptionCreateWithConflict { get; set; }

    public int CreateCustomerCallCount { get; private set; }

    public int CreateSubscriptionCallCount { get; private set; }

    /// <summary>Captures the credit card attributes (if any) passed to the last CreateSubscriptionAsync call.</summary>
    public MaxioCreditCardAttributes? LastSignupCardAttributes { get; private set; }

    /// <summary>Clears all state so each test starts from an empty fake.</summary>
    public void Reset()
    {
        Products.Clear();
        CustomersByReference.Clear();
        SubscriptionsByReference.Clear();
        Calls.Clear();
        FailNextCustomerCreateWithConflict = false;
        FailNextSubscriptionCreateWithConflict = false;
        CreateCustomerCallCount = 0;
        CreateSubscriptionCallCount = 0;
        LastSignupCardAttributes = null;
        _nextCustomerId = 1000;
        _nextSubscriptionId = 5000;
    }

    public MaxioProduct AddProduct(string handle, string? familyHandle = "test-family", int priceInCents = 1000, bool archived = false)
    {
        var product = new MaxioProduct
        {
            Id = Products.Count + 1,
            Handle = handle,
            Name = handle,
            PriceInCents = priceInCents,
            Interval = 1,
            IntervalUnit = "month",
            ArchivedAt = archived ? DateTimeOffset.UtcNow : null,
            ProductFamily = new MaxioProductFamily { Id = 1, Handle = familyHandle, Name = familyHandle }
        };

        Products.Add(product);
        return product;
    }

    public MaxioCustomer AddCustomer(string reference, string email = "user@example.com", int? id = null)
    {
        var customer = new MaxioCustomer
        {
            Id = id ?? _nextCustomerId++,
            Reference = reference,
            Email = email,
            FirstName = "Test",
            LastName = "User"
        };

        CustomersByReference[reference] = customer;
        return customer;
    }

    public MaxioSubscription AddSubscription(string reference, MaxioCustomer? customer = null, MaxioProduct? product = null, string state = "active")
    {
        var subscription = new MaxioSubscription
        {
            Id = _nextSubscriptionId++,
            Reference = reference,
            State = state,
            Product = product,
            ProductPriceInCents = product?.PriceInCents,
            Customer = customer,
            CreatedAt = DateTimeOffset.UtcNow
        };

        SubscriptionsByReference[reference] = subscription;
        return subscription;
    }

    public Task<IReadOnlyList<MaxioProduct>> ListProductsForProductFamilyAsync(string productFamilyHandle, CancellationToken cancellationToken = default)
    {
        Calls.Add($"ListProductsForProductFamily:{productFamilyHandle}");
        return Task.FromResult<IReadOnlyList<MaxioProduct>>(Products.ToList());
    }

    public Task<MaxioProduct?> GetProductByHandleAsync(string productHandle, CancellationToken cancellationToken = default)
    {
        Calls.Add($"GetProductByHandle:{productHandle}");
        var product = Products.FirstOrDefault(p => string.Equals(p.Handle, productHandle, StringComparison.Ordinal));
        return Task.FromResult(product);
    }

    public Task<MaxioCustomer?> GetCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        Calls.Add($"GetCustomerByReference:{reference}");
        CustomersByReference.TryGetValue(reference, out var customer);
        return Task.FromResult(customer);
    }

    public Task<MaxioCustomer> CreateCustomerAsync(string firstName, string lastName, string email, string reference, CancellationToken cancellationToken = default)
    {
        Calls.Add($"CreateCustomer:{reference}");
        CreateCustomerCallCount++;

        if (FailNextCustomerCreateWithConflict)
        {
            FailNextCustomerCreateWithConflict = false;

            // Simulate a concurrent request having created the customer first.
            AddCustomer(reference, email);
            throw new MaxioApiException(422, "createCustomer", new[] { "Reference: has already been taken." }, null);
        }

        var created = AddCustomer(reference, email);
        created.FirstName = firstName;
        created.LastName = lastName;
        return Task.FromResult(created);
    }

    public Task<MaxioSubscription?> GetSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        Calls.Add($"GetSubscriptionByReference:{reference}");
        SubscriptionsByReference.TryGetValue(reference, out var subscription);
        return Task.FromResult(subscription);
    }

    public Task<MaxioSubscription> CreateSubscriptionAsync(string productHandle, string customerReference, string reference, MaxioCreditCardAttributes? creditCardAttributes = null, CancellationToken cancellationToken = default)
    {
        Calls.Add($"CreateSubscription:{reference}");
        CreateSubscriptionCallCount++;
        LastSignupCardAttributes = creditCardAttributes;

        if (FailNextSubscriptionCreateWithConflict)
        {
            FailNextSubscriptionCreateWithConflict = false;

            var raced = AddSubscription(reference);
            throw new MaxioApiException(422, "createSubscription", new[] { "Subscription has already been taken." }, null);
        }

        CustomersByReference.TryGetValue(customerReference, out var customer);
        var product = Products.FirstOrDefault(p => string.Equals(p.Handle, productHandle, StringComparison.Ordinal));
        var created = AddSubscription(reference, customer, product);
        return Task.FromResult(created);
    }

    public Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default)
    {
        Calls.Add($"ListCustomerSubscriptions:{customerId}");
        var subscriptions = SubscriptionsByReference.Values
            .Where(s => s.Customer?.Id == customerId)
            .ToList();
        return Task.FromResult<IReadOnlyList<MaxioSubscription>>(subscriptions);
    }
}