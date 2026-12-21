using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Application service for the parallel subscription capability. All Maxio interactions go
/// through <see cref="IMaxioClient"/>; identities and plan handles are stable strings so no
/// numeric Maxio IDs are stored by this app.
/// </summary>
public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken);

    Task<SubscriptionDto> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken);

    Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(string userName, CancellationToken cancellationToken);
}

internal sealed class SubscriptionService : ISubscriptionService
{
    private static readonly TimeSpan PlanCacheDuration = TimeSpan.FromMinutes(1);

    private readonly IMaxioClient _maxio;
    private readonly IOptions<MaxioOptions> _options;
    private readonly IMemoryCache _cache;
    private readonly IKeyedSemaphore _keyedSemaphore;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(
        IMaxioClient maxio,
        IOptions<MaxioOptions> options,
        IMemoryCache cache,
        IKeyedSemaphore keyedSemaphore,
        ILogger<SubscriptionService> logger)
    {
        _maxio = maxio;
        _options = options;
        _cache = cache;
        _keyedSemaphore = keyedSemaphore;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var familyHandle = _options.Value.ProductFamilyHandle;
        var cacheKey = $"maxio:plans:{familyHandle}";

        return await _cache.GetOrCreateAsync(cacheKey, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = PlanCacheDuration;

            var family = await _maxio.FindProductFamilyByHandleAsync(familyHandle, cancellationToken);
            if (family is null || !string.IsNullOrEmpty(family.ArchivedAt))
            {
                throw new MaxioCatalogException($"Product family '{familyHandle}' was not found in the Maxio site.");
            }

            var products = await _maxio.ListProductsAsync(cancellationToken);

            // The spec's List Products operation has no product-family filter, so filter on the
            // returned product_family.handle. Hide archived products and plans that need card data,
            // because this flow deliberately does not capture payment details.
            return products
                .Where(p => string.Equals(p.ProductFamily?.Handle, familyHandle, StringComparison.OrdinalIgnoreCase))
                .Where(p => string.IsNullOrEmpty(p.ArchivedAt))
                .Where(p => !string.IsNullOrWhiteSpace(p.Handle))
                .Where(p => !p.RequireCreditCard)
                .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .Select(p => new SubscriptionPlanDto
                {
                    Handle = p.Handle!,
                    Name = p.Name ?? p.Handle!,
                    Description = p.Description,
                    PriceInCents = p.PriceInCents ?? 0,
                    Interval = p.Interval ?? 1,
                    IntervalUnit = p.IntervalUnit ?? "month",
                    ProductFamilyHandle = family.Handle ?? familyHandle,
                    ProductId = p.Id,
                    PricePointHandle = p.ProductPricePointHandle,
                    RequiresPaymentMethod = p.RequireCreditCard
                })
                .ToList();
        }) ?? new List<SubscriptionPlanDto>();
    }

    public async Task<SubscriptionDto> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new ArgumentException("An authenticated user is required.", nameof(userName));
        }

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new ArgumentException("A plan handle is required.", nameof(planHandle));
        }

        var plans = await GetPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (plan is null)
        {
            throw new SubscriptionPlanNotFoundException(planHandle.Trim());
        }

        var user = NormalizeIdentity(userName);
        var customerReference = $"eshopweb:customer:{user}";
        var subscriptionReference = $"eshopweb:subscription:{user}:{plan.Handle}";

        // Serialize the whole ensure-customer + ensure-subscription sequence for this key so a
        // double-click in one process cannot produce duplicate Maxio records.
        using var lease = await _keyedSemaphore.AcquireAsync(subscriptionReference, cancellationToken);

        var customer = await _maxio.FindCustomerByReferenceAsync(customerReference, cancellationToken);
        if (customer is null)
        {
            customer = await _maxio.CreateCustomerAsync(BuildCustomerAttributes(user, customerReference), cancellationToken);
            _logger.LogInformation("Created Maxio customer {CustomerId} for eShopOnWeb user {User}", customer.Id, user);
        }

        // Durable idempotency: look up the deterministic subscription reference before creating.
        var existing = await _maxio.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
        if (existing is null)
        {
            // Defensive second check via the spec's customer subscriptions endpoint; protects
            // against a subscription created by another process with an eventual-consistency lag.
            var customerSubscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
            existing = customerSubscriptions.FirstOrDefault(s =>
                string.Equals(s.Reference, subscriptionReference, StringComparison.OrdinalIgnoreCase));
        }

        if (existing is not null)
        {
            _logger.LogInformation("Returning existing Maxio subscription {SubscriptionId} for {User}/{Plan}",
                existing.Id, user, plan.Handle);
            return MapSubscription(existing, plan);
        }

        var created = await _maxio.CreateSubscriptionAsync(new MaxioCreateSubscriptionAttributes
        {
            CustomerId = customer.Id,
            ProductHandle = plan.Handle,
            Reference = subscriptionReference
        }, cancellationToken);

        _logger.LogInformation("Created Maxio subscription {SubscriptionId} for {User}/{Plan}",
            created.Id, user, plan.Handle);
        return MapSubscription(created, plan);
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(string userName, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new ArgumentException("An authenticated user is required.", nameof(userName));
        }

        var user = NormalizeIdentity(userName);
        var customer = await _maxio.FindCustomerByReferenceAsync($"eshopweb:customer:{user}", cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var subscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        var prefix = $"eshopweb:subscription:{user}:";

        return subscriptions
            .Where(s => s.Reference is not null && s.Reference.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(s => MapSubscription(s, plan: null))
            .ToList();
    }

    private static MaxioCreateCustomerAttributes BuildCustomerAttributes(string user, string reference)
    {
        // The demo identity uses the email address as the user name. Split it into reasonable
        // name fields for Maxio; keep the full address as the email.
        var email = user.Contains('@') ? user : $"{user}@localhost";
        var localPart = email[..email.IndexOf('@')];
        return new MaxioCreateCustomerAttributes
        {
            FirstName = localPart,
            LastName = "eShop Customer",
            Email = email,
            Reference = reference
        };
    }

    private static string NormalizeIdentity(string userName) => userName.Trim().ToLowerInvariant();

    private static SubscriptionDto MapSubscription(MaxioSubscription subscription, SubscriptionPlanDto? plan)
    {
        var product = subscription.Product;
        return new SubscriptionDto
        {
            Id = subscription.Id,
            Reference = subscription.Reference,
            State = subscription.State ?? string.Empty,
            PlanHandle = product?.Handle ?? plan?.Handle ?? string.Empty,
            PlanName = product?.Name ?? plan?.Name ?? string.Empty,
            PriceInCents = subscription.ProductPriceInCents ?? product?.PriceInCents ?? plan?.PriceInCents ?? 0,
            Currency = subscription.Currency,
            Interval = product?.Interval ?? plan?.Interval ?? 1,
            IntervalUnit = product?.IntervalUnit ?? plan?.IntervalUnit ?? "month",
            NextBillingAt = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            ActivatedAt = subscription.ActivatedAt,
            CreatedAt = subscription.CreatedAt,
            CustomerId = subscription.Customer?.Id ?? 0,
            CustomerReference = subscription.Customer?.Reference,
            PaymentCollectionMethod = subscription.PaymentCollectionMethod
        };
    }
}

/// <summary>Raised when a requested plan is not part of the configured Maxio product family.</summary>
public sealed class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException(string planHandle)
        : base($"Subscription plan '{planHandle}' is not available.") { }
}

/// <summary>Raised when the configured Maxio catalog cannot be resolved.</summary>
public sealed class MaxioCatalogException : Exception
{
    public MaxioCatalogException(string message) : base(message) { }
}
