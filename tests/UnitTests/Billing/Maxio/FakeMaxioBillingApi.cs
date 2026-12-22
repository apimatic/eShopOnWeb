using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

namespace Microsoft.eShopWeb.UnitTests.Billing.Maxio;

/// <summary>
/// In-memory <see cref="IMaxioBillingApi"/> that mimics the Maxio semantics the
/// subscription billing service relies on: one customer per reference, duplicate
/// rejection via uniqueness tokens, and list/create of subscriptions.
/// </summary>
public class FakeMaxioBillingApi : IMaxioBillingApi
{
    private int _customerCounter;
    private int _subscriptionCounter;

    public Dictionary<string, MaxioCustomer> CustomersByReference { get; } = new(StringComparer.Ordinal);

    public List<MaxioSubscription> Subscriptions { get; } = new();

    public List<MaxioProduct> Products { get; } = new();

    public List<string> Calls { get; } = new();

    public List<MaxioCustomerCreateRequest> CreatedCustomers { get; } = new();

    public List<(MaxioSubscriptionCreateRequest Request, string? UniquenessToken)> CreatedSubscriptions { get; } = new();

    /// <summary>
    /// When set, the first N ListCustomerSubscriptionsAsync calls return an empty list
    /// instead of <see cref="Subscriptions"/> (used to simulate a racing request's view
    /// that has not committed yet).
    /// </summary>
    public int EmptyListsForFirstNCalls { get; set; }

    private int _listCallCount;

    /// <summary>
    /// When true, the next CreateCustomerAsync throws a 422 (reference already taken).
    /// </summary>
    public bool FailNextCustomerCreateWithDuplicateReference { get; set; }

    /// <summary>
    /// When set, this customer is registered under the requested reference just before a
    /// duplicate-reference 422 is thrown — simulating the race winner becoming visible.
    /// </summary>
    public MaxioCustomer? CustomerAppearingOnDuplicateReference { get; set; }

    /// <summary>
    /// When set, the next N CreateSubscriptionAsync calls throw 409 (duplicate submission)
    /// without creating anything.
    /// </summary>
    public int RejectNextSubscriptionCreatesWithDuplicate { get; set; }

    public Task<MaxioCustomer?> LookupCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        Calls.Add($"lookup:{reference}");
        return Task.FromResult(CustomersByReference.TryGetValue(reference, out var customer) ? customer : null);
    }

    public Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerCreateRequest request, CancellationToken cancellationToken = default)
    {
        Calls.Add("create-customer");
        CreatedCustomers.Add(request);

        if (FailNextCustomerCreateWithDuplicateReference)
        {
            FailNextCustomerCreateWithDuplicateReference = false;

            if (CustomerAppearingOnDuplicateReference is not null && request.Reference is not null)
            {
                CustomersByReference[request.Reference] = CustomerAppearingOnDuplicateReference;
            }

            throw new MaxioApiException(
                422,
                new[] { "Reference: must be unique - that value has been taken." },
                "Maxio API request failed with status 422.");
        }

        var customer = new MaxioCustomer
        {
            Id = ++_customerCounter,
            Reference = request.Reference,
            FirstName = request.FirstName,
            LastName = request.LastName,
            Email = request.Email,
            Organization = request.Organization,
        };

        if (request.Reference is not null)
        {
            CustomersByReference[request.Reference] = customer;
        }

        return Task.FromResult(customer);
    }

    public Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default)
    {
        Calls.Add("list-subscriptions");
        _listCallCount++;

        var result = _listCallCount <= EmptyListsForFirstNCalls
            ? new List<MaxioSubscription>()
            : Subscriptions;
        return Task.FromResult<IReadOnlyList<MaxioSubscription>>(result.ToList());
    }

    public Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionCreateRequest request, string? uniquenessToken, CancellationToken cancellationToken = default)
    {
        Calls.Add("create-subscription");
        CreatedSubscriptions.Add((request, uniquenessToken));

        if (RejectNextSubscriptionCreatesWithDuplicate > 0)
        {
            RejectNextSubscriptionCreatesWithDuplicate--;
            throw new MaxioDuplicateSubmissionException(
                new[] { "DuplicatePrevention::DuplicateSubmissionError" },
                "Maxio API request failed with status 409.");
        }

        var subscription = new MaxioSubscription
        {
            Id = ++_subscriptionCounter,
            State = "active",
            ProductPriceInCents = 29900,
            CurrentPeriodEndsAt = DateTimeOffset.UtcNow.AddDays(30),
            Product = new MaxioProduct
            {
                Id = 1,
                Handle = request.ProductHandle,
                Name = request.ProductHandle,
                Interval = 1,
                IntervalUnit = "month",
            },
            Customer = CustomersByReference.Values.FirstOrDefault(c => c.Id == request.CustomerId),
        };

        Subscriptions.Add(subscription);
        return Task.FromResult(subscription);
    }

    public Task<IReadOnlyList<MaxioProduct>> ListProductsForFamilyAsync(string productFamilyHandle, CancellationToken cancellationToken = default)
    {
        Calls.Add($"list-products:{productFamilyHandle}");
        return Task.FromResult<IReadOnlyList<MaxioProduct>>(Products.ToList());
    }
}