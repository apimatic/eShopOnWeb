using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// In-memory fake of the Maxio client for endpoint integration tests.
/// Mimics the verified Maxio behaviors the integration relies on:
/// unique customer references (422 on duplicates) and subscription envelopes.
/// </summary>
public class FakeMaxioClient : IMaxioClient
{
    public List<MaxioProduct> Products { get; } = new();
    public string? Currency { get; set; } = "USD";
    public string? LastRequestedFamilyHandle { get; private set; }

    public Dictionary<string, MaxioCustomer> Customers { get; } = new();
    public Dictionary<long, List<MaxioSubscription>> SubscriptionsByCustomer { get; } = new();

    public int CustomerCreateCalls { get; private set; }
    public int SubscriptionCreateCalls { get; private set; }
    public NewMaxioSubscription? LastSubscriptionRequest { get; private set; }

    /// <summary>Optional hook to simulate an upstream failure on subscription creation.</summary>
    public Func<NewMaxioSubscription, MaxioApiException?>? SubscriptionCreateInterceptor { get; set; }

    private long _nextCustomerId = 1000;
    private long _nextSubscriptionId = 5000;

    public Task<string?> GetSiteCurrencyAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Currency);
    }

    public Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(string productFamilyHandle, CancellationToken cancellationToken = default)
    {
        LastRequestedFamilyHandle = productFamilyHandle;
        return Task.FromResult<IReadOnlyList<MaxioProduct>>(Products.ToList());
    }

    public Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        Customers.TryGetValue(reference, out var customer);
        return Task.FromResult(customer);
    }

    public Task<MaxioCustomer> CreateCustomerAsync(NewMaxioCustomer customer, CancellationToken cancellationToken = default)
    {
        CustomerCreateCalls++;

        if (customer.Reference != null && Customers.ContainsKey(customer.Reference))
        {
            // Mirrors Maxio: "Reference: must be unique - that value has been taken." (422)
            throw new MaxioApiException(422, "unprocessable", new[] { "Reference: must be unique - that value has been taken." });
        }

        var created = new MaxioCustomer
        {
            Id = Interlocked.Increment(ref _nextCustomerId),
            FirstName = customer.FirstName,
            LastName = customer.LastName,
            Email = customer.Email,
            Reference = customer.Reference
        };

        if (created.Reference != null)
        {
            Customers[created.Reference] = created;
        }

        SubscriptionsByCustomer[created.Id] = new List<MaxioSubscription>();
        return Task.FromResult(created);
    }

    public Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var subscriptions = SubscriptionsByCustomer.TryGetValue(customerId, out var list)
            ? list.ToList()
            : new List<MaxioSubscription>();
        return Task.FromResult<IReadOnlyList<MaxioSubscription>>(subscriptions);
    }

    public Task<MaxioSubscription> CreateSubscriptionAsync(NewMaxioSubscription subscription, CancellationToken cancellationToken = default)
    {
        SubscriptionCreateCalls++;
        LastSubscriptionRequest = subscription;

        var interceptorError = SubscriptionCreateInterceptor?.Invoke(subscription);
        if (interceptorError != null)
        {
            throw interceptorError;
        }

        var product = Products.FirstOrDefault(p =>
            p.Id == subscription.ProductId ||
            (subscription.ProductHandle != null && string.Equals(p.Handle, subscription.ProductHandle, StringComparison.OrdinalIgnoreCase)));

        var now = DateTimeOffset.UtcNow;
        var created = new MaxioSubscription
        {
            Id = Interlocked.Increment(ref _nextSubscriptionId),
            State = "active",
            PaymentCollectionMethod = subscription.PaymentCollectionMethod,
            Product = product,
            Customer = Customers.Values.FirstOrDefault(c => c.Id == subscription.CustomerId),
            BalanceInCents = product?.PriceInCents,
            CreatedAt = now,
            ActivatedAt = now,
            CurrentPeriodStartedAt = now,
            CurrentPeriodEndedAt = now.AddMonths(1),
            NextAssessmentAt = now.AddMonths(1)
        };

        if (!SubscriptionsByCustomer.ContainsKey(subscription.CustomerId))
        {
            SubscriptionsByCustomer[subscription.CustomerId] = new List<MaxioSubscription>();
        }

        SubscriptionsByCustomer[subscription.CustomerId].Add(created);
        return Task.FromResult(created);
    }
}