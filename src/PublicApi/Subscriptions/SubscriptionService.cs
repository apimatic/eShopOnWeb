using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Specifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Orchestrates the subscribe flow. Maxio is the system of record: the customer
/// reference (derived from the eShopOnWeb user id) is the durable user mapping,
/// and the local UserSubscription table is an idempotency index/cache.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private static readonly string[] ActiveLikeStates =
    {
        "active", "trialing", "assessing", "past_due", "on_hold", "paused",
        "soft_failure", "pending", "awaiting_signup", "unpaid", "suspended"
    };

    // Fixed stripes keep lock bookkeeping bounded even with many shoppers.
    private static readonly SemaphoreSlim[] Gates =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly IMaxioClient _maxio;
    private readonly IRepository<UserSubscription> _subscriptions;
    private readonly IMemoryCache _cache;
    private readonly MaxioOptions _options;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(
        IMaxioClient maxio,
        IRepository<UserSubscription> subscriptions,
        IMemoryCache cache,
        IOptions<MaxioOptions> options,
        ILogger<SubscriptionService> logger)
    {
        _maxio = maxio;
        _subscriptions = subscriptions;
        _cache = cache;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var familyHandle = _options.ProductFamilyHandle;
        if (string.IsNullOrWhiteSpace(familyHandle))
        {
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is not configured.");
        }

        const string cacheKey = "maxio.subscription-plans";
        if (_cache.TryGetValue(cacheKey, out IReadOnlyList<SubscriptionPlanDto>? cached) && cached is not null)
        {
            return cached;
        }

        var family = await _maxio.GetProductFamilyByHandleAsync(familyHandle, cancellationToken);
        if (family is null)
        {
            throw new InvalidOperationException($"Maxio product family '{familyHandle}' was not found.");
        }

        var products = await _maxio.ListProductsInFamilyAsync(family.Id.ToString(), cancellationToken);
        var plans = products
            .Where(p => string.IsNullOrEmpty(p.ArchivedAt))
            .Select(p => new SubscriptionPlanDto
            {
                Id = p.Id,
                Handle = p.Handle ?? string.Empty,
                Name = p.Name ?? p.Handle ?? p.Id.ToString(),
                PriceInCents = p.PriceInCents,
                Price = p.PriceInCents / 100m,
                Interval = p.Interval,
                IntervalUnit = p.IntervalUnit ?? string.Empty,
                PricePointName = p.ProductPricePointName
            })
            .OrderBy(p => p.PriceInCents)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        _cache.Set(cacheKey, plans, TimeSpan.FromSeconds(60));
        return plans;
    }

    public async Task<SubscriptionDto> SubscribeAsync(SubscriptionUser user, string planHandle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new SubscriptionRequestException("A planHandle is required.");
        }

        var gate = GateFor(user.Id, planHandle);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var plan = (await ListPlansAsync(cancellationToken))
                .FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase));
            if (plan is null) throw new SubscriptionPlanNotFoundException(planHandle);

            // Local idempotency index: return the current Maxio state rather than enrolling twice.
            var local = await _subscriptions.FirstOrDefaultAsync(
                new UserSubscriptionByUserAndPlanSpec(user.Id, plan.Handle), cancellationToken);
            if (local is not null)
            {
                var known = await _maxio.GetSubscriptionAsync(local.MaxioSubscriptionId, cancellationToken);
                if (known is not null) return ToDto(known, plan.Handle);
            }

            var reference = SubscriptionReference(user, plan.Handle);
            var customer = await EnsureCustomerAsync(user, cancellationToken);

            // Maxio is authoritative: check this customer's subscriptions so a
            // lost/cleared local index cannot cause a duplicate enrollment.
            var customerSubscriptions = await _maxio.ListSubscriptionsForCustomerAsync(customer.Id, cancellationToken);
            var existing = customerSubscriptions.FirstOrDefault(s => MatchesPlan(s, plan) && IsActiveLike(s.State));
            if (existing is null)
            {
                var byReference = await _maxio.LookupSubscriptionByReferenceAsync(reference, cancellationToken);
                if (byReference is not null && IsActiveLike(byReference.State)) existing = byReference;
            }

            if (existing is not null)
            {
                await PersistAsync(user.Id, plan.Handle, customer.Id, existing.Id, cancellationToken);
                return ToDto(existing, plan.Handle);
            }

            MaxioSubscription created;
            try
            {
                created = await _maxio.CreateSubscriptionAsync(plan.Id, customer.Id, reference, cancellationToken);
            }
            catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                // The request may have succeeded upstream before the error was returned.
                // Resolve by our deterministic subscription reference before surfacing it.
                var raced = await _maxio.LookupSubscriptionByReferenceAsync(reference, cancellationToken);
                if (raced is null) throw;
                created = raced;
            }

            await PersistAsync(user.Id, plan.Handle, customer.Id, created.Id, cancellationToken);
            _logger.LogInformation("Subscribed user {UserId} to plan {PlanHandle} (Maxio subscription {SubscriptionId}).",
                user.Id, plan.Handle, created.Id);
            return ToDto(created, plan.Handle);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(SubscriptionUser user, CancellationToken cancellationToken)
    {
        var customer = await _maxio.LookupCustomerByReferenceAsync(CustomerReference(user), cancellationToken);
        if (customer is null || !string.Equals(customer.Reference, CustomerReference(user), StringComparison.Ordinal))
        {
            return Array.Empty<SubscriptionDto>();
        }

        var subscriptions = await _maxio.ListSubscriptionsForCustomerAsync(customer.Id, cancellationToken);
        var localRecords = await _subscriptions.ListAsync(new UserSubscriptionsByUserSpec(user.Id), cancellationToken);
        var planHandles = localRecords.ToDictionary(r => r.MaxioSubscriptionId, r => r.PlanHandle);

        return subscriptions
            .Select(s => ToDto(s, planHandles.TryGetValue(s.Id, out var handle) ? handle : s.Product?.Handle))
            .OrderByDescending(s => s.StartedAt ?? s.NextBillingDate)
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(SubscriptionUser user, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(user);
        var existing = await _maxio.LookupCustomerByReferenceAsync(reference, cancellationToken);
        // The lookup endpoint can return a near match; only an exact reference is ours.
        if (existing is not null && string.Equals(existing.Reference, reference, StringComparison.Ordinal))
        {
            return existing;
        }

        var firstName = user.UserName.Split('@')[0];
        if (string.IsNullOrWhiteSpace(firstName)) firstName = "eShop";
        if (firstName.Length > 50) firstName = firstName[..50];

        try
        {
            return await _maxio.CreateCustomerAsync(
                reference, user.Email, firstName, "Customer", cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // Another process may have created the customer with the same reference.
            var raced = await _maxio.LookupCustomerByReferenceAsync(reference, cancellationToken);
            if (raced is null || !string.Equals(raced.Reference, reference, StringComparison.Ordinal)) throw;
            return raced;
        }
    }

    private async Task PersistAsync(string userId, string planHandle, int customerId, int subscriptionId, CancellationToken cancellationToken)
    {
        var existing = await _subscriptions.FirstOrDefaultAsync(
            new UserSubscriptionByUserAndPlanSpec(userId, planHandle), cancellationToken);
        if (existing is not null) return;

        try
        {
            await _subscriptions.AddAsync(new UserSubscription(userId, planHandle, customerId, subscriptionId), cancellationToken);
            await _subscriptions.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // A unique-index race means another request already recorded it; Maxio
            // remains authoritative, so there is nothing to repair here.
            _logger.LogInformation("Subscription mapping for user {UserId} and plan {PlanHandle} was already recorded.", userId, planHandle);
        }
    }

    private static bool MatchesPlan(MaxioSubscription subscription, SubscriptionPlanDto plan) =>
        (subscription.Product is not null && subscription.Product.Id == plan.Id) ||
        (!string.IsNullOrEmpty(plan.Handle) &&
         string.Equals(subscription.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase));

    private static bool IsActiveLike(string? state) =>
        !string.IsNullOrEmpty(state) &&
        ActiveLikeStates.Contains(state, StringComparer.OrdinalIgnoreCase);

    // The JWT username is stable across in-memory database restarts (which
    // re-seed Identity with new GUIDs), so it is the durable Maxio reference.
    // The application user id remains the key for the local mapping table.
    private static string CustomerReference(SubscriptionUser user) => $"eshop:{user.UserName}";

    private static string SubscriptionReference(SubscriptionUser user, string planHandle) =>
        $"eshop:{user.UserName}:{planHandle}";

    private static SemaphoreSlim GateFor(string userId, string planHandle)
    {
        var key = $"{userId}:{planHandle}";
        var hash = key.GetHashCode();
        return Gates[(hash & 0x7fffffff) % Gates.Length];
    }

    private static SubscriptionDto ToDto(MaxioSubscription subscription, string? fallbackPlanHandle)
    {
        var priceInCents = subscription.ProductPriceInCents
                           ?? subscription.CurrentBillingAmountInCents
                           ?? subscription.Product?.PriceInCents;
        return new SubscriptionDto
        {
            Id = subscription.Id,
            CustomerId = subscription.Customer?.Id ?? 0,
            PlanHandle = subscription.Product?.Handle ?? fallbackPlanHandle ?? string.Empty,
            PlanName = subscription.Product?.Name,
            State = subscription.State,
            IsActive = IsActiveLike(subscription.State),
            PriceInCents = priceInCents,
            Price = priceInCents / 100m,
            NextBillingDate = subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt,
            Currency = subscription.Currency,
            StartedAt = subscription.ActivatedAt ?? subscription.CreatedAt,
            Reference = subscription.Reference
        };
    }
}
