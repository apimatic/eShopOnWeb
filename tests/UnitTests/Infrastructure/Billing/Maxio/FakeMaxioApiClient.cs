using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio.Dto;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing.Maxio;

/// <summary>
/// In-memory fake of <see cref="IMaxioApiClient"/> that emulates the Maxio behaviors the
/// billing service relies on: reference-uniqueness (422 on duplicate create), 404-style
/// lookup misses, and per-customer subscription listings.
/// </summary>
public class FakeMaxioApiClient : IMaxioApiClient
{
    public List<MaxioProduct> FamilyProducts { get; } = new();
    public Dictionary<string, MaxioCustomer> Customers { get; } = new(StringComparer.Ordinal);
    public Dictionary<long, List<MaxioSubscription>> Subscriptions { get; } = new();

    /// <summary>When set, CreateCustomerAsync throws this exception (and optionally lets a
    /// "concurrent winner" customer appear, emulating a duplicate-reference race).</summary>
    public MaxioApiException? CustomerCreateException { get; set; }
    public MaxioCustomer? CustomerToAppearAfterConflict { get; set; }

    /// <summary>
    /// Emulates a Maxio site that cannot capture a payment method at signup: creating a
    /// subscription without an explicit payment_collection_method fails with the
    /// "No payment method was on file" 422 (remittance signups still succeed).
    /// </summary>
    public bool SiteRequiresPaymentMethodAtSignup { get; set; } = true;

    public int ListFamilyProductsCalls;
    public int FindCustomerCalls;
    public int CreateCustomerCalls;
    public int ListCustomerSubscriptionsCalls;
    public int CreateSubscriptionCalls;

    public MaxioCreateCustomer? LastCreateCustomer;
    public MaxioCreateSubscription? LastCreateSubscription;

    private long _nextCustomerId = 1000;
    private long _nextSubscriptionId = 5000;

    public Task<IReadOnlyList<MaxioProduct>> ListFamilyProductsAsync(string familyIdOrHandle, CancellationToken cancellationToken = default)
    {
        ListFamilyProductsCalls++;
        return Task.FromResult<IReadOnlyList<MaxioProduct>>(FamilyProducts);
    }

    public Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        FindCustomerCalls++;
        return Task.FromResult(Customers.TryGetValue(reference, out var customer) ? customer : null);
    }

    public Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken = default)
    {
        CreateCustomerCalls++;
        LastCreateCustomer = customer;

        if (CustomerCreateException is not null)
        {
            if (CustomerToAppearAfterConflict is not null)
            {
                Customers[customer.Reference] = CustomerToAppearAfterConflict;
            }

            throw CustomerCreateException;
        }

        if (Customers.ContainsKey(customer.Reference))
        {
            throw new MaxioApiException(HttpStatusCode.UnprocessableEntity, new[] { "Reference: has already been taken." });
        }

        var created = new MaxioCustomer
        {
            Id = _nextCustomerId++,
            Reference = customer.Reference,
            FirstName = customer.FirstName,
            LastName = customer.LastName,
            Email = customer.Email
        };

        Customers[customer.Reference] = created;
        return Task.FromResult(created);
    }

    public Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        ListCustomerSubscriptionsCalls++;
        return Task.FromResult<IReadOnlyList<MaxioSubscription>>(
            Subscriptions.TryGetValue(customerId, out var subscriptions) ? subscriptions : new List<MaxioSubscription>());
    }

    public Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscription subscription, CancellationToken cancellationToken = default)
    {
        CreateSubscriptionCalls++;
        LastCreateSubscription = subscription;

        if (subscription.CustomerId is null)
        {
            throw new MaxioApiException(HttpStatusCode.UnprocessableEntity, new[] { "Customer: cannot be blank." });
        }

        if (SiteRequiresPaymentMethodAtSignup && subscription.PaymentCollectionMethod is null)
        {
            throw new MaxioApiException(HttpStatusCode.UnprocessableEntity,
                new[] { "No payment method was on file for the $299.00 balance" });
        }

        var customer = Customers.Values.FirstOrDefault(c => c.Id == subscription.CustomerId.Value);

        var created = new MaxioSubscription
        {
            Id = _nextSubscriptionId++,
            State = "active",
            ProductPriceInCents = 29900,
            CreatedAt = new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero),
            CurrentPeriodStartedAt = new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero),
            CurrentPeriodEndsAt = new DateTimeOffset(2027, 1, 23, 12, 0, 0, TimeSpan.Zero),
            Product = new MaxioProduct
            {
                Id = 7126957,
                Handle = subscription.ProductHandle ?? "unknown",
                Name = "Pro Plan",
                Interval = 1,
                IntervalUnit = "month"
            },
            Customer = customer
        };

        if (subscription.CustomerId.HasValue)
        {
            if (!Subscriptions.TryGetValue(subscription.CustomerId.Value, out var list))
            {
                list = new List<MaxioSubscription>();
                Subscriptions[subscription.CustomerId.Value] = list;
            }

            list.Add(created);
        }

        return Task.FromResult(created);
    }
}