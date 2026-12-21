using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Orchestrates subscription enrollment. Maxio references are derived from the
/// shopper's stable login key and plan handle, and Maxio enforces reference uniqueness,
/// so a repeated request is resolved to the existing record rather than duplicated.
/// No local userId-to-subscription table is needed: Maxio remains the system of
/// record and the mapping survives application restarts.
/// </summary>
public sealed class MaxioSubscriptionService : IMaxioSubscriptionService
{
    private const int PageSize = 200;
    private const int MaxPages = 10;

    private readonly IMaxioApiClient _client;
    private readonly IOptions<MaxioSettings> _settings;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        IMaxioApiClient client,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetAvailablePlansAsync(CancellationToken cancellationToken = default)
    {
        var catalog = await GetCatalogAsync(cancellationToken);
        return catalog;
    }

    public async Task<SubscribeResult> SubscribeAsync(
        BillingCustomer customer,
        string planHandle,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(customer);
        if (string.IsNullOrWhiteSpace(customer.StableKey) || string.IsNullOrWhiteSpace(customer.Email))
        {
            throw new ArgumentException("A stable login key and email are required to subscribe.", nameof(customer));
        }

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new SubscriptionPlanNotFoundException("A plan handle is required.");
        }

        var catalog = await GetCatalogAsync(cancellationToken);
        var plan = catalog.FirstOrDefault(item => string.Equals(item.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new SubscriptionPlanNotFoundException($"The plan '{planHandle}' is not available for subscription.");

        var subscriptionReference = SubscriptionReference(customer.StableKey, plan.Handle);

        var existing = await _client.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
        if (existing?.Subscription is not null)
        {
            existing = await WaitForStableSubscriptionAsync(subscriptionReference, existing, cancellationToken);
            _logger.LogInformation("Reusing Maxio subscription {SubscriptionId} for reference {Reference}", existing.Subscription.Id, subscriptionReference);
            return new SubscribeResult(MapSubscription(existing, plan), CreatedNew: false);
        }

        var maxioCustomer = await EnsureCustomerAsync(customer, cancellationToken);
        var request = new MaxioCreateSubscriptionRequest
        {
            Subscription = new MaxioCreateSubscriptionPayload
            {
                CustomerId = maxioCustomer.Id,
                ProductHandle = plan.Handle,
                ProductPricePointId = plan.PricePointId,
                Reference = subscriptionReference,
                PaymentCollectionMethod = "remittance",
                ReceivesInvoiceEmails = "false"
            }
        };

        MaxioSubscriptionEnvelope created;
        try
        {
            created = await _client.CreateSubscriptionAsync(request, cancellationToken);
        }
        catch (MaxioApiException ex) when (IsDuplicateReference(ex))
        {
            // A concurrent request won the race. Maxio's unique-reference constraint
            // is the idempotency guard; read back the winner instead of failing.
            var raced = await _client.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
            if (raced?.Subscription is not null)
            {
                raced = await WaitForStableSubscriptionAsync(subscriptionReference, raced, cancellationToken);
                _logger.LogInformation("Concurrent subscribe resolved to Maxio subscription {SubscriptionId}", raced.Subscription.Id);
                return new SubscribeResult(MapSubscription(raced, plan), CreatedNew: false);
            }

            throw;
        }

        created = await WaitForStableSubscriptionAsync(subscriptionReference, created, cancellationToken);
        _logger.LogInformation("Created Maxio subscription {SubscriptionId} for user {UserId} on plan {PlanHandle}",
            created.Subscription?.Id, customer.UserId, plan.Handle);

        return new SubscribeResult(MapSubscription(created, plan), CreatedNew: true);
    }

    public async Task<IReadOnlyList<UserSubscription>> GetSubscriptionsAsync(
        BillingCustomer customer,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(customer);
        if (string.IsNullOrWhiteSpace(customer.StableKey))
        {
            throw new ArgumentException("A stable login key is required to read subscriptions.", nameof(customer));
        }

        var maxioCustomer = await _client.FindCustomerByReferenceAsync(CustomerReference(customer.StableKey), cancellationToken);
        if (maxioCustomer?.Customer is null)
        {
            return Array.Empty<UserSubscription>();
        }

        var subscriptions = await ReadAllPagesAsync(
            (page, perPage, ct) => _client.ListCustomerSubscriptionsAsync(maxioCustomer.Customer.Id, page, perPage, ct),
            cancellationToken);

        return subscriptions
            .Where(item => item.Subscription is not null)
            .Select(item => MapSubscription(item, null))
            .ToList();
    }

    private async Task<IReadOnlyList<SubscriptionPlan>> GetCatalogAsync(CancellationToken cancellationToken)
    {
        var familyHandle = _settings.Value.ProductFamilyHandle;
        if (string.IsNullOrWhiteSpace(familyHandle))
        {
            throw new MaxioConfigurationException("Maxio:ProductFamilyHandle is not configured.");
        }

        var family = await _client.GetProductFamilyByHandleAsync(familyHandle, cancellationToken);
        if (family.ProductFamily is null)
        {
            throw new MaxioApiException(HttpStatusCode.OK, "Maxio did not return the configured product family.", "product_families");
        }

        var products = await ReadAllPagesAsync(
            (page, perPage, ct) => _client.ListProductsAsync(family.ProductFamily.Id, page, perPage, ct),
            cancellationToken);

        var plans = new List<SubscriptionPlan>();
        foreach (var envelope in products)
        {
            var product = envelope.Product;
            if (product is null || product.ArchivedAt is not null || product.RequireCreditCard == true || string.IsNullOrWhiteSpace(product.Handle))
            {
                // Only plans that can actually be enrolled without card capture are offered.
                continue;
            }

            var pricePoints = await _client.ListPricePointsAsync(product.Id, 1, PageSize, cancellationToken);
            var pricePoint = SelectPricePoint(pricePoints.PricePoints, product);
            if (pricePoint is null)
            {
                continue;
            }

            plans.Add(new SubscriptionPlan(
                Handle: product.Handle,
                Name: string.IsNullOrWhiteSpace(product.Name) ? product.Handle : product.Name,
                Description: product.Description,
                PriceInCents: pricePoint.PriceInCents,
                Price: pricePoint.PriceInCents / 100m,
                Interval: pricePoint.Interval > 0 ? pricePoint.Interval : product.Interval,
                IntervalUnit: pricePoint.IntervalUnit ?? product.IntervalUnit ?? "month",
                RequiresPaymentMethod: product.RequireCreditCard ?? false,
                PricePointId: pricePoint.Id));
        }

        return plans;
    }

    private async Task<MaxioCustomerData> EnsureCustomerAsync(BillingCustomer customer, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(customer.StableKey);
        var existing = await _client.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (existing?.Customer is not null)
        {
            return existing.Customer;
        }

        var request = new MaxioCreateCustomerRequest
        {
            Customer = new MaxioCreateCustomerPayload
            {
                FirstName = Truncate(string.IsNullOrWhiteSpace(customer.DisplayName) ? "eShopOnWeb" : customer.DisplayName, 50),
                LastName = "Subscriber",
                Email = customer.Email.Trim(),
                Reference = reference
            }
        };

        try
        {
            var created = await _client.CreateCustomerAsync(request, cancellationToken);
            return created.Customer ?? throw new MaxioApiException(HttpStatusCode.OK, "Maxio returned an empty customer response.", "customers.json");
        }
        catch (MaxioApiException ex) when (IsDuplicateReference(ex))
        {
            var raced = await _client.FindCustomerByReferenceAsync(reference, cancellationToken);
            if (raced?.Customer is not null)
            {
                return raced.Customer;
            }

            throw;
        }
    }

    /// <summary>
    /// Maxio briefly reports a new subscription as "pending" with no billing date
    /// while provisioning completes. Give it a bounded number of chances to settle
    /// so the confirmation returned to the shopper includes a usable next billing date.
    /// </summary>
    private async Task<MaxioSubscriptionEnvelope> WaitForStableSubscriptionAsync(
        string reference,
        MaxioSubscriptionEnvelope current,
        CancellationToken cancellationToken)
    {
        const int maxAttempts = 4;

        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            var subscription = current.Subscription;
            var isTransient = subscription is not null &&
                (string.Equals(subscription.State, "pending", StringComparison.OrdinalIgnoreCase) ||
                 (subscription.CurrentPeriodEndsAt is null && subscription.NextAssessmentAt is null));
            if (!isTransient)
            {
                break;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
            var refreshed = await _client.FindSubscriptionByReferenceAsync(reference, cancellationToken);
            if (refreshed?.Subscription is null)
            {
                break;
            }

            current = refreshed;
        }

        return current;
    }

    private static async Task<List<T>> ReadAllPagesAsync<T>(
        Func<int, int, CancellationToken, Task<IReadOnlyList<T>>> fetch,
        CancellationToken cancellationToken)
    {
        var all = new List<T>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await fetch(page, PageSize, cancellationToken);
            all.AddRange(batch);
            if (batch.Count < PageSize)
            {
                break;
            }
        }

        return all;
    }

