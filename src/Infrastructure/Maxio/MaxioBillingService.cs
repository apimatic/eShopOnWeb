using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioBillingService : IMaxioBillingService
{
    private readonly IMaxioApiClient _apiClient;
    private readonly MaxioOptions _options;
    private readonly SubscriptionLockManager _lockManager;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(
        IMaxioApiClient apiClient,
        IOptions<MaxioOptions> options,
        SubscriptionLockManager lockManager,
        ILogger<MaxioBillingService> logger)
    {
        _apiClient = apiClient;
        _options = options.Value;
        _lockManager = lockManager;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new InvalidOperationException(
                "Maxio is not configured. Set Maxio:ProductFamilyHandle (from MAXIO_DEFAULT_PRODUCT_FAMILY or user-secrets).");
        }

        var products = await _apiClient.ListProductsAsync(cancellationToken).ConfigureAwait(false);

        return products
            .Where(product => product.ProductFamily is not null &&
                string.Equals(
                    product.ProductFamily.Handle,
                    _options.ProductFamilyHandle.Trim(),
                    StringComparison.OrdinalIgnoreCase))
            .Where(product => product.ArchivedAt is null)
            .OrderBy(product => product.PriceInCents)
            .ThenBy(product => product.Name, StringComparer.OrdinalIgnoreCase)
            .Select(MapPlan)
            .ToList();
    }

    public async Task<SubscriptionChangeResult> SubscribeAsync(
        BillingUser user,
        string? productHandle,
        int? productId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);

        if (string.IsNullOrWhiteSpace(user.Reference))
        {
            throw new ArgumentException("A user reference is required.", nameof(user));
        }

        if (string.IsNullOrWhiteSpace(productHandle) && !productId.HasValue)
        {
            throw new ArgumentException("A product handle is required.", nameof(productHandle));
        }

        var plans = await GetPlansAsync(cancellationToken).ConfigureAwait(false);

        SubscriptionPlan? plan = null;
        if (!string.IsNullOrWhiteSpace(productHandle))
        {
            var requestedHandle = productHandle.Trim();
            plan = plans.FirstOrDefault(p =>
                string.Equals(p.Handle, requestedHandle, StringComparison.OrdinalIgnoreCase));
        }

        if (plan is null && productId.HasValue)
        {
            plan = plans.FirstOrDefault(p => p.Id == productId.Value);
        }

        if (plan is null)
        {
            throw new SubscriptionPlanNotFoundException(
                !string.IsNullOrWhiteSpace(productHandle)
                    ? productHandle
                    : productId?.ToString() ?? "(unknown)");
        }

        var customerReference = user.Reference.Trim();
        using var lease = await _lockManager
            .AcquireAsync(customerReference, cancellationToken)
            .ConfigureAwait(false);

        var customer = await EnsureCustomerAsync(user, customerReference, cancellationToken)
            .ConfigureAwait(false);

        var subscriptionReference = BuildSubscriptionReference(customerReference, plan.Handle);

        var existing = await _apiClient
            .FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken)
            .ConfigureAwait(false);

        if (existing is not null)
        {
            _logger.LogInformation(
                "Returning existing Maxio subscription {SubscriptionId} for reference {SubscriptionReference}.",
                existing.Id,
                subscriptionReference);

            return new SubscriptionChangeResult(MapSubscription(existing), Created: false);
        }

        try
        {
            var created = await _apiClient
                .CreateSubscriptionAsync(
                    new MaxioCreateSubscription
                    {
                        ProductHandle = plan.Handle,
                        CustomerId = customer.Id,
                        Reference = subscriptionReference,
                        PaymentCollectionMethod = "remittance"
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} for customer {CustomerId} and plan {PlanHandle}.",
                created.Id,
                customer.Id,
                plan.Handle);

            return new SubscriptionChangeResult(MapSubscription(created), Created: true);
        }
        catch (MaxioApiException ex) when (ex.StatusCode is HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict)
        {
            var duplicate = await _apiClient
                .FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken)
                .ConfigureAwait(false);

            if (duplicate is not null)
            {
                return new SubscriptionChangeResult(MapSubscription(duplicate), Created: false);
            }

            throw;
        }
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> GetMySubscriptionsAsync(
        string userReference,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userReference))
        {
            return Array.Empty<SubscriptionDetails>();
        }

        var customer = await _apiClient
            .FindCustomerByReferenceAsync(userReference.Trim(), cancellationToken)
            .ConfigureAwait(false);

        if (customer is null)
        {
            return Array.Empty<SubscriptionDetails>();
        }

        var subscriptions = await _apiClient
            .ListSubscriptionsForCustomerAsync(customer.Id, cancellationToken)
            .ConfigureAwait(false);

        return subscriptions
            .OrderByDescending(subscription => subscription.CreatedAt ?? DateTimeOffset.MinValue)
            .Select(MapSubscription)
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(
        BillingUser user,
        string customerReference,
        CancellationToken cancellationToken)
    {
        var existing = await _apiClient
            .FindCustomerByReferenceAsync(customerReference, cancellationToken)
            .ConfigureAwait(false);

        if (existing is not null)
        {
            return existing;
        }

        try
        {
            var created = await _apiClient
                .CreateCustomerAsync(
                    new MaxioCreateCustomer
                    {
                        FirstName = user.FirstName,
                        LastName = user.LastName,
                        Email = user.Email,
                        Reference = customerReference
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            _logger.LogInformation(
                "Created Maxio customer {CustomerId} for reference {CustomerReference}.",
                created.Id,
                customerReference);

            return created;
        }
        catch (MaxioApiException ex) when (ex.StatusCode is HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict)
        {
            var duplicate = await _apiClient
                .FindCustomerByReferenceAsync(customerReference, cancellationToken)
                .ConfigureAwait(false);

            if (duplicate is not null)
            {
                return duplicate;
            }

            throw;
        }
    }

    private static string BuildSubscriptionReference(string customerReference, string productHandle)
    {
        return $"{customerReference}#{productHandle}";
    }

    private static SubscriptionPlan MapPlan(MaxioProduct product)
    {
        var priceInCents = product.PriceInCents;

        return new SubscriptionPlan(
            Id: product.Id,
            Handle: product.Handle ?? string.Empty,
            Name: product.Name ?? product.Handle ?? string.Empty,
            Description: product.Description,
            PriceInCents: priceInCents,
            Price: priceInCents / 100m,
            Interval: product.Interval,
            IntervalUnit: product.IntervalUnit ?? string.Empty,
            PricePointId: product.PricePointId,
            PricePointHandle: product.PricePointHandle);
    }

    private static SubscriptionDetails MapSubscription(MaxioSubscription subscription)
    {
        var priceInCents = subscription.ProductPriceInCents
            ?? subscription.Product?.PriceInCents
            ?? 0;

        return new SubscriptionDetails(
            Id: subscription.Id,
            Reference: subscription.Reference,
            CustomerId: subscription.Customer?.Id ?? 0,
            PlanId: subscription.Product?.Id ?? 0,
            PlanHandle: subscription.Product?.Handle,
            PlanName: subscription.Product?.Name,
            PriceInCents: priceInCents,
            Price: priceInCents / 100m,
            Currency: subscription.Currency,
            Interval: subscription.Product?.Interval,
            IntervalUnit: subscription.Product?.IntervalUnit,
            State: subscription.State ?? "unknown",
            NextBillingDate: subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            NextAssessmentAt: subscription.NextAssessmentAt,
            CurrentPeriodEndsAt: subscription.CurrentPeriodEndsAt,
            CurrentPeriodStartedAt: subscription.CurrentPeriodStartedAt,
            CreatedAt: subscription.CreatedAt,
            ActivatedAt: subscription.ActivatedAt,
            CanceledAt: subscription.CanceledAt,
            ExpiresAt: subscription.ExpiresAt,
            TrialStartedAt: subscription.TrialStartedAt,
            TrialEndedAt: subscription.TrialEndedAt,
            CancelAtEndOfPeriod: subscription.CancelAtEndOfPeriod,
            PaymentCollectionMethod: subscription.PaymentCollectionMethod,
            ProductPricePointId: subscription.ProductPricePointId);
    }
}
