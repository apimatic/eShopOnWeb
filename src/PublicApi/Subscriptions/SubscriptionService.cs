using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Orchestrates the subscription flows on top of Maxio, which remains the system
/// of record. Idempotency is anchored on deterministic Maxio references:
/// Maxio enforces customer-reference uniqueness site-wide and subscription-reference
/// uniqueness, so a repeated request resolves to the original records instead of
/// creating duplicates.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private const string RemittanceCollectionMethod = "remittance";
    private const int DuplicateReferenceStatus = 422;
    private const string DuplicateReferenceMessage = "must be unique";

    private readonly IMaxioClient _client;
    private readonly IOptions<MaxioSettings> _settings;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(IMaxioClient client, IOptions<MaxioSettings> settings, ILogger<SubscriptionService> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    public static string BuildCustomerReference(string email) =>
        "eshop-user-" + Normalize(email);

    public static string BuildSubscriptionReference(string email, string planHandle) =>
        "eshop-subscription-" + Normalize(email) + "-" + Normalize(planHandle);

    public async Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        _settings.Value.EnsureConfigured();

        var products = await _client.ListProductsInFamilyAsync(_settings.Value.ProductFamilyHandle, cancellationToken);

        return products
            .Where(p => p.ArchivedAt is null && !string.IsNullOrWhiteSpace(p.Handle))
            .Select(p => new SubscriptionPlanDto
            {
                Handle = p.Handle!,
                Name = p.Name ?? p.Handle!,
                Description = p.Description,
                PriceInCents = p.PriceInCents,
                Interval = p.Interval,
                IntervalUnit = p.IntervalUnit ?? string.Empty,
                RequiresPaymentMethod = p.RequiresCreditCard
            })
            .ToList();
    }

    public async Task<SubscriptionDto> SubscribeAsync(string email, string planHandle, CancellationToken cancellationToken = default)
    {
        _settings.Value.EnsureConfigured();

        if (string.IsNullOrWhiteSpace(email))
        {
            throw new MaxioPlanNotFoundException("An authenticated eShopOnWeb user is required to subscribe.");
        }

        var handle = planHandle?.Trim() ?? string.Empty;
        if (handle.Length == 0)
        {
            throw new MaxioPlanNotFoundException("A plan handle is required to subscribe.");
        }

        var product = await ResolvePlanAsync(handle, cancellationToken);
        var subscriptionReference = BuildSubscriptionReference(email, handle);

        // Fast path for double-clicks and retries: Maxio's subscription lookup is
        // keyed by the same deterministic reference used on creation.
        var subscription = await _client.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
        var alreadySubscribed = subscription is not null;

        if (subscription is null)
        {
            var customer = await EnsureCustomerAsync(email, cancellationToken);

            try
            {
                subscription = await _client.CreateSubscriptionAsync(
                    new MaxioNewSubscription(
                        CustomerReference: customer.Reference ?? BuildCustomerReference(email),
                        ProductHandle: product.Handle ?? handle,
                        Reference: subscriptionReference,
                        PaymentCollectionMethod: RemittanceCollectionMethod),
                    cancellationToken);
            }
            catch (MaxioApiException ex) when (IsDuplicateReference(ex))
            {
                // A concurrent request won the race. Maxio refused the second
                // subscription; return the winner instead of a duplicate.
                subscription = await _client.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
                if (subscription is null)
                {
                    throw;
                }

                alreadySubscribed = true;
                _logger.LogInformation("Concurrent subscribe request reused existing Maxio subscription {SubscriptionId}.", subscription.Id);
            }
        }

        // current_billing_amount_in_cents is returned by the read-subscription
        // operation; reading once gives every flow the same response shape.
        var detailed = await _client.GetSubscriptionAsync(subscription.Id, cancellationToken) ?? subscription;

        return MapSubscription(detailed, alreadySubscribed);
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(string email, CancellationToken cancellationToken = default)
    {
        _settings.Value.EnsureConfigured();

        if (string.IsNullOrWhiteSpace(email))
        {
            return Array.Empty<SubscriptionDto>();
        }

        var customer = await _client.FindCustomerByReferenceAsync(BuildCustomerReference(email), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.Select(s => MapSubscription(s, false)).ToList();
    }

    private async Task<MaxioProduct> ResolvePlanAsync(string handle, CancellationToken cancellationToken)
    {
        var product = await _client.GetProductByHandleAsync(handle, cancellationToken);

        var familyHandle = product?.ProductFamily?.Handle;
        if (product is null || product.ArchivedAt is not null
            || (familyHandle is not null && !string.Equals(familyHandle, _settings.Value.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase)))
        {
            throw new MaxioPlanNotFoundException($"The plan '{handle}' is not available for subscription.");
        }

        if (familyHandle is null)
        {
            // Some Maxio responses omit product_family; verify membership through
            // the family listing before accepting the plan.
            var familyProducts = await _client.ListProductsInFamilyAsync(_settings.Value.ProductFamilyHandle, cancellationToken);
            if (!familyProducts.Any(p => string.Equals(p.Handle, handle, StringComparison.OrdinalIgnoreCase)))
            {
                throw new MaxioPlanNotFoundException($"The plan '{handle}' is not available for subscription.");
            }
        }

        return product;
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(string email, CancellationToken cancellationToken)
    {
        var reference = BuildCustomerReference(email);
        var customer = await _client.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        var localPart = email.Split('@')[0];
        var firstName = localPart.Length > 50 ? localPart[..50] : localPart;
        if (string.IsNullOrWhiteSpace(firstName))
        {
            firstName = "eShop";
        }

        try
        {
            return await _client.CreateCustomerAsync(
                new MaxioNewCustomer(reference, email.Trim(), firstName, "eShopOnWeb"),
                cancellationToken);
        }
        catch (MaxioApiException ex) when (IsDuplicateReference(ex))
        {
            // Concurrent first-time subscribe: another request created the customer.
            var existing = await _client.FindCustomerByReferenceAsync(reference, cancellationToken);
            if (existing is not null)
            {
                _logger.LogInformation("Concurrent subscribe request reused existing Maxio customer {CustomerId}.", existing.Id);
                return existing;
            }

            throw;
        }
    }

    private static bool IsDuplicateReference(MaxioApiException exception) =>
        (exception.StatusCode == HttpStatusCode.UnprocessableEntity || exception.StatusCode == HttpStatusCode.Conflict)
        && exception.HasErrorContaining(DuplicateReferenceMessage);

    private static SubscriptionDto MapSubscription(MaxioSubscription subscription, bool alreadySubscribed) =>
        new()
        {
            Id = subscription.Id,
            Reference = subscription.Reference ?? string.Empty,
            PlanHandle = subscription.Product?.Handle ?? string.Empty,
            PlanName = subscription.Product?.Name ?? string.Empty,
            PriceInCents = subscription.ProductPriceInCents != 0
                ? subscription.ProductPriceInCents
                : subscription.Product?.PriceInCents ?? subscription.CurrentBillingAmountInCents ?? 0,
            State = subscription.State ?? string.Empty,
            NextBillingDate = subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt,
            ActivatedAt = subscription.ActivatedAt,
            MaxioCustomerId = subscription.Customer?.Id ?? 0,
            AlreadySubscribed = alreadySubscribed
        };

    private static string Normalize(string value) => (value ?? string.Empty).Trim().ToLowerInvariant();
}
