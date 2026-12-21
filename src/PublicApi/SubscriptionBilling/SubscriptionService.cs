using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>
/// Subscription orchestration. Maxio is the system of record: the eShopOnWeb account is
/// mapped to a Maxio customer by a stable reference, and each (account, plan) pair maps
/// to a stable subscription reference. Both lookups happen before any create, so a
/// double-click returns the existing records instead of duplicating them.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private const int PageSize = 200;
    private const int MaxPages = 20;

    private readonly MaxioApiClient _client;
    private readonly MaxioOptions _options;
    private readonly ILogger<SubscriptionService> _logger;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _subscribeLocks = new();
    private string? _paymentCollectionMethod;

    public SubscriptionService(MaxioApiClient client, IOptions<MaxioOptions> options, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var products = await GetCatalogProductsAsync(cancellationToken);
        return products.Select(MapPlan).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(
        ShopperIdentity shopper,
        string planHandle,
        CancellationToken cancellationToken)
    {
        var subscriptionReference = shopper.SubscriptionReference(planHandle);

        // Serialize concurrent requests for the same shopper/plan inside this process;
        // Maxio reference lookups and uniqueness tokens cover other app instances.
        var gate = _subscribeLocks.GetOrAdd(subscriptionReference, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var existing = await FindSubscriptionAsync(subscriptionReference, cancellationToken);
            if (existing is not null)
            {
                return new SubscribeResult(SubscribeOutcome.Existing, MapSubscription(existing));
            }

            var product = (await GetCatalogProductsAsync(cancellationToken))
                .FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));

            if (product is null)
            {
                return new SubscribeResult(SubscribeOutcome.PlanNotFound, null);
            }

            if (product.RequireCreditCard)
            {
                return new SubscribeResult(SubscribeOutcome.RequiresPaymentMethod, null);
            }

            var customer = await EnsureCustomerAsync(shopper, cancellationToken);

            var subscriptionAttributes = new Dictionary<string, object?>
            {
                ["product_id"] = product.Id,
                ["customer_id"] = customer.Id,
                ["reference"] = subscriptionReference,
                // No payment method is collected in this flow. Sites on Relationship
                // Invoicing use remittance (invoices, no automatic charge); statement
                // sites use invoice. Automatic collection would require a card on file.
                ["payment_collection_method"] = await GetPaymentCollectionMethodAsync(cancellationToken)
            };

            if (product.DefaultProductPricePointId is > 0)
            {
                subscriptionAttributes["product_price_point_id"] = product.DefaultProductPricePointId;
            }

            MaxioSubscription created;
            try
            {
                created = await _client.PostSingleAsync<MaxioSubscription>(
                    "subscriptions.json",
                    "subscription",
                    subscriptionAttributes,
                    NewUniquenessToken(),
                    cancellationToken);
            }
            catch (MaxioApiException ex) when (IsDuplicateRace(ex))
            {
                var raced = await FindSubscriptionAsync(subscriptionReference, cancellationToken);
                if (raced is not null)
                {
                    _logger.LogInformation("Subscription creation raced; returning the existing Maxio subscription.");
                    return new SubscribeResult(SubscribeOutcome.Existing, MapSubscription(raced));
                }

                throw;
            }

            // Verify from the API after a money-moving create, per Maxio's own checklist.
            var confirmed = created;
            try
            {
                confirmed = await _client.GetSingleAsync<MaxioSubscription>(
                    $"subscriptions/{created.Id}.json", "subscription", cancellationToken) ?? created;
            }
            catch (Exception ex) when (ex is MaxioApiException or HttpRequestException)
            {
                _logger.LogWarning(ex, "Could not read back subscription {SubscriptionId}; using the create response.", created.Id);
            }

            return new SubscribeResult(SubscribeOutcome.Created, MapSubscription(confirmed));
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(
        ShopperIdentity shopper,
        CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(shopper.CustomerReference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var all = new List<MaxioSubscription>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var items = await _client.GetCollectionAsync<MaxioSubscription>(
                $"customers/{customer.Id}/subscriptions.json?page={page}&per_page={PageSize}",
                "subscription",
                cancellationToken);

            all.AddRange(items);
            if (items.Count == 0)
            {
                break;
            }
        }

        return all.Select(MapSubscription)
            .OrderByDescending(s => s.CreatedAt)
            .ToList();
    }

    private async Task<IReadOnlyList<MaxioProduct>> GetCatalogProductsAsync(CancellationToken cancellationToken)
    {
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle);
        var all = new List<MaxioProduct>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var items = await _client.GetCollectionAsync<MaxioProduct>(
                $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}",
                "product",
                cancellationToken);

            all.AddRange(items);
            if (items.Count == 0)
            {
                break;
            }
        }

        return all
            .Where(p => string.IsNullOrEmpty(p.ArchivedAt) && !string.IsNullOrWhiteSpace(p.Handle))
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(ShopperIdentity shopper, CancellationToken cancellationToken)
    {
        var existing = await FindCustomerAsync(shopper.CustomerReference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var attributes = new
        {
            first_name = shopper.FirstName,
            last_name = shopper.LastName,
            email = shopper.Email,
            reference = shopper.CustomerReference
        };

        try
        {
            return await _client.PostSingleAsync<MaxioCustomer>(
                "customers.json",
                "customer",
                attributes,
                NewUniquenessToken(),
                cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.IsConflictOrValidation)
        {
            // A concurrent request may have created the customer first: Maxio enforces a
            // unique reference, so reconcile by reading the customer back.
            var raced = await FindCustomerAsync(shopper.CustomerReference, cancellationToken);
            if (raced is not null)
            {
                return raced;
            }

            throw;
        }
    }

    private async Task<string> GetPaymentCollectionMethodAsync(CancellationToken cancellationToken)
    {
        if (_paymentCollectionMethod is not null)
        {
            return _paymentCollectionMethod;
        }

        var site = await _client.GetSingleAsync<MaxioSite>("site.json", "site", cancellationToken);
        _paymentCollectionMethod = site?.RelationshipInvoicingEnabled == true ? "remittance" : "invoice";
        return _paymentCollectionMethod;
    }

    private Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken) =>
        _client.GetSingleAsync<MaxioCustomer>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            "customer",
            cancellationToken,
            allowNotFound: true);

    private Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken) =>
        _client.GetSingleAsync<MaxioSubscription>(
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}",
            "subscription",
            cancellationToken,
            allowNotFound: true);

    private static bool IsDuplicateRace(MaxioApiException exception) =>
        exception.IsDuplicateSubmission ||
        (exception.IsConflictOrValidation && exception.Errors.Any(e =>
            e.Contains("duplicate", StringComparison.OrdinalIgnoreCase) ||
            e.Contains("already exists", StringComparison.OrdinalIgnoreCase) ||
            e.Contains("reference", StringComparison.OrdinalIgnoreCase)));

    private static SubscriptionPlanDto MapPlan(MaxioProduct product) => new()
    {
        Handle = product.Handle ?? string.Empty,
        Name = product.Name ?? product.Handle ?? string.Empty,
        Description = product.Description,
        PriceInCents = product.PriceInCents ?? 0,
        Interval = product.Interval ?? 0,
        IntervalUnit = product.IntervalUnit ?? string.Empty,
        DefaultPricePointId = product.DefaultProductPricePointId,
        RequiresPaymentMethod = product.RequireCreditCard
    };

    private static SubscriptionDto MapSubscription(MaxioSubscription subscription) => new()
    {
        Id = subscription.Id,
        PlanHandle = subscription.Product?.Handle ?? string.Empty,
        PlanName = subscription.Product?.Name ?? string.Empty,
        PriceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0,
        PriceInterval = PriceFormatting.Interval(subscription.Product?.Interval, subscription.Product?.IntervalUnit),
        PricePointId = subscription.ProductPricePointId ?? subscription.Product?.DefaultProductPricePointId,
        PricePointName = subscription.Product?.ProductPricePointName,
        State = subscription.State ?? string.Empty,
        NextBillingAt = PriceFormatting.ParseDate(subscription.CurrentPeriodEndsAt)
                        ?? PriceFormatting.ParseDate(subscription.NextAssessmentAt),
        CreatedAt = PriceFormatting.ParseDate(subscription.CreatedAt),
        CustomerId = subscription.Customer?.Id ?? 0,
        CustomerReference = subscription.Customer?.Reference ?? string.Empty
    };

    /// <summary>
    /// Maxio requires a long, random uniqueness_token on every money-moving POST.
    /// Idempotency is provided by the reference lookups and the per-key lock; a failed
    /// create therefore never poisons the token for a legitimate retry.
    /// </summary>
    private static string NewUniquenessToken() => Guid.NewGuid().ToString();
}
