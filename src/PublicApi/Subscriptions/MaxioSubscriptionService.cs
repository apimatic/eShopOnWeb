using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.eShopWeb.PublicApi.Maxio.Models;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Orchestrates the subscribe flow. Identity comes from the JWT user name (never from the
/// request body); Maxio references are derived from that identity so both customer creation
/// and enrollment are idempotent even under concurrent double-clicks.
/// </summary>
public sealed class MaxioSubscriptionService : IMaxioSubscriptionService
{
    private const string ReferencePrefix = "eshop:";
    private readonly MaxioClient _maxio;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioClient maxio, ILogger<MaxioSubscriptionService> logger)
    {
        _maxio = maxio;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken ct = default)
    {
        var products = await _maxio.ListProductsAsync(ct);
        return products
            .Where(p => p.ArchivedAt is null && !p.RequireCreditCard)
            .OrderBy(p => p.PriceInCents)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(MapPlan)
            .ToList();
    }

    public async Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle, long? planId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new ArgumentException("An authenticated user is required.", nameof(userName));
        }

        var normalizedUser = userName.Trim().ToLowerInvariant();
        var plans = await _maxio.ListProductsAsync(ct)
            .ConfigureAwait(false);
        // Only plans that can be enrolled without card capture are offered by this flow.
        var activePlans = plans.Where(p => p.ArchivedAt is null && !p.RequireCreditCard).ToList();

        var plan = ResolvePlan(activePlans, planHandle, planId);
        var customerReference = CustomerReference(normalizedUser);
        var subscriptionReference = $"{customerReference}:subscription:{plan.Handle}";

        // Maxio rejects a second subscription with the same reference (HTTP 422), so the
        // deterministic reference is the idempotency key. Check first for the fast path.
        var existing = await _maxio.FindSubscriptionByReferenceAsync(subscriptionReference, ct);
        if (existing is not null)
        {
            return await MapSubscriptionAsync(existing, ct);
        }

        var customer = await EnsureCustomerAsync(customerReference, userName, ct);

        MaxioSubscription subscription;
        try
        {
            subscription = await _maxio.CreateSubscriptionAsync(customer.Id, plan.Handle, subscriptionReference, ct);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // Two simultaneous requests can both miss the lookup above. Maxio's unique
            // reference constraint settles the race; read back the winning subscription.
            var winner = await _maxio.FindSubscriptionByReferenceAsync(subscriptionReference, ct);
            if (winner is null)
            {
                throw;
            }

            _logger.LogInformation("Reused existing Maxio subscription {SubscriptionId} after a concurrent subscribe request.", winner.Id);
            subscription = winner;
        }

        return await MapSubscriptionAsync(subscription, ct);
    }

    public async Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(string userName,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new ArgumentException("An authenticated user is required.", nameof(userName));
        }

        var customer = await _maxio.FindCustomerByReferenceAsync(
            CustomerReference(userName.Trim().ToLowerInvariant()), ct);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var subscriptions = await _maxio.ListSubscriptionsByCustomerAsync(customer.Id, ct);
        return subscriptions
            .OrderByDescending(s => s.CreatedAt)
            .Select(s => MapSubscription(s))
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(string reference, string userName,
        CancellationToken ct)
    {
        var customer = await _maxio.FindCustomerByReferenceAsync(reference, ct);
        if (customer is not null)
        {
            return customer;
        }

        var email = userName.Trim();
        var localPart = email.Split('@')[0];
        var nameParts = localPart.Split(new[] { '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
        var firstName = nameParts.Length > 0 ? nameParts[0] : "eShop";
        var lastName = nameParts.Length > 1 ? string.Join(" ", nameParts.Skip(1)) : "Subscriber";

        try
        {
            return await _maxio.CreateCustomerAsync(reference, firstName, lastName, email, ct);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity && ex.IsReferenceConflict)
        {
            var winner = await _maxio.FindCustomerByReferenceAsync(reference, ct);
            if (winner is not null)
            {
                return winner;
            }

            throw;
        }
    }

    private static MaxioProduct ResolvePlan(IReadOnlyList<MaxioProduct> plans, string? planHandle, long? planId)
    {
        MaxioProduct? plan = null;
        if (!string.IsNullOrWhiteSpace(planHandle))
        {
            plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase));
        }
        else if (planId.HasValue)
        {
            plan = plans.FirstOrDefault(p => p.Id == planId.Value);
        }
        else
        {
            // Highest-priced active plan in the configured family is the default target.
            // Deriving it from the catalog keeps the build portable across Maxio sites.
            plan = plans.OrderByDescending(p => p.PriceInCents).FirstOrDefault();
        }

        return plan ?? throw new SubscriptionPlanNotFoundException(planHandle ?? planId?.ToString() ?? "default");
    }

    private async Task<SubscriptionDto> MapSubscriptionAsync(MaxioSubscription subscription, CancellationToken ct)
    {
        // The read endpoint is the only one that returns current_billing_amount_in_cents.
        if (subscription.CurrentBillingAmountInCents is null)
        {
            try
            {
                subscription = await _maxio.ReadSubscriptionAsync(subscription.Id, ct);
            }
            catch (MaxioApiException ex)
            {
                _logger.LogWarning(ex, "Could not read enriched Maxio subscription {SubscriptionId}; using create response.", subscription.Id);
            }
        }

        return MapSubscription(subscription);
    }

    private static SubscriptionDto MapSubscription(MaxioSubscription subscription)
    {
        var price = subscription.CurrentBillingAmountInCents ?? subscription.ProductPriceInCents;
        return new SubscriptionDto
        {
            Id = subscription.Id,
            Reference = subscription.Reference ?? string.Empty,
            PlanHandle = subscription.Product?.Handle ?? string.Empty,
            PlanName = subscription.Product?.Name ?? string.Empty,
            PriceCents = price,
            State = subscription.State,
            NextBillingAt = subscription.NextBillingAt ?? subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt,
            StartedAt = subscription.CreatedAt
        };
    }

    private static SubscriptionPlanDto MapPlan(MaxioProduct product) => new()
    {
        Id = product.Id,
        Handle = product.Handle,
        Name = product.Name,
        Description = product.Description,
        PriceCents = product.PriceInCents,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit,
        RequiresPaymentMethod = product.RequireCreditCard
    };

    private static string CustomerReference(string normalizedUserName) => $"{ReferencePrefix}{normalizedUserName}";
}
