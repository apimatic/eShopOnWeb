using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Maxio;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

/// <summary>
/// An in-memory stand-in for the Maxio API, so the subscription flow's idempotency rules can be
/// tested without credentials or network access. It mirrors the two behaviours the flow relies on:
/// customer references are unique, and a replayed uniqueness token is rejected with 409.
/// </summary>
internal sealed class FakeMaxioClient : IMaxioClient
{
    public List<MaxioPlan> Plans { get; } = new();

    public Dictionary<string, MaxioCustomer> Customers { get; } = new();

    public List<MaxioSubscription> Subscriptions { get; } = new();

    public List<string> SeenUniquenessTokens { get; } = new();

    public int CreateCustomerCalls { get; private set; }

    public int CreateSubscriptionCalls { get; private set; }

    /// <summary>When set, the next create calls fail with this exception before any state changes.</summary>
    public MaxioApiException? NextCreateCustomerFailure { get; set; }

    public MaxioApiException? NextCreateSubscriptionFailure { get; set; }

    /// <summary>
    /// Makes the next subscription listing come back empty, standing in for a caller that cannot
    /// yet see the subscription a concurrent request is creating.
    /// </summary>
    public bool HideSubscriptionsOnNextList { get; set; }

    /// <summary>
    /// Makes the next customer lookup come back empty, standing in for a customer another request
    /// creates between this caller's lookup and its create.
    /// </summary>
    public bool HideCustomerOnNextLookup { get; set; }

    public Task<IReadOnlyList<MaxioPlan>> GetPlansAsync(string productFamilyReference, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<MaxioPlan>>(Plans.ToList());

    public Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        if (HideCustomerOnNextLookup)
        {
            HideCustomerOnNextLookup = false;
            return Task.FromResult<MaxioCustomer?>(null);
        }

        return Task.FromResult(Customers.TryGetValue(reference, out var customer) ? customer : null);
    }

    public Task<MaxioCustomer> CreateCustomerAsync(CustomerDraft draft, string uniquenessToken, CancellationToken cancellationToken = default)
    {
        SeenUniquenessTokens.Add(uniquenessToken);
        CreateCustomerCalls++;

        if (NextCreateCustomerFailure is not null)
        {
            var failure = NextCreateCustomerFailure;
            NextCreateCustomerFailure = null;
            throw failure;
        }

        if (Customers.ContainsKey(draft.Reference))
        {
            throw new MaxioApiException(HttpStatusCode.UnprocessableEntity, "POST", "/customers.json",
                new[] { "Reference has already been taken" });
        }

        var customer = new MaxioCustomer
        {
            Id = 1000 + Customers.Count,
            Reference = draft.Reference,
            Email = draft.Email,
            FirstName = draft.FirstName,
            LastName = draft.LastName,
        };

        Customers[draft.Reference] = customer;
        return Task.FromResult(customer);
    }

    public Task<IReadOnlyList<MaxioSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        if (HideSubscriptionsOnNextList)
        {
            HideSubscriptionsOnNextList = false;
            return Task.FromResult<IReadOnlyList<MaxioSubscription>>(new List<MaxioSubscription>());
        }

        return Task.FromResult<IReadOnlyList<MaxioSubscription>>(
            Subscriptions.Where(subscription => subscription.Customer?.Id == customerId).ToList());
    }

    public Task<MaxioSubscription> CreateSubscriptionAsync(SubscriptionDraft draft, string uniquenessToken, CancellationToken cancellationToken = default)
    {
        SeenUniquenessTokens.Add(uniquenessToken);
        CreateSubscriptionCalls++;

        if (NextCreateSubscriptionFailure is not null)
        {
            var failure = NextCreateSubscriptionFailure;
            NextCreateSubscriptionFailure = null;
            throw failure;
        }

        if (SeenUniquenessTokens.Take(SeenUniquenessTokens.Count - 1).Contains(uniquenessToken))
        {
            throw new MaxioApiException(HttpStatusCode.Conflict, "POST", "/subscriptions.json",
                new[] { "DuplicatePrevention::DuplicateSubmissionError" });
        }

        if (!Customers.TryGetValue(draft.CustomerReference, out var customer))
        {
            throw new MaxioApiException(HttpStatusCode.UnprocessableEntity, "POST", "/subscriptions.json",
                new[] { "A Customer must be specified for the subscription to be valid." });
        }

        var subscription = new MaxioSubscription
        {
            Id = 90000 + Subscriptions.Count,
            State = "active",
            Reference = draft.Reference,
            Currency = "USD",
            ProductPriceInCents = Plans.FirstOrDefault(plan => plan.Handle == draft.ProductHandle)?.PriceInCents ?? 0,
            Product = Plans.FirstOrDefault(plan => plan.Handle == draft.ProductHandle),
            Customer = customer,
        };

        Subscriptions.Add(subscription);
        return Task.FromResult(subscription);
    }
}