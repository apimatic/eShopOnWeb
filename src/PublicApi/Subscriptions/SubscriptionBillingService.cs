using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <inheritdoc />
public interface ISubscriptionBillingService
{
    Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken);

    Task<SubscribeOutcome> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken);

    Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(string userName, CancellationToken cancellationToken);
}

/// <summary>
/// Orchestrates Maxio billing for an eShopOnWeb identity. Maxio remains the system of
/// record: the eShop user is mapped by a namespaced Maxio <c>reference</c> value, so no
/// local subscription database is required.
/// </summary>
public sealed class SubscriptionBillingService : ISubscriptionBillingService
{
    private const string CustomerReferencePrefix = "eshoponweb:customer:";
    private const string SubscriptionReferencePrefix = "eshoponweb:subscription:";

    private readonly IMaxioBillingClient _client;
    private readonly SubscriptionOperationGate _gate;
    private readonly ILogger<SubscriptionBillingService> _logger;

    public SubscriptionBillingService(
        IMaxioBillingClient client,
        SubscriptionOperationGate gate,
        ILogger<SubscriptionBillingService> logger)
    {
        _client = client;
        _gate = gate;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var products = await _client.ListProductsAsync(cancellationToken);
        var site = await _client.GetSiteAsync(cancellationToken);

        return products
            .Where(product => !product.RequireCreditCard)
            .Select(product => new SubscriptionPlanDto
            {
                Handle = product.Handle!,
                Name = product.Name,
                Description = product.Description,
                PricePointHandle = product.ProductPricePointHandle,
                PriceInCents = product.PriceInCents,
                Price = ToPrice(product.PriceInCents),
                Currency = site.Currency,
                Interval = product.Interval,
                IntervalUnit = product.IntervalUnit
            })
            .ToList();
    }

    public async Task<SubscribeOutcome> SubscribeAsync(
        string userName,
        string planHandle,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new SubscriptionPlanNotFoundException(planHandle);

        var subscriptionReference = SubscriptionReference(userName, planHandle);
        using var lease = await _gate.EnterAsync(subscriptionReference, cancellationToken);

        // Verify the plan against the configured family so callers cannot subscribe to
        // an arbitrary Maxio product by guessing its handle.
        var plan = (await GetPlansAsync(cancellationToken))
            .FirstOrDefault(candidate => string.Equals(candidate.Handle, planHandle, StringComparison.Ordinal));
        if (plan is null)
            throw new SubscriptionPlanNotFoundException(planHandle);

        var existing = await _client.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
        if (existing is not null)
        {
            _logger.LogInformation(
                "Subscription reference already exists; returning the existing subscription instead of creating a duplicate.");
            return new SubscribeOutcome(ToDto(existing, plan.Currency), Created: false);
        }

        var customerReference = CustomerReference(userName);
        var customer = await _client.FindCustomerByReferenceAsync(customerReference, cancellationToken)
            ?? await _client.CreateCustomerAsync(
                customerReference,
                NormalizeEmail(userName),
                StableUniquenessToken(customerReference),
                cancellationToken);

        var site = await _client.GetSiteAsync(cancellationToken);
        var paymentCollectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";

        var subscription = await _client.CreateSubscriptionAsync(
            customer.Id,
            plan.Handle,
            subscriptionReference,
            paymentCollectionMethod,
            StableUniquenessToken(subscriptionReference),
            cancellationToken);

        return new SubscribeOutcome(ToDto(subscription, plan.Currency), Created: true);
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(
        string userName,
        CancellationToken cancellationToken)
    {
        var customer = await _client.FindCustomerByReferenceAsync(CustomerReference(userName), cancellationToken);
        if (customer is null)
            return Array.Empty<SubscriptionDto>();

        var site = await _client.GetSiteAsync(cancellationToken);
        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.Select(subscription => ToDto(subscription, site.Currency)).ToList();
    }

    private static SubscriptionDto ToDto(MaxioSubscription subscription, string currency)
    {
        var cents = subscription.ProductPriceInCents;
        return new SubscriptionDto
        {
            Id = subscription.Id,
            Reference = subscription.Reference ?? string.Empty,
            State = subscription.State,
            PlanHandle = subscription.Product?.Handle ?? string.Empty,
            PlanName = subscription.Product?.Name ?? string.Empty,
            PriceInCents = cents,
            Price = ToPrice(cents),
            Currency = currency,
            NextBillingAt = subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt,
            CurrentPeriodStartsAt = subscription.CurrentPeriodStartsAt,
            CreatedAt = subscription.CreatedAt,
            PaymentCollectionMethod = subscription.PaymentCollectionMethod ?? string.Empty
        };
    }

    private static decimal ToPrice(long cents) => cents / 100m;

    private static string CustomerReference(string userName) => CustomerReferencePrefix + userName;

    private static string SubscriptionReference(string userName, string planHandle) =>
        $"{SubscriptionReferencePrefix}{userName}:{planHandle}";

    private static string NormalizeEmail(string userName) =>
        userName.Contains('@') ? userName : $"{userName}@eshoponweb.local";

    /// <summary>
    /// A deterministic UUID derived from the logical operation. Maxio rejects a repeated
    /// token within its 60-minute duplicate-prevention window, which makes retries from
    /// different app instances safe; the client reconciles a 409 by reference lookup.
    /// </summary>
    private static string StableUniquenessToken(string reference)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(reference));
        hash[6] = (byte)((hash[6] & 0x0f) | 0x50);
        hash[8] = (byte)((hash[8] & 0x3f) | 0x80);
        return new Guid(hash.AsSpan(0, 16)).ToString();
    }
}
