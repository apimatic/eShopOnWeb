using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Orchestrates the subscribe flow against Maxio. All lookups are handle/reference based
/// so numeric IDs may change when the sandbox is re-seeded.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private const string CustomerReferencePrefix = "eshop-onweb:customer:";
    private const string SubscriptionReferencePrefix = "eshop-onweb:subscription:";
    private static readonly TimeSpan PlanCacheDuration = TimeSpan.FromMinutes(5);
    private static readonly HashSet<string> BillableStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "pending", "awaiting_signup", "trialing", "assessing", "active", "soft_failure",
        "past_due", "suspended", "paused", "unpaid", "on_hold"
    };

    private readonly IMaxioClient _client;
    private readonly IOptions<MaxioSettings> _settings;
    private readonly KeyedAsyncLock _operationLock;
    private readonly IMemoryCache _cache;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(
        IMaxioClient client,
        IOptions<MaxioSettings> settings,
        KeyedAsyncLock operationLock,
        IMemoryCache cache,
        ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings;
        _operationLock = operationLock;
        _cache = cache;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken)
    {
        return _cache.GetOrCreateAsync("maxio:subscription-plans", entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = PlanCacheDuration;
            return LoadPlansAsync(cancellationToken);
        })!;
    }

    public async Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(
        string userKey, string productHandle, CancellationToken cancellationToken)
    {
        var plans = await GetPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, productHandle, StringComparison.OrdinalIgnoreCase))
            ?? throw new SubscriptionPlanNotFoundException("The requested subscription plan was not found.");

        // Serialize per shopper: without an idempotency-key header in the spec, two
        // concurrent clicks must not both pass the read-before-create checks.
        using var gate = await _operationLock.AcquireAsync($"{CustomerReferencePrefix}{userKey}", cancellationToken);

        var subscriptionReference = SubscriptionReferencePrefix + userKey + ":" + plan.Handle;
        var existingByReference = await _client.LookupSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
        if (existingByReference is not null)
        {
            return (MapSubscription(existingByReference, plans), false);
        }

        var customer = await EnsureCustomerAsync(userKey, cancellationToken);

        // Guard against a subscription created before the deterministic reference existed.
        var customerSubscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        var existing = customerSubscriptions.FirstOrDefault(s =>
            IsBillable(s.State) && MatchesPlan(s, plan));
        if (existing is not null)
        {
            return (MapSubscription(existing, plans), false);
        }

        var created = await _client.CreateSubscriptionAsync(new CreateSubscriptionPayload
        {
            ProductHandle = plan.Handle,
            CustomerId = customer.Id,
            Reference = subscriptionReference
        }, cancellationToken);

        _logger.LogInformation(
            "Created Maxio subscription {SubscriptionId} for shopper {UserKey} on plan {PlanHandle}.",
            created.Id, userKey, plan.Handle);

        return (MapSubscription(created, plans), true);
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(string userKey, CancellationToken cancellationToken)
    {
        var customer = await _client.LookupCustomerByReferenceAsync(CustomerReferenceKey(userKey), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        var plans = await GetPlansAsync(cancellationToken);
        return subscriptions.Select(s => MapSubscription(s, plans)).ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(string userKey, CancellationToken cancellationToken)
    {
        var reference = CustomerReferenceKey(userKey);
        var existing = await _client.LookupCustomerByReferenceAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        // Create-Customer requires first_name, last_name and email (Customer.yaml).
        // The demo JWT carries only the email, so derive a display name from its local part.
        var email = userKey.Contains('@') ? userKey : $"{userKey}@localhost.invalid";
        var localPart = email[..email.IndexOf('@')];
        var firstName = localPart.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "eShop";

        return await _client.CreateCustomerAsync(new CreateCustomerPayload
        {
            FirstName = string.IsNullOrWhiteSpace(firstName) ? "eShop" : firstName,
            LastName = "Customer",
            Email = email,
            Reference = reference
        }, cancellationToken);
    }

    private async Task<IReadOnlyList<SubscriptionPlanDto>> LoadPlansAsync(CancellationToken cancellationToken)
    {
        var families = await _client.ListProductFamiliesAsync(cancellationToken);
        var family = families.FirstOrDefault(f =>
            string.Equals(f.Handle, _settings.Value.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase))
            ?? throw new MaxioConfigurationException("The configured Maxio product family was not found.");

        var products = await _client.ListProductsAsync(family.Id, cancellationToken);
        var plans = new List<SubscriptionPlanDto>();
        var siteCurrency = await TryReadSiteCurrencyAsync(cancellationToken);

        foreach (var product in products.Where(p => string.IsNullOrEmpty(p.ArchivedAt) && !string.IsNullOrWhiteSpace(p.Handle)))
        {
            var currency = await TryReadCurrencyAsync(product, siteCurrency, cancellationToken);
            plans.Add(new SubscriptionPlanDto
            {
                Id = product.Id,
                Handle = product.Handle!,
                Name = product.Name ?? product.Handle!,
                Description = product.Description,
                Price = product.PriceInCents / 100m,
                Currency = currency,
                BillingInterval = $"{product.Interval} {product.IntervalUnit}".Trim()
            });
        }

        return plans.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private async Task<string> TryReadSiteCurrencyAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _client.ReadSiteCurrencyAsync(cancellationToken) ?? string.Empty;
        }
        catch (MaxioApiException ex)
        {
            _logger.LogWarning(ex, "Could not read the Maxio site currency.");
            return string.Empty;
        }
    }

    private async Task<string> TryReadCurrencyAsync(MaxioProduct product, string siteCurrency, CancellationToken cancellationToken)
    {
        if (product.DefaultProductPricePointId <= 0)
        {
            return siteCurrency;
        }

        try
        {
            var pricePoint = await _client.ReadPricePointAsync(product.Id, product.DefaultProductPricePointId, cancellationToken);
            return pricePoint?.CurrencyPrices?
                .FirstOrDefault(c => string.Equals(c.Role, "baseline", StringComparison.OrdinalIgnoreCase))?.Currency
                ?? pricePoint?.CurrencyPrices?.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.Currency))?.Currency
                ?? siteCurrency;
        }
        catch (MaxioApiException ex)
        {
            _logger.LogWarning(ex, "Could not read the price point currency for Maxio product {ProductId}.", product.Id);
            return siteCurrency;
        }
    }

    private static string CustomerReferenceKey(string userKey) => CustomerReferencePrefix + userKey.Trim();

    private static bool IsBillable(string? state) => !string.IsNullOrWhiteSpace(state) && BillableStates.Contains(state);

    private static bool MatchesPlan(MaxioSubscription subscription, SubscriptionPlanDto plan)
    {
        if (!string.IsNullOrWhiteSpace(subscription.Product?.Handle))
        {
            return string.Equals(subscription.Product.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase);
        }

        return subscription.Product?.Id == plan.Id;
    }

    private static SubscriptionDto MapSubscription(MaxioSubscription subscription, IReadOnlyList<SubscriptionPlanDto> plans)
    {
        var plan = plans.FirstOrDefault(p =>
            (!string.IsNullOrWhiteSpace(subscription.Product?.Handle) && string.Equals(p.Handle, subscription.Product.Handle, StringComparison.OrdinalIgnoreCase))
            || p.Id == subscription.Product?.Id);

        long? priceInCents = subscription.CurrentBillingAmountInCents
            ?? subscription.ProductPriceInCents
            ?? subscription.Product?.PriceInCents;
        var price = priceInCents.HasValue ? priceInCents.Value / 100m : plan?.Price ?? 0m;

        return new SubscriptionDto
        {
            Id = subscription.Id,
            PlanId = subscription.Product?.Id ?? plan?.Id ?? 0,
            PlanHandle = subscription.Product?.Handle ?? plan?.Handle ?? string.Empty,
            PlanName = subscription.Product?.Name ?? plan?.Name ?? string.Empty,
            State = subscription.State ?? string.Empty,
            Price = price,
            Currency = subscription.Currency ?? string.Empty,
            NextBillingAt = ParseDate(subscription.CurrentPeriodEndsAt),
            CreatedAt = ParseDate(subscription.CreatedAt)
        };
    }

    private static DateTimeOffset? ParseDate(string? value)
    {
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;
    }
}
