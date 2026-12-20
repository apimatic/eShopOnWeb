using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Orchestrates the subscribe flow. Maxio remains the system of record: the
/// eShopOnWeb username is the Maxio customer reference and, likewise, the
/// subscription reference. That makes both customer and subscription lookups
/// idempotent without a local mirror table.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private readonly IMaxioClient _maxio;
    private readonly MaxioSettings _settings;
    private readonly SubscriptionIdempotencyLock _subscribeLock;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(
        IMaxioClient maxio,
        MaxioSettings settings,
        SubscriptionIdempotencyLock subscribeLock,
        ILogger<SubscriptionService> logger)
    {
        _maxio = maxio;
        _settings = settings;
        _subscribeLock = subscribeLock;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var products = await ListActivePlansAsync(cancellationToken);
        var plans = new List<SubscriptionPlanDto>(products.Count);
        var defaultPlanId = SelectDefaultPlan(products)?.Id;

        foreach (var product in products)
        {
            var (priceInCents, currency, interval, intervalUnit) =
                await ResolvePriceAsync(product, cancellationToken);

            plans.Add(new SubscriptionPlanDto
            {
                ProductId = product.Id,
                Handle = product.Handle ?? string.Empty,
                Name = product.Name ?? string.Empty,
                Description = product.Description,
                Price = priceInCents / 100m,
                Currency = currency,
                Interval = string.Join(" ", new[] { interval.ToString(), intervalUnit }
                    .Where(part => !string.IsNullOrWhiteSpace(part))),
                // Highest-priced tier is the suggested plan (Pro in the demo
                // catalog). No catalog-specific handle or id is hard-coded.
                IsDefault = product.Id == defaultPlanId
            });
        }

        return plans;
    }

    public async Task<SubscribeResult> SubscribeAsync(
        string customerReference,
        string? planHandle,
        CancellationToken cancellationToken)
    {
        var gate = _subscribeLock.For(customerReference);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var plans = await ListActivePlansAsync(cancellationToken);
            var plan = string.IsNullOrWhiteSpace(planHandle)
                ? SelectDefaultPlan(plans)
                : plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase));

            if (plan is null)
            {
                throw string.IsNullOrWhiteSpace(planHandle)
                    ? new InvalidOperationException("The configured product family has no active subscription plans.")
                    : new SubscriptionPlanNotFoundException(planHandle);
            }

            // Reference is app-provided (Create-Subscription.yaml) and unique per
            // shopper+plan. The lookup endpoint makes retries safe across processes.
            var subscriptionReference = $"{customerReference}:{plan.Handle ?? plan.Id.ToString()}";

            var existing = await _maxio.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
            if (existing is not null)
            {
                _logger.LogInformation("Subscription {SubscriptionId} already exists for {CustomerReference}; returning it.",
                    existing.Id, customerReference);
                return new SubscribeResult { Subscription = MapSubscription(existing, customerReference), Created = false };
            }

            var customer = await _maxio.LookupCustomerByReferenceAsync(customerReference, cancellationToken)
                           ?? await _maxio.CreateCustomerAsync(BuildCustomer(customerReference), cancellationToken);

            MaxioSubscription created;
            try
            {
                created = await _maxio.CreateSubscriptionAsync(new MaxioSubscriptionCreate
                {
                    CustomerId = customer.Id,
                    ProductId = plan.Id,
                    // Invoice-based collection: no card capture / 3-DS for this demo.
                    PaymentCollectionMethod = "remittance",
                    Reference = subscriptionReference
                }, cancellationToken);
            }
            catch (MaxioApiException ex)
                when (ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity)
            {
                // Another instance may have won the race between the lookup and the
                // create. If it did, return its subscription instead of failing.
                existing = await _maxio.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
                if (existing is not null)
                {
                    return new SubscribeResult { Subscription = MapSubscription(existing, customerReference), Created = false };
                }

                throw;
            }

            // The read operation is the only one that returns current_billing_amount_in_cents.
            var confirmed = await _maxio.GetSubscriptionAsync(created.Id, cancellationToken) ?? created;
            return new SubscribeResult { Subscription = MapSubscription(confirmed, customerReference), Created = true };
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(
        string customerReference,
        CancellationToken cancellationToken)
    {
        var customer = await _maxio.LookupCustomerByReferenceAsync(customerReference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var subscriptions = await _maxio.ListSubscriptionsForCustomerAsync(customer.Id, cancellationToken);
        return subscriptions.Select(s => MapSubscription(s, customerReference)).ToList();
    }

    /// <summary>
    /// Picks the suggested plan from whatever catalog the configured family
    /// contains: the highest-priced active tier, with a stable handle tie-break.
    /// </summary>
    private static MaxioProduct? SelectDefaultPlan(IEnumerable<MaxioProduct> products) =>
        products
            .OrderByDescending(p => p.PriceInCents)
            .ThenBy(p => p.Handle, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();

    private async Task<IReadOnlyList<MaxioProduct>> ListActivePlansAsync(CancellationToken cancellationToken)
    {
        // The spec allows the product family path parameter to be "handle:<handle>".
        var family = $"handle:{_settings.ProductFamilyHandle}";
        var products = await _maxio.ListProductsInFamilyAsync(family, cancellationToken);
        return products
            .Where(p => string.IsNullOrWhiteSpace(p.ArchivedAt))
            .ToList();
    }

    private async Task<(long PriceInCents, string Currency, int Interval, string IntervalUnit)> ResolvePriceAsync(
        MaxioProduct product,
        CancellationToken cancellationToken)
    {
        try
        {
            var pricePoints = await _maxio.ListProductPricePointsAsync(product.Id, cancellationToken);
            var pricePoint = pricePoints.FirstOrDefault(p => string.IsNullOrWhiteSpace(p.ArchivedAt)
                                                             && p.Type is "default" or "catalog")
                             ?? pricePoints.FirstOrDefault(p => string.IsNullOrWhiteSpace(p.ArchivedAt));

            if (pricePoint is not null)
            {
                var currency = pricePoint.CurrencyPrices?.FirstOrDefault()?.Currency ?? string.Empty;
                return (pricePoint.PriceInCents ?? product.PriceInCents,
                    currency,
                    pricePoint.Interval ?? product.Interval,
                    pricePoint.IntervalUnit ?? product.IntervalUnit ?? string.Empty);
            }
        }
        catch (MaxioApiException ex)
        {
            // Product-level price is part of the Product schema, so a price-point
            // lookup failure should not hide the whole plan catalog.
            _logger.LogWarning(ex, "Could not read price points for product {ProductId}; using product price.", product.Id);
        }

        return (product.PriceInCents, string.Empty, product.Interval, product.IntervalUnit ?? string.Empty);
    }

    private static MaxioCustomerCreate BuildCustomer(string customerReference)
    {
        // Create-Customer.yaml requires first_name, last_name and email. The JWT
        // username is the shopper's email in eShopOnWeb, so derive the names from it.
        var localPart = customerReference.Split('@')[0];
        var domain = customerReference.Contains('@')
            ? customerReference.Split('@')[1].Split('.')[0]
            : string.Empty;

        return new MaxioCustomerCreate
        {
            Email = customerReference,
            Reference = customerReference,
            FirstName = Truncate(localPart, 40),
            LastName = Truncate(string.IsNullOrWhiteSpace(domain) ? "Customer" : domain, 40)
        };
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    private static SubscriptionDto MapSubscription(MaxioSubscription subscription, string customerReference) => new()
    {
        Id = subscription.Id,
        Reference = subscription.Reference ?? string.Empty,
        State = subscription.State ?? string.Empty,
        ProductId = subscription.Product?.Id ?? 0,
        PlanHandle = subscription.Product?.Handle ?? string.Empty,
        PlanName = subscription.Product?.Name ?? string.Empty,
        Price = (subscription.CurrentBillingAmountInCents
                 ?? subscription.ProductPriceInCents
                 ?? subscription.Product?.PriceInCents) / 100m,
        Currency = subscription.Currency ?? string.Empty,
        // Subscription.yaml has no next_billing_at; current_period_ends_at is the
        // next renewal date and is the field Maxio's docs direct callers to use.
        NextBillingDate = subscription.CurrentPeriodEndsAt,
        ActivatedAt = subscription.ActivatedAt,
        CustomerReference = subscription.Customer?.Reference ?? customerReference
    };
}
