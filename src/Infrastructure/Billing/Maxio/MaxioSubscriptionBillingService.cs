using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Subscription billing with Maxio as the system of record. Nothing is stored locally: the customer
/// is found by its reference (the eShopOnWeb user) and subscriptions are read from Maxio.
/// </summary>
public class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    // States from which a subscription will not come back; the plan may be subscribed to again.
    private static readonly HashSet<string> EndedStates = new(StringComparer.Ordinal)
    {
        "canceled", "expired", "failed_to_create", "trial_ended"
    };

    private readonly MaxioClient _client;
    private readonly SubscriberLock _subscriberLock;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(MaxioClient client,
        SubscriberLock subscriberLock,
        IMemoryCache cache,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _subscriberLock = subscriberLock;
        _cache = cache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var products = await _client.ListProductsForConfiguredFamilyAsync(cancellationToken);

        return products
            .Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle))
            .OrderBy(p => p.PriceInCents)
            .ThenBy(p => p.Handle, StringComparer.Ordinal)
            .Select(p => new SubscriptionPlan(p.Handle!, p.Name ?? p.Handle!, p.Description, p.PriceInCents,
                p.Interval, p.IntervalUnit ?? string.Empty, p.RequireCreditCard))
            .ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken = default)
    {
        // Only plans of the configured product family can be subscribed to.
        var plan = (await ListPlansAsync(cancellationToken))
            .FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal))
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        using var _ = await _subscriberLock.AcquireAsync(subscriber.Reference, cancellationToken);

        // From here on, a caller that goes away must not abandon a half-finished write.
        var customer = await EnsureCustomerAsync(subscriber, CancellationToken.None);
        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, CancellationToken.None);

        var existing = FindLive(subscriptions, plan.Handle);
        if (existing is not null)
        {
            return new SubscribeResult(ToSubscription(existing), Created: false);
        }

        var request = new CreateSubscription
        {
            ProductHandle = plan.Handle,
            CustomerId = customer.Id,
            Reference = NextReference(subscriber, plan, subscriptions),
            PaymentCollectionMethod = await ChooseCollectionMethodAsync(plan, CancellationToken.None)
        };

        try
        {
            var created = await _client.CreateSubscriptionAsync(request, CancellationToken.None);
            _logger.LogInformation("Created Maxio subscription {SubscriptionId} to plan {PlanHandle} for customer {CustomerId}",
                created.Id, plan.Handle, customer.Id);
            return new SubscribeResult(ToSubscription(created), Created: true);
        }
        catch (SubscriptionBillingException ex)
        {
            // Another application instance may have won the race (Maxio rejects the reused reference),
            // or the write may have succeeded although its response was lost.
            var current = await TryListAsync(customer.Id);
            var winner = FindLive(current, plan.Handle);
            if (winner is null) throw;

            _logger.LogWarning(ex, "Creating a subscription failed, but customer {CustomerId} already holds subscription {SubscriptionId}",
                customer.Id, winner.Id);
            return new SubscribeResult(ToSubscription(winner), Created: false);
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        var customer = await _client.FindCustomerByReferenceAsync(subscriber.Reference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions
            .OrderByDescending(s => s.CreatedAt)
            .ThenByDescending(s => s.Id)
            .Select(ToSubscription)
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var customer = await _client.FindCustomerByReferenceAsync(subscriber.Reference, cancellationToken);
        if (customer is not null) return customer;

        // eShopOnWeb accounts have no name fields, but Maxio requires them.
        var localPart = subscriber.Email.Split('@')[0];
        try
        {
            customer = await _client.CreateCustomerAsync(new CreateCustomer
            {
                FirstName = localPart.Length > 0 ? localPart : "Shopper",
                LastName = "eShopOnWeb",
                Email = subscriber.Email,
                Reference = subscriber.Reference
            }, cancellationToken);
            _logger.LogInformation("Created Maxio customer {CustomerId}", customer.Id);
            return customer;
        }
        catch (SubscriptionBillingException)
        {
            // A reference is unique in Maxio, so a concurrent create leaves us one to find.
            customer = await _client.FindCustomerByReferenceAsync(subscriber.Reference, cancellationToken);
            if (customer is null) throw;
            return customer;
        }
    }

    private async Task<IReadOnlyList<MaxioSubscription>> TryListAsync(int customerId)
    {
        try
        {
            return await _client.ListCustomerSubscriptionsAsync(customerId, CancellationToken.None);
        }
        catch (SubscriptionBillingException)
        {
            // Let the original failure be reported.
            return Array.Empty<MaxioSubscription>();
        }
    }

    // Deterministic, so that two instances creating the same subscription collide on Maxio's unique reference.
    // The sequence number advances past references already used by earlier, ended subscriptions.
    private static string NextReference(Subscriber subscriber, SubscriptionPlan plan, IReadOnlyList<MaxioSubscription> subscriptions)
    {
        var used = subscriptions.Select(s => s.Reference).ToHashSet(StringComparer.Ordinal);
        var sequence = 1;
        string reference;
        do
        {
            reference = $"eshop:{subscriber.Reference}:{plan.Handle}:{sequence++}";
        } while (used.Contains(reference));

        return reference;
    }

    // This application captures no payment details, so plans that do not require them are billed by
    // invoice. Automatic collection (the default) would reject a paid signup with nothing on file.
    private async Task<string?> ChooseCollectionMethodAsync(SubscriptionPlan plan, CancellationToken cancellationToken)
    {
        if (plan.RequiresPaymentMethod) return null;

        var relationshipInvoicing = await _cache.GetOrCreateAsync("maxio:relationship-invoicing", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(1);
            return (await _client.ReadSiteAsync(cancellationToken)).RelationshipInvoicingEnabled;
        });

        // Per the specification, the legacy Statements architecture calls this "invoice".
        return relationshipInvoicing ? "remittance" : "invoice";
    }

    private static MaxioSubscription? FindLive(IEnumerable<MaxioSubscription> subscriptions, string planHandle) =>
        subscriptions
            .Where(s => string.Equals(s.Product?.Handle, planHandle, StringComparison.Ordinal) && !IsEnded(s.State))
            .OrderByDescending(s => s.CreatedAt)
            .FirstOrDefault();

    private static bool IsEnded(string? state) => state is not null && EndedStates.Contains(state);

    private static CustomerSubscription ToSubscription(MaxioSubscription s)
    {
        var billingStopped = IsEnded(s.State) || s.State == "on_hold";

        return new CustomerSubscription(
            s.Id,
            s.Product?.Handle,
            s.Product?.Name,
            s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0,
            s.Currency,
            s.Product?.Interval,
            s.Product?.IntervalUnit,
            s.State ?? "unknown",
            billingStopped ? null : s.NextAssessmentAt,
            s.CurrentPeriodEndsAt,
            s.CreatedAt);
    }
}
