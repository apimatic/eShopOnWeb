using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio;

/// <summary>
/// Maxio Advanced Billing implementation of <see cref="IMaxioBillingService"/>.
///
/// Idempotency strategy (the billing system of record must never accumulate duplicate
/// customers or subscriptions from retried/double-clicked requests):
///  - Customers are keyed by the eShopOnWeb user reference and looked up by that reference
///    before creation; Maxio also enforces reference uniqueness server-side, and a create
///    rejected as duplicate is reconciled by re-reading the customer.
///  - Subscriptions are checked against the customer's existing non-ended subscriptions for
///    the requested plan before creation, and creation carries a deterministic
///    uniqueness_token per (user, plan); a HTTP 409 duplicate-submission rejection is
///    reconciled by reading the customer's subscriptions back instead of blind retrying.
/// </summary>
public class MaxioBillingService : IMaxioBillingService
{
    private const string CustomersPath = "/customers.json";
    private const string CustomerLookupPath = "/customers/lookup.json";
    private const string SubscriptionsPath = "/subscriptions.json";

    private const int HttpStatusCodeConflict = 409;
    private const int HttpStatusCodeUnprocessableEntity = 422;

    /// <summary>Maxio subscription states that mean the enrollment no longer holds the plan.</summary>
    private static readonly HashSet<string> EndedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "failed_to_create",
        "trial_ended"
    };

    private readonly MaxioBillingClient _client;
    private readonly MaxioOptions _options;
    private readonly IAppLogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioBillingClient client, IOptions<MaxioOptions> options, IAppLogger<MaxioBillingService> logger)
    {
        _client = client;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<MaxioSubscriptionPlan>> GetSubscriptionPlansAsync(CancellationToken cancellationToken = default)
    {
        var familyHandle = RequireProductFamilyHandle();
        var plans = await _client.GetAllAsync(
            $"/product_families/handle:{Uri.EscapeDataString(familyHandle)}/products.json",
            element => MapPlan(element.GetProperty("product")),
            cancellationToken);

        _logger.LogInformation("Listed {Count} subscription plans from Maxio product family '{FamilyHandle}'.", plans.Count, familyHandle);
        return plans;
    }

    public async Task<MaxioSubscriptionOutcome> SubscribeAsync(MaxioCustomerIdentity identity, string productHandle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(productHandle))
        {
            throw new ArgumentException("A product handle is required to subscribe.", nameof(productHandle));
        }

        var customer = await EnsureCustomerAsync(identity, cancellationToken);

        var existing = (await ListCustomerSubscriptionsAsync(customer.Id, cancellationToken))
            .FirstOrDefault(subscription => HoldsPlan(subscription, productHandle));

        if (existing != null)
        {
            _logger.LogInformation(
                "User '{Reference}' is already subscribed to plan '{ProductHandle}' (subscription {SubscriptionId}, state {State}); returning existing subscription.",
                identity.Reference, productHandle, existing.Id, existing.State);
            return new MaxioSubscriptionOutcome(existing, Created: false);
        }

        try
        {
            var created = await _client.PostAsync(
                SubscriptionsPath,
                new
                {
                    subscription = new
                    {
                        product_handle = productHandle,
                        customer_id = customer.Id
                    },
                    uniqueness_token = SubscriptionUniquenessToken(identity.Reference, productHandle)
                },
                MapSubscriptionResponse,
                cancellationToken);

            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} (state {State}) for user '{Reference}' on plan '{ProductHandle}'.",
                created.Id, created.State, identity.Reference, productHandle);
            return new MaxioSubscriptionOutcome(created, Created: true);
        }
        catch (MaxioApiException exception) when (exception.StatusCode == HttpStatusCodeConflict)
        {
            // Duplicate submission token: the earlier request with this token was received and
            // answered. Do not blind-retry; read the customer's subscriptions to reconcile.
            _logger.LogWarning(
                "Duplicate subscription submission detected for user '{Reference}' on plan '{ProductHandle}'; reconciling against Maxio state.",
                identity.Reference, productHandle);

            var reconciled = (await ListCustomerSubscriptionsAsync(customer.Id, cancellationToken))
                .FirstOrDefault(subscription => HoldsPlan(subscription, productHandle));

            if (reconciled != null)
            {
                return new MaxioSubscriptionOutcome(reconciled, Created: false);
            }

            // The original request produced no subscription; one retry with a fresh token.
            var retry = await _client.PostAsync(
                SubscriptionsPath,
                new
                {
                    subscription = new
                    {
                        product_handle = productHandle,
                        customer_id = customer.Id
                    },
                    uniqueness_token = Guid.NewGuid().ToString()
                },
                MapSubscriptionResponse,
                cancellationToken);

            return new MaxioSubscriptionOutcome(retry, Created: true);
        }
    }

    public async Task<IReadOnlyList<MaxioSubscription>> GetSubscriptionsAsync(MaxioCustomerIdentity identity, CancellationToken cancellationToken = default)
    {
        var customer = await TryGetCustomerAsync(identity.Reference, cancellationToken);
        if (customer == null)
        {
            return Array.Empty<MaxioSubscription>();
        }

        return await ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
    }

    /// <summary>
    /// Returns the Maxio customer for the user, creating it on first use. The create is keyed
    /// by the user reference; if the create is rejected because the reference already exists
    /// (Maxio enforces reference uniqueness), the existing customer is read back.
    /// </summary>
    private async Task<MaxioCustomer> EnsureCustomerAsync(MaxioCustomerIdentity identity, CancellationToken cancellationToken)
    {
        var existing = await TryGetCustomerAsync(identity.Reference, cancellationToken);
        if (existing != null)
        {
            return existing;
        }

        try
        {
            var created = await _client.PostAsync(
                CustomersPath,
                new
                {
                    customer = new
                    {
                        first_name = identity.FirstName,
                        last_name = identity.LastName,
                        email = identity.Email,
                        reference = identity.Reference
                    },
                    uniqueness_token = Guid.NewGuid().ToString()
                },
                MapCustomerResponse,
                cancellationToken);

            _logger.LogInformation("Created Maxio customer {CustomerId} for user '{Reference}'.", created.Id, identity.Reference);
            return created;
        }
        catch (MaxioApiException exception) when (exception.StatusCode is HttpStatusCodeConflict or HttpStatusCodeUnprocessableEntity)
        {
            var reconciled = await TryGetCustomerAsync(identity.Reference, cancellationToken);
            if (reconciled != null)
            {
                _logger.LogWarning(
                    "Maxio customer for user '{Reference}' already existed; using the existing customer record.",
                    identity.Reference);
                return reconciled;
            }

            throw;
        }
    }

    private async Task<MaxioCustomer?> TryGetCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        return await _client.TryGetAsync(
            $"{CustomerLookupPath}?reference={Uri.EscapeDataString(reference)}",
            MapCustomerResponse,
            cancellationToken);
    }

    private async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        return await _client.GetAllAsync(
            $"/customers/{customerId}/subscriptions.json",
            element => MapSubscription(element.GetProperty("subscription")),
            cancellationToken);
    }

    private string RequireProductFamilyHandle()
    {
        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new InvalidOperationException(
                $"Maxio configuration is incomplete: set '{MaxioOptions.SectionName}:ProductFamilyHandle'.");
        }

        return _options.ProductFamilyHandle;
    }

    private static bool HoldsPlan(MaxioSubscription subscription, string productHandle) =>
        !EndedStates.Contains(subscription.State) &&
        string.Equals(subscription.ProductHandle, productHandle, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Deterministic duplicate-prevention token for a (user, plan) enrollment: identical
    /// concurrent or repeated subscribe requests within Maxio's 60-minute window are
    /// rejected with HTTP 409 and reconciled, rather than creating a second subscription.
    /// </summary>
    private static string SubscriptionUniquenessToken(string reference, string productHandle)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"eshoponweb:{reference}:{productHandle}"));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static MaxioCustomer MapCustomerResponse(JsonElement root) => MapCustomer(root.GetProperty("customer"));

    private static MaxioCustomer MapCustomer(JsonElement customer) => new(
        ReadRequiredInt64(customer, "id"),
        ReadString(customer, "reference"),
        ReadString(customer, "email") ?? string.Empty,
        ReadString(customer, "first_name"),
        ReadString(customer, "last_name"));

    private static MaxioSubscription MapSubscriptionResponse(JsonElement root) => MapSubscription(root.GetProperty("subscription"));

    private static MaxioSubscription MapSubscription(JsonElement subscription)
    {
        var product = subscription.TryGetProperty("product", out var productElement) && productElement.ValueKind == JsonValueKind.Object
            ? productElement
            : default;

        return new MaxioSubscription(
            ReadRequiredInt64(subscription, "id"),
            ReadString(subscription, "state") ?? string.Empty,
            product.ValueKind == JsonValueKind.Object ? ReadString(product, "handle") : null,
            product.ValueKind == JsonValueKind.Object ? ReadString(product, "name") : null,
            product.ValueKind == JsonValueKind.Object ? ReadInt64(product, "price_in_cents") : null,
            product.ValueKind == JsonValueKind.Object ? ReadInt32(product, "interval") : null,
            product.ValueKind == JsonValueKind.Object ? ReadString(product, "interval_unit") : null,
            ReadDateTimeOffset(subscription, "current_period_ends_at"),
            ReadDateTimeOffset(subscription, "next_assessment_at"),
            ReadDateTimeOffset(subscription, "activated_at"),
            ReadDateTimeOffset(subscription, "created_at"));
    }

    private static MaxioSubscriptionPlan MapPlan(JsonElement product) => new(
        ReadRequiredInt64(product, "id"),
        ReadString(product, "name") ?? string.Empty,
        ReadString(product, "handle"),
        ReadString(product, "description"),
        ReadInt64(product, "price_in_cents") ?? 0,
        ReadInt32(product, "interval") ?? 1,
        ReadString(product, "interval_unit"),
        ReadBoolean(product, "require_credit_card"),
        ReadBoolean(product, "taxable"));

    private static string? ReadString(JsonElement element, string propertyName) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(propertyName, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static long? ReadInt64(JsonElement element, string propertyName) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(propertyName, out var value) &&
        value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out var result)
            ? result
            : null;

    private static int? ReadInt32(JsonElement element, string propertyName) =>
        ReadInt64(element, propertyName) is long value ? (int)value : null;

    private static long ReadRequiredInt64(JsonElement element, string propertyName) =>
        ReadInt64(element, propertyName)
            ?? throw new InvalidOperationException($"Maxio response is missing required integer property '{propertyName}'.");

    private static bool ReadBoolean(JsonElement element, string propertyName) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(propertyName, out var value) &&
        value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : false;

    private static DateTimeOffset? ReadDateTimeOffset(JsonElement element, string propertyName)
    {
        var raw = ReadString(element, propertyName);
        return DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed
            : null;
    }
}