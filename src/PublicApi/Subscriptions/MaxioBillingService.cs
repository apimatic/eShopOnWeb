using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Orchestrates the subscribe flow against Maxio, which remains the system of record.
/// The eShopOnWeb user id is mapped to a Maxio customer <c>reference</c>, so the mapping
/// survives application restarts and does not need a local database table.
/// </summary>
public interface IMaxioBillingService
{
    Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken cancellationToken = default);

    Task<SubscribeResult> SubscribeAsync(SubscriptionUserContext user, string planHandle, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(SubscriptionUserContext user, CancellationToken cancellationToken = default);
}

public sealed class MaxioBillingService : IMaxioBillingService
{
    private const string CustomerReferencePrefix = "eshop-user:";
    private const string SubscriptionReferencePrefix = "eshop-sub:";

    private static readonly HashSet<string> EndOfLifeStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "failed_to_create", "trial_ended"
    };

    private readonly MaxioApiClient _client;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioBillingService> _logger;
    private readonly IMemoryCache _cache;

    public MaxioBillingService(
        MaxioApiClient client,
        IOptions<MaxioSettings> options,
        ILogger<MaxioBillingService> logger,
        IMemoryCache cache)
    {
        _client = client;
        _settings = options.Value;
        _logger = logger;
        _cache = cache;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var plans = await GetAvailablePlansAsync(cancellationToken);
        return plans.Select(p => new SubscriptionPlanDto(
                p.Handle,
                p.Name,
                p.Description,
                p.PriceInCents,
                p.PriceInCents / 100m,
                p.Interval,
                p.IntervalUnit))
            .ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(
        SubscriptionUserContext user, string planHandle, CancellationToken cancellationToken = default)
    {
        if (user is null) throw new ArgumentNullException(nameof(user));
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingValidationException("A plan handle is required.");
        if (string.IsNullOrWhiteSpace(user.Id)) throw new BillingUnauthorizedException("The user has no stable identifier.");

        var handle = planHandle.Trim();
        var plans = await GetAvailablePlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => p.Handle.Equals(handle, StringComparison.OrdinalIgnoreCase));
        if (plan is null)
        {
            throw new BillingValidationException($"Plan '{handle}' is not available in the configured product family.");
        }

        var customerReference = CustomerReferencePrefix + user.Id;
        var customer = await EnsureCustomerAsync(customerReference, user, cancellationToken);

        var subscriptionReference = $"{SubscriptionReferencePrefix}{user.Id}:{plan.Handle}";
        var existing = await FindExistingSubscriptionAsync(subscriptionReference, customer.Id, plan.Handle, cancellationToken);
        if (existing is not null)
        {
            _logger.LogInformation("Subscription {SubscriptionId} already exists for user {UserId} and plan {Plan}; returning it.",
                existing.Id, user.Id, plan.Handle);
            return new SubscribeResult(Map(existing), false);
        }

        var uniquenessToken = DeterministicToken("subscription:" + subscriptionReference);
        var paymentCollectionMethod = await GetPaymentCollectionMethodAsync(cancellationToken);
        MaxioSubscription created;
        try
        {
            created = await _client.CreateSubscriptionAsync(new CreateSubscriptionPayload
            {
                ProductId = plan.ProductId,
                CustomerId = customer.Id,
                Reference = subscriptionReference,
                PaymentCollectionMethod = paymentCollectionMethod
            }, uniquenessToken, cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.IsDuplicateSubmission)
        {
            // A 409 means a prior identical request may have succeeded; never blind-retry.
            var reconciled = await _client.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken)
                ?? throw new BillingConflictException("Maxio reported a duplicate subscription but it could not be found. Please retry.");
            return new SubscribeResult(Map(reconciled), false);
        }
        catch (BillingTimeoutException)
        {
            var reconciled = await _client.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken)
                ?? throw new BillingTimeoutException(
                    "The Maxio request timed out and no subscription was found yet. Retry after checking /api/my-subscriptions.");
            return new SubscribeResult(Map(reconciled), false);
        }

        // Verify the authoritative state after creating, as required by the Maxio integration checklist.
        var verified = await _client.FindSubscriptionByIdAsync(created.Id, cancellationToken) ?? created;
        return new SubscribeResult(Map(verified), true);
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(
        SubscriptionUserContext user, CancellationToken cancellationToken = default)
    {
        if (user is null) throw new ArgumentNullException(nameof(user));

        var customer = await _client.FindCustomerByReferenceAsync(CustomerReferencePrefix + user.Id, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions
            .OrderByDescending(s => s.CreatedAt)
            .Select(Map)
            .ToList();
    }

    private async Task<List<PlanCandidate>> GetAvailablePlansAsync(CancellationToken cancellationToken)
    {
        var products = await _client.ListFamilyProductsAsync(_settings.ProductFamilyHandle, cancellationToken);

        // Only plans that can be enrolled without card capture / 3-DS are offered.
        return products
            .Where(p => p.ArchivedAt is null && !p.RequireCreditCard && !string.IsNullOrWhiteSpace(p.Handle))
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(p => new PlanCandidate(
                p.Handle!,
                p.Id,
                p.Name ?? p.Handle!,
                p.Description ?? string.Empty,
                p.PriceInCents,
                p.Interval,
                p.IntervalUnit ?? "month"))
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(
        string reference, SubscriptionUserContext user, CancellationToken cancellationToken)
    {
        var existing = await _client.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var (firstName, lastName) = SplitName(user.DisplayName);
        try
        {
            return await _client.CreateCustomerAsync(new CreateCustomerPayload
            {
                FirstName = firstName,
                LastName = lastName,
                Email = user.Email,
                Reference = reference
            }, DeterministicToken("customer:" + reference), cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.IsDuplicateSubmission)
        {
            // Two concurrent first-time subscribes: the winner created the customer.
            return await _client.FindCustomerByReferenceAsync(reference, cancellationToken)
                ?? throw new BillingConflictException("Maxio reported a duplicate customer but it could not be found. Please retry.");
        }
    }

    private async Task<MaxioSubscription?> FindExistingSubscriptionAsync(
        string reference, long customerId, string planHandle, CancellationToken cancellationToken)
    {
        var byReference = await _client.FindSubscriptionByReferenceAsync(reference, cancellationToken);
        if (byReference is not null && !IsEndOfLife(byReference))
        {
            return byReference;
        }

        // Also catch subscriptions created before this reference scheme (or outside the app)
        // so a double-click can never produce a second active subscription for the same plan.
        var all = await _client.ListCustomerSubscriptionsAsync(customerId, cancellationToken);
        return all
            .Where(s => !IsEndOfLife(s))
            .Where(s => s.Product?.Handle?.Equals(planHandle, StringComparison.OrdinalIgnoreCase) == true)
            .OrderByDescending(s => s.CreatedAt)
            .FirstOrDefault();
    }

    private static SubscriptionDto Map(MaxioSubscription subscription)
    {
        var priceInCents = subscription.ProductPriceInCents != 0
            ? subscription.ProductPriceInCents
            : subscription.Product?.PriceInCents ?? 0;

        return new SubscriptionDto(
            subscription.Id,
            subscription.Customer?.Id ?? subscription.CustomerId ?? 0,
            subscription.State ?? string.Empty,
            subscription.Product?.Handle ?? string.Empty,
            subscription.Product?.Name ?? string.Empty,
            priceInCents,
            priceInCents / 100m,
            subscription.Product?.Interval ?? 0,
            subscription.Product?.IntervalUnit ?? "month",
            subscription.CurrentPeriodEndsAt,
            subscription.NextAssessmentAt,
            subscription.CreatedAt,
            subscription.CanceledAt,
            subscription.Reference ?? string.Empty);
    }

    private static bool IsEndOfLife(MaxioSubscription subscription) =>
        EndOfLifeStates.Contains(subscription.State ?? string.Empty);

    private static (string First, string Last) SplitName(string displayName)
    {
        var localPart = (displayName ?? string.Empty).Split('@')[0];
        var parts = localPart.Split(new[] { '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
        var first = parts.Length > 0 ? parts[0] : "eShop";
        var last = parts.Length > 1 ? string.Join(" ", parts.Skip(1)) : "Shopper";
        return (first, last);
    }

    /// <summary>
    /// Maxio documents "remittance"/"automatic"/"prepaid" for relationship-invoicing sites
    /// and "invoice"/"automatic" for legacy statement sites. Neither mode captures a payment
    /// here, because the offered plans do not require a payment method.
    /// </summary>
    private async Task<string> GetPaymentCollectionMethodAsync(CancellationToken cancellationToken)
    {
        var cacheKey = $"maxio:site-payment-method:{_settings.Subdomain}";
        return await _cache.GetOrCreateAsync(cacheKey, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(1);
            var site = await _client.GetSiteAsync(cancellationToken);
            return site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
        }) ?? "invoice";
    }

    /// <summary>
    /// Builds a stable UUID-shaped token so a retry (or a double-click) reuses the same
    /// duplicate-prevention key instead of creating a second money-moving resource.
    /// </summary>
    private string DeterministicToken(string seed)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(_settings.Subdomain + "|" + seed));
        var bytes = hash.AsSpan(0, 16).ToArray();
        bytes[6] = (byte)((bytes[6] & 0x0f) | 0x50); // UUID version 5
        bytes[8] = (byte)((bytes[8] & 0x3f) | 0x80); // RFC 4122 variant
        return new Guid(bytes).ToString();
    }
}
