using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Services.Maxio.Models;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio;

/// <inheritdoc />
public class MaxioBillingService : IMaxioBillingService
{
    /// <summary>
    /// Prefix for the Maxio customer "reference" so eShopOnWeb customers are identifiable
    /// on a shared Maxio site. The remainder is the eShopOnWeb user id (immutable), which
    /// makes customer lookup/creation idempotent.
    /// </summary>
    private const string ReferencePrefix = "eshop-";

    /// <summary>
    /// Subscription states (spec: Subscription-State.yaml) that represent an ongoing
    /// customer/plan relationship. End-of-life states (canceled, expired, failed_to_create,
    /// trial_ended, unpaid) deliberately do not count, so a user can re-subscribe after
    /// cancellation. Transient creation/assessment states are included so a double-clicked
    /// request that lands mid-creation does not enroll twice.
    /// </summary>
    private static readonly HashSet<string> OngoingStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "active",
        "trialing",
        "pending",
        "assessing",
        "past_due",
        "soft_failure",
        "on_hold",
        "suspended"
    };

    private readonly IMaxioBillingClient _client;
    private readonly string? _productFamilyHandle;
    private readonly IAppLogger<MaxioBillingService> _logger;

    public MaxioBillingService(IMaxioBillingClient client, IOptions<MaxioOptions> options, IAppLogger<MaxioBillingService> logger)
    {
        _client = client;
        _productFamilyHandle = options.Value.ProductFamilyHandle;
        _logger = logger;
    }

    public async Task<IReadOnlyList<MaxioProduct>> GetAvailablePlansAsync(CancellationToken cancellationToken = default)
    {
        var products = await _client.ListProductsAsync(cancellationToken);

        return products
            .Where(product => product.ArchivedAt is null)
            .Where(product => string.IsNullOrWhiteSpace(_productFamilyHandle) ||
                              string.Equals(product.ProductFamily?.Handle, _productFamilyHandle, StringComparison.OrdinalIgnoreCase))
            .OrderBy(product => product.PriceInCents)
            .ThenBy(product => product.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<MaxioSubscribeResult?> SubscribeAsync(MaxioSubscriber subscriber, string? planHandle, long? planId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(planHandle) && planId is null)
        {
            throw new ArgumentException("Either planHandle or planId must be provided.", nameof(planHandle));
        }

        var plans = await GetAvailablePlansAsync(cancellationToken);
        var plan = ResolvePlan(plans, planHandle, planId);
        if (plan is null)
        {
            return null;
        }

        var customer = await EnsureCustomerAsync(subscriber, cancellationToken);

        // Idempotency: reuse an ongoing subscription to the same plan instead of enrolling twice.
        var existing = (await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken))
            .FirstOrDefault(subscription =>
                subscription.Product is not null &&
                OngoingStates.Contains(subscription.State ?? string.Empty) &&
                (subscription.Product.Id == plan.Id ||
                 (!string.IsNullOrEmpty(subscription.Product.Handle) &&
                  string.Equals(subscription.Product.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))));

        if (existing is not null)
        {
            _logger.LogInformation(
                "User {UserId} already has an ongoing subscription {SubscriptionId} to plan {PlanHandle}; returning it.",
                subscriber.UserId, existing.Id, plan.Handle);
            return new MaxioSubscribeResult(existing, Created: false);
        }

        var created = await _client.CreateSubscriptionAsync(new MaxioNewSubscription
        {
            CustomerId = customer.Id,
            ProductHandle = plan.Handle,
            // Remittance (invoice billing) collection: invoices are issued without attempting a
            // signup payment, so enrollment works with no card on file. The plans are seeded
            // with "payment method not required"; automatic collection would demand a payment
            // method for the initial balance and fail with 422.
            PaymentCollectionMethod = "remittance",
            Reference = $"{ReferencePrefix}{subscriber.UserId}-{plan.Handle ?? plan.Id.ToString()}"
        }, cancellationToken);

        _logger.LogInformation(
            "User {UserId} subscribed to plan {PlanHandle} (Maxio subscription {SubscriptionId}, customer {CustomerId}).",
            subscriber.UserId, plan.Handle, created.Id, customer.Id);

        return new MaxioSubscribeResult(created, Created: true);
    }

    public async Task<IReadOnlyList<MaxioSubscription>> GetSubscriptionsAsync(MaxioSubscriber subscriber,
        CancellationToken cancellationToken = default)
    {
        var customer = await _client.FindCustomerByReferenceAsync(BuildReference(subscriber), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<MaxioSubscription>();
        }

        return await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
    }

    /// <summary>
    /// Looks the customer up by reference and creates it when missing. A 422 on create is
    /// re-checked against the lookup endpoint to absorb the race where a concurrent request
    /// created the same customer (references are unique in Maxio).
    /// </summary>
    private async Task<MaxioCustomer> EnsureCustomerAsync(MaxioSubscriber subscriber, CancellationToken cancellationToken)
    {
        var reference = BuildReference(subscriber);

        var existing = await _client.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var (firstName, lastName) = DeriveName(subscriber);

        try
        {
            return await _client.CreateCustomerAsync(new MaxioNewCustomer
            {
                FirstName = firstName,
                LastName = lastName,
                Email = subscriber.Email,
                Reference = reference
            }, cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == 422)
        {
            var raced = await _client.FindCustomerByReferenceAsync(reference, cancellationToken);
            if (raced is not null)
            {
                return raced;
            }

            throw;
        }
    }

    private static MaxioProduct? ResolvePlan(IReadOnlyList<MaxioProduct> plans, string? planHandle, long? planId)
    {
        if (!string.IsNullOrWhiteSpace(planHandle))
        {
            return plans.FirstOrDefault(plan =>
                string.Equals(plan.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        return plans.FirstOrDefault(plan => plan.Id == planId);
    }

    private static string BuildReference(MaxioSubscriber subscriber) => $"{ReferencePrefix}{subscriber.UserId}";

    /// <summary>
    /// eShopOnWeb's IdentityUser carries no first/last name, so derive a display name from the
    /// email local part (e.g. "jane.doe@..." -> Jane Doe) for the Maxio customer record.
    /// </summary>
    private static (string FirstName, string LastName) DeriveName(MaxioSubscriber subscriber)
    {
        var localPart = subscriber.Email.Split('@')[0];
        var parts = localPart
            .Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(Capitalize)
            .Where(part => part.Length > 0)
            .ToList();

        return parts.Count switch
        {
            0 => ("Subscriber", "EShop"),
            1 => (parts[0], "Subscriber"),
            _ => (parts[0], parts[1])
        };

        static string Capitalize(string value) =>
            char.ToUpperInvariant(value[0]) + value[1..].ToLowerInvariant();
    }
}