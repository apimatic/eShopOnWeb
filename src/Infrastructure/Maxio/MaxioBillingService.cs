using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Maxio implementation of recurring-subscription billing. Maxio is the system
/// of record; no billing state is duplicated in the eShopOnWeb database.
///
/// Idempotency:
/// - Customers use a stable reference derived from the eShopOnWeb user id.
///   A lookup-then-create with a unique-reference conflict fallback guarantees
///   one Maxio customer per user.
/// - Subscriptions use a deterministic reference derived from user id + plan
///   handle. A per-customer lock stripe serializes concurrent requests
///   (double-clicks), and the deterministic reference plus a pre-create lookup
///   makes retries idempotent across process restarts.
/// </summary>
public sealed class MaxioBillingService : ISubscriptionBillingService
{
    // A fixed set of lock stripes keeps concurrent subscribe requests for the
    // same user serialized without an unbounded per-user lock dictionary.
    private static readonly SemaphoreSlim[] CustomerGates =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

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
        var familyHandle = _options.GetRequiredProductFamilyHandle();
        var families = await _client.GetProductFamiliesAsync(cancellationToken);
        var family = families.FirstOrDefault(
            f => string.Equals(f.Handle, familyHandle, StringComparison.OrdinalIgnoreCase));

        if (family is null)
        {
            throw new BillingConfigurationException(
                $"The configured Maxio product family '{familyHandle}' was not found on this site.");
        }

        var products = await _client.GetProductsForFamilyAsync(family.Id, cancellationToken);

        return products
            // This integration enrolls without capturing a payment method, so
            // only expose plans that can be subscribed to cardlessly.
            .Where(p => p.ArchivedAt is null
                        && !string.IsNullOrWhiteSpace(p.Handle)
                        && p.RequireCreditCard != true)
            .Select(MapPlan)
            .OrderBy(p => p.PriceInCents)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(
        SubscriberIdentity subscriber,
        string? planHandle,
        CancellationToken cancellationToken = default)
    {
        var gate = GetCustomerGate(subscriber.CustomerReference);
        await gate.WaitAsync(cancellationToken);

        try
        {
            var plans = await GetAvailablePlansAsync(cancellationToken);
            var plan = ResolvePlan(plans, planHandle);

            var (customer, customerCreated) = await EnsureCustomerAsync(subscriber, cancellationToken);
            var baseReference = BuildSubscriptionReference(subscriber.UserId, plan.Handle);

            var existing = await _client.GetSubscriptionByReferenceAsync(baseReference, cancellationToken);
            if (existing is not null && IsLive(existing.State))
            {
                return new SubscribeResult(MapSubscription(existing, plan), customerCreated, AlreadyExisted: true);
            }

            // Protect against duplicates created outside this integration (or by an
            // earlier version of the reference scheme) before creating a new one.
            var existingForPlan = await FindLiveSubscriptionForPlanAsync(customer.Id, plan.Handle, cancellationToken);
            if (existingForPlan is not null)
            {
                return new SubscribeResult(MapSubscription(existingForPlan, plan), customerCreated, AlreadyExisted: true);
            }

            // A canceled/expired subscription may still own the deterministic
            // reference, so start a fresh reference for the re-subscription.
            var reference = existing is null ? baseReference : $"{baseReference}-{Guid.NewGuid():N}";

            // Cardless plans must not use automatic collection: with no payment
            // profile on file the provider rejects the initial balance. Invoice
            // collection is the documented way to enroll without capturing a
            // card, so select the mode that matches the site's invoicing model.
            var paymentCollectionMethod = plan.RequiresPaymentMethod
                ? null
                : await GetCardlessPaymentCollectionMethodAsync(cancellationToken);

            try
            {
                var created = await _client.CreateSubscriptionAsync(new MaxioNewSubscription
                {
                    ProductHandle = plan.Handle,
                    CustomerId = customer.Id,
                    Reference = reference,
                    PaymentCollectionMethod = paymentCollectionMethod
                }, cancellationToken);

                _logger.LogInformation(
                    "Created Maxio subscription {SubscriptionId} for customer {CustomerId} on plan {PlanHandle}.",
                    created.Id,
                    customer.Id,
                    plan.Handle);

                return new SubscribeResult(MapSubscription(created, plan), customerCreated, AlreadyExisted: false);
            }
            catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                // Another request may have won the race between our lookup and
                // create. Return that subscription if it now exists.
                var recovered = await FindLiveSubscriptionForPlanAsync(customer.Id, plan.Handle, cancellationToken);
                if (recovered is not null)
                {
                    return new SubscribeResult(MapSubscription(recovered, plan), customerCreated, AlreadyExisted: true);
                }

                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionSummary>> GetSubscriptionsAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        var reference = SubscriberIdentity.BuildCustomerReference(userId);
        var customer = await _client.GetCustomerByReferenceAsync(reference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionSummary>();
        }

        var subscriptions = await _client.GetCustomerSubscriptionsAsync(customer.Id, cancellationToken);

        return subscriptions
            .Select(s => MapSubscription(s))
            .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .ToList();
    }

    private async Task<(MaxioCustomer Customer, bool Created)> EnsureCustomerAsync(
        SubscriberIdentity subscriber,
        CancellationToken cancellationToken)
    {
        var reference = subscriber.CustomerReference;
        var existing = await _client.GetCustomerByReferenceAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return (existing, false);
        }

        var newCustomer = new MaxioNewCustomer
        {
            FirstName = subscriber.FirstName,
            LastName = subscriber.LastName,
            Email = subscriber.Email,
            Reference = reference
        };

        try
        {
            var created = await _client.CreateCustomerAsync(newCustomer, cancellationToken);
            _logger.LogInformation("Created Maxio customer {CustomerId} for eShopOnWeb user {UserId}.", created.Id, subscriber.UserId);
            return (created, true);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // A concurrent request may have created the customer first. Maxio
            // enforces a unique reference, so read the winner back.
            var afterConflict = await _client.GetCustomerByReferenceAsync(reference, cancellationToken);
            if (afterConflict is not null)
            {
                return (afterConflict, false);
            }

            throw;
        }
    }

