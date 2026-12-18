using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> UserLocks =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> EndedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "failed_to_create",
        "trial_ended"
    };

    private readonly IMaxioBillingClient _maxioClient;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        IMaxioBillingClient maxioClient,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _maxioClient = maxioClient;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        EnsureProductFamilyConfigured();

        var products = await _maxioClient.ListProductsAsync(_settings.ProductFamilyHandle, cancellationToken)
            .ConfigureAwait(false);

        return products
            .Where(p => p.ArchivedAt is null)
            .OrderBy(p => p.PriceInCents)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(MapPlan)
            .ToList();
    }

    public async Task<SubscriptionSignupResult> SubscribeAsync(
        string userReference,
        string email,
        string firstName,
        string lastName,
        string productHandle,
        CancellationToken cancellationToken = default)
    {
        EnsureProductFamilyConfigured();

        if (string.IsNullOrWhiteSpace(userReference))
        {
            throw new ArgumentException("A user reference is required.", nameof(userReference));
        }

        if (string.IsNullOrWhiteSpace(productHandle))
        {
            throw new ArgumentException("A plan handle is required.", nameof(productHandle));
        }

        var normalizedHandle = productHandle.Trim();
        var userLock = UserLocks.GetOrAdd(userReference, _ => new SemaphoreSlim(1, 1));
        await userLock.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var product = await _maxioClient.ReadProductByHandleAsync(normalizedHandle, cancellationToken)
                .ConfigureAwait(false);

            if (product is null || product.ArchivedAt is not null)
            {
                throw new MaxioPlanNotFoundException($"Subscription plan '{normalizedHandle}' was not found.");
            }

            if (!string.IsNullOrWhiteSpace(product.ProductFamily?.Handle)
                && !string.Equals(product.ProductFamily.Handle, _settings.ProductFamilyHandle.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                throw new MaxioPlanNotFoundException($"Subscription plan '{normalizedHandle}' was not found.");
            }

            var customer = await EnsureCustomerAsync(userReference, email, firstName, lastName, cancellationToken)
                .ConfigureAwait(false);

            var existingSubscriptions = await _maxioClient.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken)
                .ConfigureAwait(false);

            var existing = existingSubscriptions.FirstOrDefault(s =>
                IsSamePlan(s, product)
                && !EndedStates.Contains(s.State ?? string.Empty));

            if (existing is not null)
            {
                _logger.LogInformation(
                    "Reusing existing Maxio subscription {SubscriptionId} for customer {CustomerId} and plan {PlanHandle}.",
                    existing.Id,
                    customer.Id,
                    normalizedHandle);
                return new SubscriptionSignupResult(MapSubscription(existing, product), created: false);
            }

            var subscriptionReference = $"eshopweb-{Guid.NewGuid():N}";
            var paymentCollectionMethod = product.RequireCreditCard ? "automatic" : "remittance";
            var created = await _maxioClient.CreateSubscriptionAsync(
                normalizedHandle,
                customer.Id,
                subscriptionReference,
                paymentCollectionMethod,
                cancellationToken).ConfigureAwait(false);

            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} for customer {CustomerId} and plan {PlanHandle}.",
                created.Id,
                customer.Id,
                normalizedHandle);

            return new SubscriptionSignupResult(MapSubscription(created, product), created: true);
        }
        finally
        {
            userLock.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionInfo>> GetSubscriptionsAsync(
        string userReference,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userReference))
        {
            throw new ArgumentException("A user reference is required.", nameof(userReference));
        }

        var customer = await _maxioClient.FindCustomerByReferenceAsync(userReference, cancellationToken)
            .ConfigureAwait(false);

        if (customer is null)
        {
            return Array.Empty<SubscriptionInfo>();
        }

        var subscriptions = await _maxioClient.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken)
            .ConfigureAwait(false);

        return subscriptions
            .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(s => s.Id)
            .Select(s => MapSubscription(s, null))
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(
        string userReference,
        string email,
        string firstName,
        string lastName,
        CancellationToken cancellationToken)
    {
        var existing = await _maxioClient.FindCustomerByReferenceAsync(userReference, cancellationToken)
            .ConfigureAwait(false);
        if (existing is not null)
        {
            return existing;
        }

        try
        {
            var created = await _maxioClient.CreateCustomerAsync(
                string.IsNullOrWhiteSpace(firstName) ? "eShop" : firstName.Trim(),
                string.IsNullOrWhiteSpace(lastName) ? "Customer" : lastName.Trim(),
                email.Trim(),
                userReference,
                cancellationToken).ConfigureAwait(false);

            _logger.LogInformation("Created Maxio customer {CustomerId}.", created.Id);
            return created;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == 422)
        {
            var raced = await _maxioClient.FindCustomerByReferenceAsync(userReference, cancellationToken)
                .ConfigureAwait(false);
            if (raced is not null)
            {
                return raced;
            }

            throw;
        }
    }

    private void EnsureProductFamilyConfigured()
    {
        if (!_settings.HasProductFamily)
        {
            throw new MaxioConfigurationException("Maxio product family handle is not configured. Set the Maxio:ProductFamilyHandle configuration value.");
        }
    }

    private static bool IsSamePlan(MaxioSubscription subscription, MaxioProduct product)
    {
        if (subscription.Product is not null)
        {
            if (subscription.Product.Id == product.Id)
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(subscription.Product.Handle)
                && !string.IsNullOrWhiteSpace(product.Handle)
                && string.Equals(subscription.Product.Handle, product.Handle, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static SubscriptionPlan MapPlan(MaxioProduct product)
    {
        return new SubscriptionPlan
        {
            Id = product.Id,
            Handle = product.Handle ?? string.Empty,
            Name = product.Name,
            Description = product.Description,
            PriceInCents = product.PriceInCents,
            Price = product.PriceInCents / 100m,
            Interval = product.Interval,
            IntervalUnit = product.IntervalUnit,
            RequireCreditCard = product.RequireCreditCard,
            Taxable = product.Taxable,
            InitialChargeInCents = product.InitialChargeInCents,
            TrialInterval = product.TrialInterval,
            TrialIntervalUnit = product.TrialIntervalUnit,
            TrialPriceInCents = product.TrialPriceInCents,
            Archived = product.ArchivedAt is not null
        };
    }

    private static SubscriptionInfo MapSubscription(MaxioSubscription subscription, MaxioProduct? fallbackProduct)
    {
        var product = subscription.Product ?? fallbackProduct;
        var priceInCents = subscription.ProductPriceInCents
            ?? product?.PriceInCents
            ?? 0;

        return new SubscriptionInfo
        {
            Id = subscription.Id,
            ProductId = product?.Id,
            PlanHandle = product?.Handle,
            PlanName = product?.Name,
            PriceInCents = priceInCents,
            Price = priceInCents / 100m,
            Interval = product?.Interval,
            IntervalUnit = product?.IntervalUnit,
            State = subscription.State ?? string.Empty,
            NextBillingDate = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
            CreatedAt = subscription.CreatedAt,
            ActivatedAt = subscription.ActivatedAt,
            ExpiresAt = subscription.ExpiresAt,
            CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod,
            CustomerId = subscription.Customer?.Id,
            CustomerReference = subscription.Customer?.Reference
        };
    }
}
