using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Maxio.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Maxio-backed subscription service for eShopOnWeb.
///
/// Design notes:
/// - Maxio (Advanced Billing) is the billing system of record. The link between an eShopOnWeb
///   user and their Maxio customer is the customer "reference", set to the user's email address
///   (Maxio's documented mechanism for mapping application users to billing customers). This
///   makes every operation idempotent and stateless on the eShopOnWeb side — no local mapping
///   table is needed, and the mapping survives application restarts.
/// - Subscribe is idempotent end to end: an existing current subscription for the plan is
///   returned instead of creating a duplicate; concurrent creators are reconciled through
///   Maxio's unique-reference constraint and its uniqueness_token duplicate prevention.
/// </summary>
public class MaxioSubscriptionService : IMaxioSubscriptionService
{
    /// <summary>Prefix for the deterministic reference values stored on Maxio customers/subscriptions.</summary>
    private const string ReferencePrefix = "eshop";

    private readonly MaxioClient _client;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        MaxioClient client,
        IOptions<MaxioOptions> options,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _options = options.Value;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MaxioProduct>> GetAvailablePlansAsync(CancellationToken cancellationToken = default)
    {
        var familyHandle = _options.EnsureProductFamilyHandle();

        // The family is addressed by its stable handle (Maxio reassigns numeric IDs on re-seed).
        var response = await _client
            .GetAsync($"product_families/handle:{Uri.EscapeDataString(familyHandle)}/products.json", cancellationToken)
            .ConfigureAwait(false);

        if (!response.IsSuccess)
        {
            throw new MaxioApiException(
                response.StatusCode,
                $"Failed to list plans for product family '{familyHandle}' (HTTP {response.StatusCode}).",
                response.Errors);
        }

        var plans = DeserializeEnvelopeList<MaxioProductEnvelope>(response.Body, "product")
            .Select(envelope => envelope.Product)
            .Where(product => product is not null && product.ArchivedAt is null)
            .Select(product => product!)
            .OrderBy(product => product.PriceInCents)
            .ThenBy(product => product.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return plans;
    }

    /// <inheritdoc />
    public async Task<MaxioSignupResult> SubscribeAsync(
        string callerEmail,
        string planHandle,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(callerEmail))
        {
            throw new ArgumentException("A caller email is required to subscribe.", nameof(callerEmail));
        }

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new ArgumentException("A plan handle is required.", nameof(planHandle));
        }

        callerEmail = callerEmail.Trim();
        planHandle = planHandle.Trim();

        // 1. The plan must exist and be active in the configured product family.
        var plans = await GetAvailablePlansAsync(cancellationToken).ConfigureAwait(false);
        var familyHandle = _options.EnsureProductFamilyHandle();
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
            ?? throw new MaxioApiException(
                (int)HttpStatusCode.NotFound,
                $"Plan '{planHandle}' was not found in product family '{familyHandle}'.");

        // 2. Ensure the Maxio customer exists (idempotent).
        var customer = await EnsureCustomerAsync(callerEmail, cancellationToken).ConfigureAwait(false);

        // 3. Reuse an existing current subscription for this plan (the double-click path).
        var existingSubscriptions = await ListCustomerSubscriptionsAsync(customer.Id, cancellationToken).ConfigureAwait(false);
        var planSubscriptions = existingSubscriptions
            .Where(subscription => MatchesPlan(subscription, planHandle))
            .ToList();

        var currentSubscription = planSubscriptions
            .FirstOrDefault(subscription => MaxioSubscriptionStates.IsCurrent(subscription.State));

        if (currentSubscription is not null)
        {
            _logger.LogInformation(
                "User {Email} already has a current subscription ({State}) for plan '{Plan}'; returning subscription {SubscriptionId}.",
                callerEmail, currentSubscription.State, planHandle, currentSubscription.Id);

            return new MaxioSignupResult(currentSubscription, isNew: false);
        }

        // 4. No current subscription. When the user has end-of-life subscriptions for this plan,
        //    start a new generation so the deterministic reference stays unique.
        var endOfLifeCount = planSubscriptions.Count(subscription => MaxioSubscriptionStates.IsEndOfLife(subscription.State));
        var generation = endOfLifeCount == 0 ? 1 : endOfLifeCount + 1;
        var reference = BuildSubscriptionReference(callerEmail, planHandle, generation);

        // 5. Create the subscription. The uniqueness token makes internal retries safe and lets
        //    Maxio reject duplicate submissions with 409 instead of double-signing the customer up.
        //
        //    Subscriptions are billed by invoice (remittance): eShopOnWeb captures no payment
        //    details at signup (no card vault / Billing.js integration), and Maxio rejects
        //    "automatic" subscriptions that have no payment method on file. Remittance creates
        //    the subscription immediately and issues an invoice at renewal instead of charging a
        //    card. A deployment that captures cards (e.g. via Billing.js) could switch this to
        //    "automatic".
        var payload = new
        {
            subscription = new
            {
                product_handle = plan.Handle,
                customer_id = customer.Id,
                reference,
                payment_collection_method = "remittance",
            },
            uniqueness_token = Guid.NewGuid().ToString(),
        };

