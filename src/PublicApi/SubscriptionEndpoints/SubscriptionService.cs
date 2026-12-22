using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Maxio;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Default <see cref="ISubscriptionService"/> implementation.
///
/// Idempotency strategy (protects against double-click / double-send):
///  1. The eShopOnWeb user id is used as the Maxio customer "reference".
///     Maxio enforces one customer per reference; a lost create race is resolved
///     by reading the winning customer back.
///  2. Before enrolling, the customer's existing subscriptions are listed; a live
///     subscription to the requested plan is returned as-is.
///  3. Enrollment carries a uniqueness_token, so Maxio itself rejects a duplicate
///     submission of the same request within its 60-minute duplicate window.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private static readonly TimeSpan PlanCacheDuration = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Subscription states that mean "the customer is (still) subscribed".
    /// Anything else (canceled, expired, failed_to_create, trial_ended, ...)
    /// allows a fresh enrollment.
    /// </summary>
    private static readonly HashSet<string> LiveStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "active", "trialing", "pending", "assessing", "paused", "past_due", "on_hold"
    };

    private readonly IMaxioClient _maxioClient;
    private readonly IMemoryCache _cache;
    private readonly MaxioOptions _options;

    public SubscriptionService(IMaxioClient maxioClient, IMemoryCache cache, IOptions<MaxioOptions> options)
    {
        _maxioClient = maxioClient ?? throw new ArgumentNullException(nameof(maxioClient));
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var cacheKey = $"maxio-plans:{_options.ProductFamilyHandle}";
        if (_cache.TryGetValue(cacheKey, out IReadOnlyList<SubscriptionPlanDto>? cached) && cached is not null)
        {
            return cached;
        }

        var maxioPlans = await _maxioClient.GetProductFamilyPlansAsync(cancellationToken);

        var plans = maxioPlans
            .Where(plan => !string.IsNullOrWhiteSpace(plan.Handle))
            .Select(plan => new SubscriptionPlanDto
            {
                Id = plan.Id,
                Handle = plan.Handle!,
                Name = plan.Name ?? plan.Handle!,
                Description = plan.Description,
                PriceInCents = plan.PriceInCents,
                Interval = plan.Interval,
                IntervalUnit = plan.IntervalUnit
            })
            .OrderBy(plan => plan.PriceInCents)
            .ToList();

        _cache.Set(cacheKey, plans, PlanCacheDuration);
        return plans;
    }

    public async Task<SubscriptionDto> SubscribeAsync(string userId, string userEmail, string planHandle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new ArgumentException("A user id is required.", nameof(userId));
        }

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new ArgumentException("A plan handle is required.", nameof(planHandle));
        }

        var plans = await GetPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(candidate =>
            string.Equals(candidate.Handle, planHandle, StringComparison.OrdinalIgnoreCase));

        if (plan is null)
        {
            throw new SubscriptionPlanNotFoundException(planHandle);
        }

        var customer = await _maxioClient.GetCustomerByReferenceAsync(userId, cancellationToken)
                       ?? await _maxioClient.CreateCustomerAsync(CreateCustomer(userId, userEmail), cancellationToken);

        var existingSubscriptions = await _maxioClient.GetCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        var existing = existingSubscriptions.FirstOrDefault(subscription =>
            string.Equals(subscription.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase) &&
            LiveStates.Contains(subscription.State ?? string.Empty));

        if (existing is not null)
        {
            // Already subscribed — idempotent success, no second enrollment.
            return SubscriptionDto.FromMaxio(existing);
        }

        var created = await _maxioClient.CreateSubscriptionAsync(plan.Handle, customer.Id, cancellationToken);
        return SubscriptionDto.FromMaxio(created);
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetSubscriptionsAsync(string userId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new ArgumentException("A user id is required.", nameof(userId));
        }

        var customer = await _maxioClient.GetCustomerByReferenceAsync(userId, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var subscriptions = await _maxioClient.GetCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions
            .Select(SubscriptionDto.FromMaxio)
            .OrderByDescending(subscription => subscription.CreatedAt ?? DateTimeOffset.MinValue)
            .ToList();
    }

    private MaxioCustomerCreate CreateCustomer(string userId, string userEmail)
    {
        // eShopOnWeb identities carry no name; derive a reasonable display name
        // from the email local part. Maxio requires first/last name on customers.
        var localPart = (userEmail ?? string.Empty).Split('@')[0].Trim();
        if (localPart.Length == 0)
        {
            localPart = userId;
        }

        var firstName = char.ToUpperInvariant(localPart[0]) +
                        (localPart.Length > 1 ? localPart.Substring(1) : string.Empty);

        return new MaxioCustomerCreate
        {
            Customer = new MaxioCustomerCreate.MaxioCustomerInput
            {
                Reference = userId,
                Email = string.IsNullOrWhiteSpace(userEmail) ? $"{userId}@eshoponweb.local" : userEmail,
                FirstName = firstName,
                LastName = "Subscriber"
            }
        };
    }
}