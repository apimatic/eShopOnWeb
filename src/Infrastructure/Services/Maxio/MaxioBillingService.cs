using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio;

/// <summary>
/// Orchestrates Maxio as the billing system of record. Idempotency is achieved with
/// stable Maxio <c>reference</c> values rather than a local mapping table, so it
/// survives application restarts and in-memory database resets.
/// </summary>
public sealed class MaxioBillingService : IMaxioBillingService
{
    private readonly IMaxioClient _client;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(
        IMaxioClient client,
        IOptions<MaxioOptions> options,
        ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetAvailablePlansAsync(CancellationToken cancellationToken = default)
    {
        var family = await _client.GetProductFamilyByHandleAsync(_options.ProductFamilyHandle, cancellationToken)
            .ConfigureAwait(false);

        if (family is null)
        {
            throw new MaxioBillingException(
                StatusCodes.NotFound,
                $"The configured Maxio product family '{_options.ProductFamilyHandle}' was not found.");
        }

        var products = await _client.ListProductsAsync(cancellationToken).ConfigureAwait(false);
        return products
            .Where(p => !string.IsNullOrWhiteSpace(p.Handle)
                && p.ArchivedAt is null
                && BelongsToFamily(p, family))
            .Select(MapPlan)
            .OrderBy(p => p.Price)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<SubscriptionDetails> SubscribeAsync(
        SubscriptionOwner owner,
        string planHandle,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new MaxioBillingException(StatusCodes.BadRequest, "A plan handle is required.");
        }

        var plans = await GetAvailablePlansAsync(cancellationToken).ConfigureAwait(false);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase));
        if (plan is null)
        {
            throw new MaxioBillingException(
                StatusCodes.NotFound,
                $"Plan '{planHandle}' is not available in the configured Maxio product family.");
        }

        var subscriptionReference = BuildSubscriptionReference(owner.Reference, plan.Handle);
        var existing = await _client.GetSubscriptionByReferenceAsync(subscriptionReference, cancellationToken)
            .ConfigureAwait(false);
        if (existing is not null)
        {
            _logger.LogInformation("Returning existing Maxio subscription {Reference} for an idempotent subscribe request.", subscriptionReference);
            return MapSubscription(existing);
        }

        var customer = await EnsureCustomerAsync(owner, cancellationToken).ConfigureAwait(false);

        try
        {
            var created = await _client.CreateSubscriptionAsync(
                new MaxioCreateSubscriptionRequest
                {
                    Subscription = new MaxioCreateSubscription
                    {
                        ProductHandle = plan.Handle,
                        CustomerId = customer.Id,
                        Reference = subscriptionReference
                    }
                },
                cancellationToken).ConfigureAwait(false);

            return MapSubscription(created);
        }
        catch (MaxioApiException ex) when (ex.StatusCode is HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict)
        {
            // Concurrent double-clicks: Maxio rejects the second insert, so read back
            // the subscription the first request created instead of failing the user.
            var raced = await _client.GetSubscriptionByReferenceAsync(subscriptionReference, cancellationToken)
                .ConfigureAwait(false);
            if (raced is not null)
            {
                return MapSubscription(raced);
            }

            throw;
        }
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> GetSubscriptionsAsync(
        SubscriptionOwner owner,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(owner);

        var customer = await _client.GetCustomerByReferenceAsync(owner.Reference, cancellationToken)
            .ConfigureAwait(false);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDetails>();
        }

        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken)
            .ConfigureAwait(false);

        var prefix = owner.Reference + ":";
        return subscriptions
            .Where(s => s.Reference is not null && s.Reference.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(MapSubscription)
            .OrderByDescending(s => s.Id)
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(SubscriptionOwner owner, CancellationToken cancellationToken)
    {
        var existing = await _client.GetCustomerByReferenceAsync(owner.Reference, cancellationToken)
            .ConfigureAwait(false);
        if (existing is not null)
        {
            return existing;
        }

        try
        {
            return await _client.CreateCustomerAsync(
                new MaxioCreateCustomerRequest
                {
                    Customer = new MaxioCreateCustomer
                    {
                        FirstName = owner.FirstName,
                        LastName = owner.LastName,
                        Email = owner.Email,
                        Reference = owner.Reference
                    }
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (MaxioApiException ex) when (ex.StatusCode is HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict)
        {
            // Maxio enforces uniqueness on customer.reference. Another request may
            // have created it between our lookup and insert.
            var raced = await _client.GetCustomerByReferenceAsync(owner.Reference, cancellationToken)
                .ConfigureAwait(false);
            if (raced is not null)
            {
                return raced;
            }

            throw;
        }
    }

    private static string BuildSubscriptionReference(string ownerReference, string planHandle)
        => $"{ownerReference}:{planHandle.ToLowerInvariant()}";

    private static bool BelongsToFamily(MaxioProduct product, MaxioProductFamily family)
    {
        var nested = product.ProductFamily;
        if (nested is null)
        {
            return false;
        }

        // Handles are stable; numeric ids are not. Only fall back to the id when a
        // product's response omits its family handle.
        return string.Equals(nested.Handle, family.Handle, StringComparison.OrdinalIgnoreCase)
            || (string.IsNullOrWhiteSpace(nested.Handle) && nested.Id != 0 && nested.Id == family.Id);
    }

    private static SubscriptionPlan MapPlan(MaxioProduct product) => new(
        Handle: product.Handle!,
        Name: product.Name ?? product.Handle!,
        Description: product.Description,
        Price: ToAmount(product.PriceInCents),
        Interval: product.Interval ?? 1,
        IntervalUnit: product.IntervalUnit ?? "month",
        InitialCharge: product.InitialChargeInCents is null ? null : ToAmount(product.InitialChargeInCents),
        TrialPrice: product.TrialPriceInCents is null ? null : ToAmount(product.TrialPriceInCents),
        TrialInterval: product.TrialInterval,
        TrialIntervalUnit: product.TrialIntervalUnit,
        RequiresPaymentMethod: product.RequireCreditCard ?? false,
        PricePointName: product.ProductPricePointName,
        ProductFamilyHandle: product.ProductFamily?.Handle ?? string.Empty);

    private static SubscriptionDetails MapSubscription(MaxioSubscription subscription) => new(
        Id: subscription.Id,
        Reference: subscription.Reference ?? string.Empty,
        State: subscription.State ?? string.Empty,
        PlanHandle: subscription.Product?.Handle ?? string.Empty,
        PlanName: subscription.Product?.Name ?? string.Empty,
        Price: ToAmount(subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0),
        Interval: subscription.Product?.Interval ?? 1,
        IntervalUnit: subscription.Product?.IntervalUnit ?? "month",
        PricePointName: subscription.Product?.ProductPricePointName,
        NextBillingDate: ParseDate(subscription.CurrentPeriodEndsAt) ?? ParseDate(subscription.NextAssessmentAt),
        CurrentPeriodEndsAt: ParseDate(subscription.CurrentPeriodEndsAt),
        ActivatedAt: ParseDate(subscription.ActivatedAt),
        CustomerId: subscription.Customer?.Id ?? 0);

    private static decimal ToAmount(long? cents)
        => cents is null ? 0m : cents.Value / 100m;

    private static DateTimeOffset? ParseDate(string? value)
        => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;

    private static class StatusCodes
    {
        public const int BadRequest = 400;
        public const int NotFound = 404;
    }
}