    private async Task<string> GetCardlessPaymentCollectionMethodAsync(CancellationToken cancellationToken)
    {
        var site = await _client.GetSiteAsync(cancellationToken);
        return site?.RelationshipInvoicingEnabled == true ? "remittance" : "invoice";
    }

    private async Task<MaxioSubscription?> FindLiveSubscriptionForPlanAsync(
        int customerId,
        string planHandle,
        CancellationToken cancellationToken)
    {
        var subscriptions = await _client.GetCustomerSubscriptionsAsync(customerId, cancellationToken);
        return subscriptions.FirstOrDefault(
            s => string.Equals(s.Product?.Handle, planHandle, StringComparison.OrdinalIgnoreCase)
                 && IsLive(s.State));
    }

    private static SubscriptionPlan ResolvePlan(IReadOnlyList<SubscriptionPlan> plans, string? planHandle)
    {
        if (plans.Count == 0)
        {
            throw new BillingConfigurationException(
                "No subscription plans are available in the configured Maxio product family.");
        }

        if (!string.IsNullOrWhiteSpace(planHandle))
        {
            return plans.FirstOrDefault(
                       p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
                   ?? throw new SubscriptionPlanNotFoundException(planHandle);
        }

        // No handle supplied: use the premium plan as the default subscribe
        // target (deterministic and independent of catalog-specific handles).
        return plans
            .OrderByDescending(p => p.PriceInCents)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .First();
    }

    private static SubscriptionPlan MapPlan(MaxioProduct product) =>
        new(
            product.Handle!,
            string.IsNullOrWhiteSpace(product.Name) ? product.Handle! : product.Name!,
            product.Description,
            product.PriceInCents ?? 0,
            product.Interval ?? 1,
            product.IntervalUnit ?? "month",
            product.RequireCreditCard ?? false,
            product.TrialInterval,
            product.TrialIntervalUnit,
            product.TrialPriceInCents);

    private static SubscriptionSummary MapSubscription(MaxioSubscription subscription, SubscriptionPlan? plan = null)
    {
        var priceInCents = subscription.Product?.PriceInCents
                           ?? subscription.ProductPriceInCents
                           ?? plan?.PriceInCents;

        var nextBillingDate = subscription.NextAssessmentAt
                              ?? subscription.NextBillingAt
                              ?? subscription.CurrentPeriodEndsAt;

        return new SubscriptionSummary(
            subscription.Id,
            subscription.Reference,
            subscription.Product?.Handle ?? plan?.Handle,
            subscription.Product?.Name ?? plan?.Name,
            priceInCents,
            string.IsNullOrWhiteSpace(subscription.State) ? "unknown" : subscription.State!,
            nextBillingDate,
            subscription.CurrentPeriodEndsAt,
            subscription.ActivatedAt,
            subscription.CreatedAt);
    }

    private static SemaphoreSlim GetCustomerGate(string customerReference)
    {
        var index = (uint)StringComparer.Ordinal.GetHashCode(customerReference) % (uint)CustomerGates.Length;
        return CustomerGates[index];
    }

    private static string BuildSubscriptionReference(string userId, string planHandle)
    {
        var hash = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes($"{userId}|{planHandle.ToLowerInvariant()}")))
            [..16]
            .ToLowerInvariant();

        return $"eshop-sub-{userId}-{hash}";
    }

    private static bool IsLive(string? state) =>
        !string.Equals(state, "canceled", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(state, "expired", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(state, "purged", StringComparison.OrdinalIgnoreCase);
}