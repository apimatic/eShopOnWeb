using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioBillingService : IMaxioBillingService
{
    private static readonly TimeSpan PlansCacheDuration = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SiteCacheDuration = TimeSpan.FromMinutes(10);

    // States in which a subscription is still occupying the plan and must not be duplicated.
    private static readonly HashSet<string> LiveStates = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "active",
        "trialing",
        "assessing",
        "pending",
        "paused",
        "past_due",
        "soft_failure",
        "unpaid",
        "on_hold",
        "awaiting_signup"
    };

    private readonly IMaxioClient _client;
    private readonly IMemoryCache _cache;
    private readonly IKeyedAsyncLock _keyedLock;
    private readonly IOptions<MaxioOptions> _options;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(
        IMaxioClient client,
        IMemoryCache cache,
        IKeyedAsyncLock keyedLock,
        IOptions<MaxioOptions> options,
        ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _cache = cache;
        _keyedLock = keyedLock;
        _options = options;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var familyHandle = _options.Value.ProductFamilyHandle;
        if (string.IsNullOrWhiteSpace(familyHandle))
        {
            throw new MaxioConfigurationException("Maxio:ProductFamilyHandle is not configured.");
        }

        var cacheKey = $"maxio:plans:{familyHandle}";
        if (_cache.TryGetValue(cacheKey, out IReadOnlyList<SubscriptionPlan>? cachedPlans) && cachedPlans != null)
        {
            return cachedPlans;
        }

        var site = await GetSiteAsync(cancellationToken);
        var products = await _client.GetProductsAsync(familyHandle, cancellationToken);

        var plans = products
            .Where(product => product.ArchivedAt == null && !string.IsNullOrWhiteSpace(product.Handle))
            .Select(product => new SubscriptionPlan(
                product.Handle!,
                product.Name ?? product.Handle!,
                product.Description ?? string.Empty,
                product.PriceInCents,
                site.Currency ?? string.Empty,
                product.Interval,
                product.IntervalUnit ?? string.Empty,
                product.RequireCreditCard,
                IsDefault: false))
            .OrderBy(plan => plan.PriceInCents)
            .ThenBy(plan => plan.Handle, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var defaultPlan = SelectDefaultPlan(plans);
        if (defaultPlan != null)
        {
            plans = plans
                .Select(plan => plan with { IsDefault = string.Equals(plan.Handle, defaultPlan.Handle, StringComparison.OrdinalIgnoreCase) })
                .ToList();
        }

        _cache.Set(cacheKey, (IReadOnlyList<SubscriptionPlan>)plans, PlansCacheDuration);
        return plans;
    }

    public async Task<IReadOnlyList<CustomerSubscription>> GetSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await _client.FindCustomerByReferenceAsync(CustomerReference(userId), cancellationToken);
        if (customer == null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _client.GetCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions
            .Select(subscription => MapSubscription(subscription))
            .OrderByDescending(subscription => subscription.CreatedAt ?? DateTimeOffset.MinValue)
            .ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(BillingCustomerInfo customer, string? planHandle, CancellationToken cancellationToken)
    {
        using var _ = await _keyedLock.AcquireAsync(customer.UserId, cancellationToken);

        var plans = await GetPlansAsync(cancellationToken);
        var plan = ResolvePlan(plans, planHandle);
        var maxioCustomer = await EnsureCustomerAsync(customer, cancellationToken);
        var subscriptions = await _client.GetCustomerSubscriptionsAsync(maxioCustomer.Id, cancellationToken);
        var subscriptionReference = SubscriptionReference(customer.UserId, plan.Handle);

        var existing = FindLiveSubscription(subscriptions, subscriptionReference, plan.Handle);
        if (existing != null)
        {
            _logger.LogInformation(
                "User {UserId} is already subscribed to {PlanHandle}; returning Maxio subscription {SubscriptionId}",
                customer.UserId,
                plan.Handle,
                existing.Id);

            return new SubscribeResult(MapSubscription(existing, plan), AlreadySubscribed: true);
        }

        var site = await GetSiteAsync(cancellationToken);
        var input = new MaxioSubscriptionInput
        {
            ProductHandle = plan.Handle,
            CustomerId = maxioCustomer.Id,
            Reference = subscriptionReference,
            PaymentCollectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice"
        };

        // The uniqueness token is stable for the same (user, plan, current subscription count).
        // Concurrent duplicate submissions therefore collide with a 409 instead of creating
        // a second subscription, while a later deliberate re-subscribe gets a fresh token.
        var uniquenessToken = CreateUniquenessToken(customer.UserId, plan.Handle, subscriptions.Count);

        try
        {
            var created = await _client.CreateSubscriptionAsync(input, uniquenessToken, cancellationToken);
            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} for user {UserId} on plan {PlanHandle}",
                created.Id,
                customer.UserId,
                plan.Handle);

            return new SubscribeResult(MapSubscription(created, plan), AlreadySubscribed: false);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            // Another request won the race. Return the subscription it created.
            var afterConflict = await _client.GetCustomerSubscriptionsAsync(maxioCustomer.Id, cancellationToken);
            var raced = FindLiveSubscription(afterConflict, subscriptionReference, plan.Handle);
            if (raced != null)
            {
                return new SubscribeResult(MapSubscription(raced, plan), AlreadySubscribed: true);
            }

            throw;
        }
    }

    private async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        const string cacheKey = "maxio:site";
        if (_cache.TryGetValue(cacheKey, out MaxioSite? cachedSite) && cachedSite != null)
        {
            return cachedSite;
        }

        var site = await _client.GetSiteAsync(cancellationToken);
        _cache.Set(cacheKey, site, SiteCacheDuration);
        return site;
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(BillingCustomerInfo customer, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(customer.UserId);
        var existing = await _client.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (existing != null)
        {
            return existing;
        }

        var input = new MaxioCustomerInput
        {
            FirstName = customer.FirstName,
            LastName = customer.LastName,
            Email = customer.Email,
            Reference = reference
        };

        try
        {
            var created = await _client.CreateCustomerAsync(input, cancellationToken);
            _logger.LogInformation("Created Maxio customer {CustomerId} for user {UserId}", created.Id, customer.UserId);
            return created;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity || ex.StatusCode == HttpStatusCode.Conflict)
        {
            // A concurrent request may have created the customer after our lookup.
            var raced = await _client.FindCustomerByReferenceAsync(reference, cancellationToken);
            if (raced != null)
            {
                return raced;
            }

            throw;
        }
    }

    private SubscriptionPlan ResolvePlan(IReadOnlyList<SubscriptionPlan> plans, string? planHandle)
    {
        if (plans.Count == 0)
        {
            throw new MaxioPlanNotFoundException("No subscription plans are available in the configured Maxio product family.");
        }

        SubscriptionPlan? plan;
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            plan = plans.FirstOrDefault(candidate => candidate.IsDefault);
        }
        else
        {
            plan = plans.FirstOrDefault(candidate => string.Equals(candidate.Handle, planHandle, StringComparison.OrdinalIgnoreCase));
            if (plan == null)
            {
                throw new MaxioPlanNotFoundException(
                    $"Plan '{planHandle}' was not found in the configured Maxio product family.");
            }
        }

        if (plan == null)
        {
            throw new MaxioPlanNotFoundException("No subscription plans are available in the configured Maxio product family.");
        }

        if (plan.RequiresPaymentMethod)
        {
            throw new MaxioPlanRequiresPaymentMethodException(
                $"Plan '{plan.Handle}' requires a payment method. This integration does not collect payment details.");
        }

        return plan;
    }

    private static SubscriptionPlan? SelectDefaultPlan(IReadOnlyList<SubscriptionPlan> plans)
    {
        // Catalog-driven default: the premium plan that can be subscribed to without a card.
        // On the seeded catalog this resolves to the Pro plan; a different catalog simply
        // yields a different default without any code change.
        return plans
                   .Where(plan => !plan.RequiresPaymentMethod)
                   .OrderByDescending(plan => plan.PriceInCents)
                   .ThenBy(plan => plan.Handle, StringComparer.OrdinalIgnoreCase)
                   .FirstOrDefault()
               ?? plans
                   .OrderByDescending(plan => plan.PriceInCents)
                   .ThenBy(plan => plan.Handle, StringComparer.OrdinalIgnoreCase)
                   .FirstOrDefault();
    }

    private static MaxioSubscription? FindLiveSubscription(
        IReadOnlyList<MaxioSubscription> subscriptions,
        string subscriptionReference,
        string planHandle)
    {
        return subscriptions.FirstOrDefault(subscription =>
            LiveStates.Contains(subscription.State ?? string.Empty)
            && (string.Equals(subscription.Reference, subscriptionReference, StringComparison.OrdinalIgnoreCase)
                || string.Equals(subscription.Product?.Handle, planHandle, StringComparison.OrdinalIgnoreCase)));
    }

    private static CustomerSubscription MapSubscription(MaxioSubscription subscription, SubscriptionPlan? plan = null)
    {
        return new CustomerSubscription(
            subscription.Id,
            subscription.Reference ?? string.Empty,
            subscription.State ?? string.Empty,
            subscription.Product?.Handle ?? plan?.Handle ?? string.Empty,
            subscription.Product?.Name ?? plan?.Name ?? string.Empty,
            subscription.ProductPriceInCents != 0 ? subscription.ProductPriceInCents : plan?.PriceInCents ?? 0,
            subscription.Currency ?? plan?.Currency ?? string.Empty,
            subscription.Product?.Interval ?? plan?.Interval ?? 0,
            subscription.Product?.IntervalUnit ?? plan?.IntervalUnit ?? string.Empty,
            subscription.CurrentPeriodStartedAt,
            subscription.CurrentPeriodEndsAt,
            subscription.NextAssessmentAt,
            subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt,
            subscription.ActivatedAt,
            subscription.CreatedAt,
            subscription.CancelAtEndOfPeriod ?? false);
    }

    private static string CustomerReference(string userId) => $"eshop-user-{userId}";

    private static string SubscriptionReference(string userId, string planHandle) => $"eshop-sub-{userId}-{planHandle}";

    private static string CreateUniquenessToken(string userId, string planHandle, int existingSubscriptionCount)
    {
        var material = Encoding.UTF8.GetBytes($"{userId}|{planHandle}|{existingSubscriptionCount}");
        var hash = SHA256.HashData(material);
        return new Guid(hash.AsSpan(0, 16)).ToString();
    }
}