    private static MaxioPricePointData? SelectPricePoint(
        IReadOnlyList<MaxioPricePointData> pricePoints,
        MaxioProductData product)
    {
        var active = pricePoints.Where(point => point.ArchivedAt is null).ToList();
        var preferredId = product.DefaultProductPricePointId ?? product.ProductPricePointId;
        if (preferredId.HasValue)
        {
            var preferred = active.FirstOrDefault(point => point.Id == preferredId.Value);
            if (preferred is not null)
            {
                return preferred;
            }
        }

        return active.FirstOrDefault(point => string.Equals(point.Type, "default", StringComparison.OrdinalIgnoreCase))
            ?? active.FirstOrDefault();
    }

    private static UserSubscription MapSubscription(MaxioSubscriptionEnvelope envelope, SubscriptionPlan? plan)
    {
        var subscription = envelope.Subscription
            ?? throw new MaxioApiException(HttpStatusCode.OK, "Maxio returned an empty subscription response.", "subscription");

        var priceInCents = subscription.ProductPriceInCents ?? plan?.PriceInCents ?? 0;
        var handle = subscription.Product?.Handle ?? plan?.Handle ?? string.Empty;
        var name = subscription.Product?.Name ?? plan?.Name ?? handle;

        return new UserSubscription(
            Id: subscription.Id,
            PlanHandle: handle,
            PlanName: name,
            PriceInCents: priceInCents,
            Price: priceInCents / 100m,
            State: subscription.State ?? "unknown",
            NextBillingDate: subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt,
            CurrentPeriodEndsAt: subscription.CurrentPeriodEndsAt,
            ActivatedAt: subscription.ActivatedAt,
            CreatedAt: subscription.CreatedAt ?? DateTimeOffset.UtcNow,
            CancelAtEndOfPeriod: subscription.CancelAtEndOfPeriod ?? false);
    }

    private static string CustomerReference(string stableKey) => $"eshoponweb:user:{stableKey}";

    private static string SubscriptionReference(string stableKey, string planHandle) =>
        $"eshoponweb:subscription:{stableKey}:{planHandle}";

    private static bool IsDuplicateReference(MaxioApiException exception) =>
        exception.StatusCode == HttpStatusCode.UnprocessableEntity &&
        exception.Message.Contains("reference", StringComparison.OrdinalIgnoreCase) &&
        exception.Message.Contains("unique", StringComparison.OrdinalIgnoreCase);

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}
