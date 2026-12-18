using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class SubscriptionBillingService : ISubscriptionBillingService
{
    private const string RemittancePaymentCollectionMethod = "remittance";

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> SubscriberLocks = new(StringComparer.Ordinal);

    private readonly IMaxioBillingClient _client;
    private readonly MaxioOptions _options;
    private readonly ILogger<SubscriptionBillingService> _logger;

    public SubscriptionBillingService(
        IMaxioBillingClient client,
        IOptions<MaxioOptions> options,
        ILogger<SubscriptionBillingService> logger)
    {
        _client = client;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var familyHandle = GetProductFamilyHandle();
        var products = await _client.GetProductsForFamilyAsync(familyHandle, cancellationToken).ConfigureAwait(false);

        return products
            .Where(product => product.ArchivedAt is null && !string.IsNullOrWhiteSpace(product.Handle))
            .OrderBy(product => product.Name, StringComparer.OrdinalIgnoreCase)
            .Select(MapPlan)
            .ToList();
    }

    public async Task<SubscriptionCreationResult> SubscribeAsync(
        BillingSubscriber subscriber,
        string planHandle,
        CancellationToken cancellationToken = default)
    {
        if (subscriber is null)
        {
            throw new ArgumentNullException(nameof(subscriber));
        }

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new ArgumentException("A plan handle is required.", nameof(planHandle));
        }

        var normalizedPlanHandle = planHandle.Trim();
        var familyHandle = GetProductFamilyHandle();

        var product = await _client.GetProductByHandleAsync(normalizedPlanHandle, cancellationToken).ConfigureAwait(false);
        if (product is null ||
            product.ArchivedAt is not null ||
            string.IsNullOrWhiteSpace(product.Handle) ||
            !BelongsToFamily(product, familyHandle))
        {
            throw new BillingPlanNotFoundException(normalizedPlanHandle);
        }

        var subscriberLock = SubscriberLocks.GetOrAdd(subscriber.Reference, _ => new SemaphoreSlim(1, 1));
        await subscriberLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var customer = await EnsureCustomerAsync(subscriber, cancellationToken).ConfigureAwait(false);
            var subscriptionReference = BuildSubscriptionReference(subscriber.Reference, product.Handle!);

            var existing = await _client
                .FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken)
                .ConfigureAwait(false);
            if (existing is not null)
            {
                return new SubscriptionCreationResult(MapSubscription(existing), Created: false);
            }

            try
            {
                var created = await _client.CreateSubscriptionAsync(
                    product.Handle!,
                    customer.Id,
                    subscriptionReference,
                    RemittancePaymentCollectionMethod,
                    Guid.NewGuid().ToString(),
                    cancellationToken).ConfigureAwait(false);

                _logger.LogInformation(
                    "Created Maxio subscription {SubscriptionId} for customer {CustomerId} on plan {PlanHandle}.",
                    created.Id, customer.Id, product.Handle);

                return new SubscriptionCreationResult(MapSubscription(created), Created: true);
            }
            catch (MaxioApiException ex) when (ex.StatusCode is (int)HttpStatusCode.Conflict or (int)HttpStatusCode.UnprocessableEntity)
            {
                existing = await _client
                    .FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken)
                    .ConfigureAwait(false);
                if (existing is not null)
                {
                    return new SubscriptionCreationResult(MapSubscription(existing), Created: false);
                }

                throw;
            }
        }
        finally
        {
            subscriberLock.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionSummary>> GetSubscriptionsAsync(
        string customerReference,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(customerReference))
        {
            return Array.Empty<SubscriptionSummary>();
        }

        var customer = await _client
            .FindCustomerByReferenceAsync(customerReference, cancellationToken)
            .ConfigureAwait(false);
        if (customer is null)
        {
            return Array.Empty<SubscriptionSummary>();
        }

        var subscriptions = await _client
            .GetCustomerSubscriptionsAsync(customer.Id, cancellationToken)
            .ConfigureAwait(false);

        return subscriptions
            .OrderByDescending(subscription => subscription.CreatedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(subscription => subscription.Id)
            .Select(MapSubscription)
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(
        BillingSubscriber subscriber,
        CancellationToken cancellationToken)
    {
        var customer = await _client
            .FindCustomerByReferenceAsync(subscriber.Reference, cancellationToken)
            .ConfigureAwait(false);
        if (customer is not null)
        {
            return customer;
        }

        try
        {
            customer = await _client.CreateCustomerAsync(
                subscriber.Reference,
                subscriber.FirstName,
                subscriber.LastName,
                subscriber.Email,
                Guid.NewGuid().ToString(),
                cancellationToken).ConfigureAwait(false);

            _logger.LogInformation("Created Maxio customer {CustomerId} for subscriber reference {Reference}.",
                customer.Id, subscriber.Reference);
            return customer;
        }
        catch (MaxioApiException ex) when (ex.StatusCode is (int)HttpStatusCode.Conflict or (int)HttpStatusCode.UnprocessableEntity)
        {
            customer = await _client
                .FindCustomerByReferenceAsync(subscriber.Reference, cancellationToken)
                .ConfigureAwait(false);
            if (customer is not null)
            {
                return customer;
            }

            throw;
        }
    }

    private string GetProductFamilyHandle()
    {
        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new BillingConfigurationException("Maxio:ProductFamilyHandle is not configured.");
        }

        return _options.ProductFamilyHandle.Trim();
    }

    private static bool BelongsToFamily(MaxioProduct product, string familyHandle)
    {
        var productFamilyHandle = product.ProductFamily?.Handle;
        if (string.IsNullOrWhiteSpace(productFamilyHandle))
        {
            return true;
        }

        return string.Equals(productFamilyHandle, familyHandle, StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildSubscriptionReference(string customerReference, string productHandle)
    {
        return $"eshop:{customerReference}:{productHandle}";
    }

    private static SubscriptionPlan MapPlan(MaxioProduct product)
    {
        return new SubscriptionPlan(
            product.Id,
            product.Handle ?? string.Empty,
            product.Name ?? product.Handle ?? string.Empty,
            product.Description,
            product.PriceInCents,
            product.Interval,
            product.IntervalUnit ?? string.Empty,
            product.TrialInterval,
            product.TrialIntervalUnit,
            product.RequireCreditCard,
            product.Taxable);
    }

    private static SubscriptionSummary MapSubscription(MaxioSubscription subscription)
    {
        var product = subscription.Product;
        var priceInCents = subscription.ProductPriceInCents ?? product?.PriceInCents ?? 0;

        return new SubscriptionSummary(
            subscription.Id,
            subscription.Reference,
            subscription.State ?? string.Empty,
            product?.Id,
            product?.Handle,
            product?.Name,
            priceInCents,
            product?.Interval,
            product?.IntervalUnit,
            subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            subscription.CurrentPeriodEndsAt,
            subscription.CurrentPeriodStartedAt,
            subscription.ActivatedAt,
            subscription.CreatedAt,
            subscription.ExpiresAt,
            subscription.Customer?.Id,
            subscription.Customer?.Reference,
            subscription.PaymentCollectionMethod,
            subscription.BalanceInCents);
    }
}