        var response = await _client.PostAsync("subscriptions.json", payload, cancellationToken).ConfigureAwait(false);

        if (response.IsSuccess)
        {
            var subscription = ReadSubscriptionOrNull(response)
                ?? throw new MaxioApiException(
                    response.StatusCode,
                    $"Maxio accepted the subscription for plan '{planHandle}' but returned no subscription object.");

            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} ({Reference}) for {Email} on plan '{Plan}'.",
                subscription.Id, reference, callerEmail, planHandle);

            return new MaxioSignupResult(subscription, isNew: true);
        }

        if (response.IsConflict)
        {
            // Duplicate prevention: an earlier request carrying the same uniqueness token was
            // already received by Maxio. Locate the subscription that request created.
            var duplicate = await TryFindSubscriptionByReferenceAsync(reference, cancellationToken).ConfigureAwait(false);
            if (duplicate is not null)
            {
                _logger.LogInformation(
                    "Maxio reported a duplicate submission for reference '{Reference}'; returning subscription {SubscriptionId}.",
                    reference, duplicate.Id);

                return new MaxioSignupResult(duplicate, isNew: false);
            }

            throw new MaxioApiException(
                response.StatusCode,
                $"Maxio reported a duplicate submission for subscription reference '{reference}', but the subscription could not be located. Retry the request.",
                response.Errors);
        }

        if (response.IsUnprocessable)
        {
            // Most commonly: a concurrent request created this subscription first (Maxio enforces
            // unique subscription references). Reconcile by locating the winner. Otherwise the
            // payload itself was rejected — surface Maxio's error.
            var raced = await TryFindSubscriptionByReferenceAsync(reference, cancellationToken).ConfigureAwait(false);
            if (raced is not null)
            {
                if (MaxioSubscriptionStates.IsCurrent(raced.State))
                {
                    _logger.LogInformation(
                        "A concurrent request created the subscription for {Email}/{Plan}; returning subscription {SubscriptionId}.",
                        callerEmail, planHandle, raced.Id);

                    return new MaxioSignupResult(raced, isNew: false);
                }

                throw new DuplicateException(
                    $"User '{callerEmail}' already has a subscription for plan '{planHandle}' in state '{raced.State}'. " +
                    "It must be canceled or removed before a new subscription can be created.");
            }

            throw new MaxioApiException(
                response.StatusCode,
                $"Maxio rejected the subscription for plan '{planHandle}' (HTTP 422).",
                response.Errors);
        }

        throw new MaxioApiException(
            response.StatusCode,
            $"Failed to create a subscription for plan '{planHandle}' (HTTP {response.StatusCode}).",
            response.Errors);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(
        string callerEmail,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(callerEmail))
        {
            throw new ArgumentException("A caller email is required to list subscriptions.", nameof(callerEmail));
        }

        var customer = await TryGetCustomerByReferenceAsync(callerEmail.Trim(), cancellationToken).ConfigureAwait(false);
        if (customer is null)
        {
            // Read-only operation: never create a customer as a side effect of listing.
            return Array.Empty<MaxioSubscription>();
        }

        return await ListCustomerSubscriptionsAsync(customer.Id, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Idempotently ensures a Maxio customer exists for the given email. The email is stored as
    /// the customer reference; a concurrent creator is reconciled through Maxio's unique-reference
    /// constraint (422 → re-lookup).
    /// </summary>
    private async Task<MaxioCustomer> EnsureCustomerAsync(string email, CancellationToken cancellationToken)
    {
        var existing = await TryGetCustomerByReferenceAsync(email, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            return existing;
        }

        var (firstName, lastName) = SplitNameFromEmail(email);
        var payload = new
        {
            customer = new
            {
                first_name = firstName,
                last_name = lastName,
                email,
                reference = email,
            },
            uniqueness_token = Guid.NewGuid().ToString(),
        };

        var response = await _client.PostAsync("customers.json", payload, cancellationToken).ConfigureAwait(false);

        if (response.IsSuccess)
        {
            var customer = ReadCustomerOrNull(response)
                ?? throw new MaxioApiException(
                    response.StatusCode,
                    $"Maxio accepted the customer '{email}' but returned no customer object.");

            _logger.LogInformation("Created Maxio customer {CustomerId} for {Email}.", customer.Id, email);
            return customer;
        }

        if (response.IsUnprocessable)
        {
            // Most likely a concurrent request already created the customer with this reference.
            var raced = await TryGetCustomerByReferenceAsync(email, cancellationToken).ConfigureAwait(false);
            if (raced is not null)
            {
                return raced;
            }
        }

        throw new MaxioApiException(
            response.StatusCode,
            $"Failed to ensure a Maxio customer for '{email}' (HTTP {response.StatusCode}).",
            response.Errors);
    }

    private async Task<MaxioCustomer?> TryGetCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await _client
            .GetAsync($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken)
            .ConfigureAwait(false);

        if (response.IsSuccess)
        {
            return ReadCustomerOrNull(response);
        }

        if (response.IsNotFound)
        {
            return null;
        }

        throw new MaxioApiException(
            response.StatusCode,
            $"Failed to look up the Maxio customer for reference '{reference}' (HTTP {response.StatusCode}).",
            response.Errors);
    }

    private async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(
        long customerId,
        CancellationToken cancellationToken)
    {
        var response = await _client
            .GetAsync($"customers/{customerId}/subscriptions.json", cancellationToken)
            .ConfigureAwait(false);

        if (!response.IsSuccess)
        {
            throw new MaxioApiException(
                response.StatusCode,
                $"Failed to list subscriptions for Maxio customer {customerId} (HTTP {response.StatusCode}).",
                response.Errors);
        }

        return DeserializeEnvelopeList<MaxioSubscriptionEnvelope>(response.Body, "subscription")
            .Select(envelope => envelope.Subscription)
            .Where(subscription => subscription is not null)
            .Select(subscription => subscription!)
            .ToList();
    }

    private async Task<MaxioSubscription?> TryFindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await _client
            .GetAsync($"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken)
            .ConfigureAwait(false);

        if (response.IsSuccess)
        {
            return ReadSubscriptionOrNull(response);
        }

        if (response.IsNotFound)
        {
            return null;
        }

        throw new MaxioApiException(
            response.StatusCode,
            $"Failed to look up the Maxio subscription for reference '{reference}' (HTTP {response.StatusCode}).",
            response.Errors);
    }

    private static bool MatchesPlan(MaxioSubscription subscription, string planHandle)
        => string.Equals(subscription.Product?.Handle, planHandle, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Builds the deterministic, human-auditable reference stored on the Maxio subscription:
    /// "eshop-{email}-{planHandle}" for the first subscription of a plan, with a generation
    /// suffix ("...-2", "...-3", ...) when the user re-subscribes after an end-of-life one.
    /// </summary>
    internal static string BuildSubscriptionReference(string email, string planHandle, int generation)
    {
        var reference = generation <= 1
            ? $"{ReferencePrefix}-{email}-{planHandle}"
            : $"{ReferencePrefix}-{email}-{planHandle}-{generation}";

        return reference;
    }

    /// <summary>
    /// Derives a display name from the email local part — eShopOnWeb identities carry no separate
    /// name fields. "j.smith@example.com" → ("J", "Smith"); "demouser@example.com" → ("Demouser", "User").
    /// </summary>
    internal static (string FirstName, string LastName) SplitNameFromEmail(string email)
    {
        var localPart = email.Split('@')[0];
        var parts = localPart
            .Split(new[] { '.', '_', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(part => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(part.ToLowerInvariant()))
            .Where(part => part.Length > 0)
            .ToList();

        var firstName = parts.Count > 0 ? parts[0] : "Subscriber";
        var lastName = parts.Count > 1 ? string.Join(" ", parts.Skip(1)) : "User";

        return (firstName, lastName);
    }

    /// <summary>
    /// Deserializes a Maxio list endpoint. The API returns a bare JSON array of one-key
    /// envelopes; a single object wrapping the array (seen on some legacy site configurations)
    /// is also accepted defensively.
    /// </summary>
    private static List<TEnvelope> DeserializeEnvelopeList<TEnvelope>(JsonElement? body, string propertyName)
    {
        if (body is null)
        {
            return new List<TEnvelope>();
        }

        var root = body.Value;
        var arrayElement = root;

        if (root.ValueKind == JsonValueKind.Object)
        {
            foreach (var candidate in new[] { propertyName + "s", "items", propertyName })
            {
                if (root.TryGetProperty(candidate, out var property) && property.ValueKind == JsonValueKind.Array)
                {
                    arrayElement = property;
                    break;
                }
            }
        }

        if (arrayElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException(
                $"Unexpected response shape from Maxio: expected a JSON array of '{propertyName}' envelopes.");
        }

        return arrayElement.Deserialize<List<TEnvelope>>(MaxioClient.JsonOptions) ?? new List<TEnvelope>();
    }

    private static MaxioCustomer? ReadCustomerOrNull(MaxioHttpResponse response)
    {
        if (response.Body is null)
        {
            return null;
        }

        var envelope = response.Body.Value.Deserialize<MaxioCustomerEnvelope>(MaxioClient.JsonOptions);
        return envelope?.Customer;
    }

    private static MaxioSubscription? ReadSubscriptionOrNull(MaxioHttpResponse response)
    {
        if (response.Body is null)
        {
            return null;
        }

        var envelope = response.Body.Value.Deserialize<MaxioSubscriptionEnvelope>(MaxioClient.JsonOptions);
        return envelope?.Subscription;
    }
}