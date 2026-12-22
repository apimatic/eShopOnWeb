using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Maxio;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// In-memory <see cref="IMaxioBillingClient"/> for endpoint tests. Mimics Maxio's
/// reference-uniqueness semantics (422 on duplicate reference) so the idempotency
/// behaviour of the subscribe flow is exercised end to end.
/// </summary>
internal sealed class FakeMaxioBillingClient : IMaxioBillingClient
{
    public List<MaxioProduct> Products { get; } = new();

    public List<MaxioComponent> Components { get; } = new();

    public Dictionary<string, MaxioCustomer> CustomersByReference { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, MaxioSubscription> SubscriptionsByReference { get; } = new(StringComparer.Ordinal);

    public List<string> CreatedCustomerReferences { get; } = new();

    public List<MaxioSubscriptionDraft> CreatedSubscriptions { get; } = new();

    public int ListProductsCalls;

    public int ListComponentsCalls;

    private long _nextCustomerId = 1000;

    private long _nextSubscriptionId = 5000;

    public Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(CustomersByReference.TryGetValue(reference, out var customer) ? customer : null);
    }

    public Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerDraft draft, CancellationToken cancellationToken = default)
    {
        if (CustomersByReference.ContainsKey(draft.Reference))
        {
            throw new MaxioApiException(422, new[] { "Reference: must be unique - that value has been taken." });
        }

        var customer = new MaxioCustomer
        {
            Id = Interlocked.Increment(ref _nextCustomerId),
            Reference = draft.Reference,
            Email = draft.Email,
            FirstName = draft.FirstName,
            LastName = draft.LastName,
            Organization = draft.Organization,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        CustomersByReference[draft.Reference] = customer;
        CreatedCustomerReferences.Add(draft.Reference);

        return Task.FromResult(customer);
    }

    public async Task<MaxioCustomer> EnsureCustomerAsync(MaxioCustomerDraft draft, CancellationToken cancellationToken = default)
    {
        var existing = await FindCustomerByReferenceAsync(draft.Reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        try
        {
            return await CreateCustomerAsync(draft, cancellationToken);
        }
        catch (MaxioApiException)
        {
            var raced = await FindCustomerByReferenceAsync(draft.Reference, cancellationToken);
            if (raced is not null)
            {
                return raced;
            }

            throw;
        }
    }

    public Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(string productFamilyIdOrHandle, CancellationToken cancellationToken = default)
    {
        ListProductsCalls++;
        return Task.FromResult<IReadOnlyList<MaxioProduct>>(Products);
    }

    public Task<IReadOnlyList<MaxioComponent>> ListComponentsAsync(string productFamilyIdOrHandle, CancellationToken cancellationToken = default)
    {
        ListComponentsCalls++;
        return Task.FromResult<IReadOnlyList<MaxioComponent>>(Components);
    }

    public Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(SubscriptionsByReference.TryGetValue(reference, out var subscription) ? subscription : null);
    }

    public Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionDraft draft, CancellationToken cancellationToken = default)
    {
        if (SubscriptionsByReference.ContainsKey(draft.Reference))
        {
            throw new MaxioApiException(422, new[] { "Reference: must be unique - that value has been taken." });
        }

        var product = Products.FirstOrDefault(p => string.Equals(p.Handle, draft.ProductHandle, StringComparison.Ordinal));

        var subscription = new MaxioSubscription
        {
            Id = Interlocked.Increment(ref _nextSubscriptionId),
            State = "active",
            Reference = draft.Reference,
            ProductPriceInCents = product?.PriceInCents,
            Currency = "USD",
            PaymentCollectionMethod = draft.PaymentCollectionMethod,
            CreatedAt = DateTimeOffset.UtcNow,
            ActivatedAt = DateTimeOffset.UtcNow,
            NextAssessmentAt = DateTimeOffset.UtcNow.AddDays(30),
            Customer = CustomersByReference.Values.FirstOrDefault(c => c.Id == draft.CustomerId),
            Product = product is null
                ? null
                : new MaxioSubscriptionProduct
                {
                    Id = product.Id,
                    Name = product.Name,
                    Handle = product.Handle,
                    PriceInCents = product.PriceInCents,
                    Interval = product.Interval,
                    IntervalUnit = product.IntervalUnit,
                },
        };

        SubscriptionsByReference[draft.Reference] = subscription;
        CreatedSubscriptions.Add(draft);

        return Task.FromResult(subscription);
    }

    public Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        return Task.FromResult<IReadOnlyList<MaxioSubscription>>(
            SubscriptionsByReference.Values.Where(s => s.Customer?.Id == customerId).ToList());
    }

    // --- Fixture helpers ---

    public static FakeMaxioBillingClient WithStandardCatalog()
    {
        var fake = new FakeMaxioBillingClient();

        fake.Products.Add(new MaxioProduct
        {
            Id = 7130995,
            Name = "Pro Plan",
            Handle = "eshop-pro",
            Description = "Pro monthly plan",
            PriceInCents = 29900,
            Interval = 1,
            IntervalUnit = "month",
            Taxable = false,
            RequireCreditCard = false,
        });

        fake.Products.Add(new MaxioProduct
        {
            Id = 7130996,
            Name = "Basic Plan",
            Handle = "basic-plan",
            Description = "Basic monthly plan",
            PriceInCents = 2900,
            Interval = 1,
            IntervalUnit = "month",
            Taxable = false,
            RequireCreditCard = false,
        });

        fake.Products.Add(new MaxioProduct
        {
            Id = 7130997,
            Name = "Retired Plan",
            Handle = "retired-plan",
            PriceInCents = 1000,
            Interval = 1,
            IntervalUnit = "month",
            ArchivedAt = DateTimeOffset.UtcNow.AddDays(-1),
        });

        fake.Components.Add(new MaxioComponent
        {
            Id = 3062732,
            Name = "API Calls",
            Handle = "api-call",
            Kind = "metered_component",
            PricingScheme = "per_unit",
            UnitName = "api call",
            UnitPrice = "0.01",
            Taxable = false,
            Archived = false,
        });

        return fake;
    }
}