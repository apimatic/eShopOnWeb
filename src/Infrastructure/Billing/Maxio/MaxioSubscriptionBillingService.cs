using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Maxio-backed implementation of <see cref="ISubscriptionBillingService"/>.
///
/// Maxio models eShopOnWeb "plans" as Products inside a Product Family (the configured
/// Maxio:ProductFamilyHandle), and shoppers as Customers whose "reference" field carries
/// this application's stable user key. Everything is derived from that reference, so the
/// integration is idempotent without any local persistence:
///
///  - Customer: looked up via GET /customers/lookup.json?reference=...; created only when
///    missing, guarded by a deterministic "uniqueness_token" (Maxio's duplicate-prevention
///    mechanism, which answers 409 on reuse).
///  - Subscription: before creating, the customer's existing subscriptions are listed and a
///    live subscription to the same product short-circuits creation. The create call also
///    carries a deterministic uniqueness_token and a deterministic subscription reference,
///    so concurrent double-clicks collide on the token (409 → return the existing
///    subscription) and ambiguous failures can be reconciled via
///    GET /subscriptions/lookup.json?reference=....
///  - Payment: if the site demands a payment method at signup (HTTP 422) and no card is
///    being captured, the subscription is retried with payment_collection_method
///    "remittance", which creates it without card capture.
/// </summary>
public class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    private const int PageSize = 200;   // Maxio's documented maximum per_page
    private const int MaxPages = 25;    // safety valve: 5,000 records per listing

    /// <summary>
    /// Subscription states after which the shopper no longer holds the plan (Maxio
    /// "Subscription State" enum). Anything else (active, trialing, pending, past_due,
    /// soft_failure, paused, ...) counts as a live subscription.
    /// </summary>
    private static readonly HashSet<string> EndOfLifeStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "failed_to_create", "on_hold", "suspended", "trial_ended"
    };

    private readonly MaxioClient _client;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        MaxioClient client,
        IOptions<MaxioOptions> options,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _client = client;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlanInfo>> GetSubscriptionPlansAsync(CancellationToken cancellationToken = default)
    {
        var familyHandle = _options.ProductFamilyHandle;
        var basePath = string.IsNullOrWhiteSpace(familyHandle)
            ? "products.json"
            : $"product_families/handle:{Uri.EscapeDataString(familyHandle!)}/products.json";

        var products = await GetListAsync(basePath, cancellationToken);

        var plans = new List<SubscriptionPlanInfo>();
        foreach (var item in products)
        {
            if (!TryUnwrap(item, "product", out var product))
            {
                continue;
            }

            // Skip archived products.
            if (GetDate(product, "archived_at") is not null)
            {
                continue;
            }

            plans.Add(MapPlan(product));
        }

        return plans;
    }

    public async Task<IReadOnlyList<SubscriptionInfo>> GetSubscriptionsAsync(string userKey, CancellationToken cancellationToken = default)
    {
        var customerId = await LookupCustomerIdAsync(userKey, cancellationToken);
        if (customerId is null)
        {
            // The shopper has never been enrolled with the billing system.
            return Array.Empty<SubscriptionInfo>();
        }

        var subscriptions = await GetListAsync($"customers/{customerId.Value}/subscriptions.json", cancellationToken);

        return subscriptions
            .Select(MapSubscription)
            .Where(s => s.Id != 0)
            .ToList();
    }

    public async Task<SubscriptionInfo> SubscribeAsync(
        string userKey,
        long? planId = null,
        string? planHandle = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userKey))
        {
            throw new ArgumentException("A user key is required to subscribe.", nameof(userKey));
        }
        if (planId is null && string.IsNullOrWhiteSpace(planHandle))
        {
            throw new ArgumentException("Either planId or planHandle must be provided.", nameof(planId));
        }

        var product = await ResolveProductAsync(planId, planHandle, cancellationToken);
        var productId = GetInt64(product, "id")
            ?? throw new SubscriptionPlanNotFoundException(planHandle ?? planId!.Value.ToString()!);
        var productHandle = GetString(product, "handle") ?? productId.ToString(CultureInfo.InvariantCulture);

        var customerId = await EnsureCustomerAsync(userKey, cancellationToken);

        // Idempotency (system of record): never create a second live subscription to the
        // same plan for the same shopper.
        var existing = await FindLiveSubscriptionAsync(customerId, productId, productHandle, cancellationToken);
        if (existing is not null)
        {
            _logger.LogInformation("User {UserKey} already has live subscription {SubscriptionId} to plan {ProductHandle}; reusing it.",
                userKey, existing.Id, productHandle);
            return existing;
        }

        var subscriptionReference = SubscriptionReference(userKey, productHandle);
        var primaryToken = $"eshopweb-subt:{userKey}:{productHandle}";

        MaxioResponse? lastResponse = null;

        try
        {
            // First attempt signs up normally (works when the plan/site doesn't require a
            // payment method at signup). If Maxio answers 422 demanding a payment method —
            // or the uniqueness token was already spent by an earlier failed attempt — the
            // subscription is retried with remittance collection, which creates it without
            // card capture.
            var attempts = new[]
            {
                (remittance: false, token: primaryToken),
                (remittance: true, token: $"{primaryToken}:remittance")
            };

            foreach (var attempt in attempts)
            {
                var body = BuildSubscriptionBody(customerId, productHandle, subscriptionReference, attempt.remittance, attempt.token);
                var response = await _client.PostAsync("subscriptions.json", body, cancellationToken);
                lastResponse = response;

                if (response.IsSuccessStatusCode)
                {
                    var subscription = ExtractSubscription(response.Json);
                    if (subscription is not null)
                    {
                        return subscription;
                    }

                    throw new MaxioApiException(response.StatusCode, response.Errors,
                        "Maxio accepted the subscription but the response did not contain a subscription object.");
                }

                if (response.StatusCode == 409)
                {
                    // Duplicate-prevention token reuse. Either a previous (or concurrent)
                    // attempt already created the subscription — prefer returning it — or a
                    // failed attempt spent the token, in which case the next attempt uses a
                    // fresh one.
                    existing = await FindLiveSubscriptionAsync(customerId, productId, productHandle, cancellationToken);
                    if (existing is not null)
                    {
                        return existing;
                    }
                    continue;
                }

                if (response.StatusCode == 422 && !attempt.remittance && IsPaymentMethodError(response))
                {
                    _logger.LogInformation("Plan {ProductHandle} requires a payment method at signup; retrying with remittance collection.",
                        productHandle);
                    continue;
                }

                throw new MaxioApiException(response.StatusCode, response.Errors);
            }
        }
        catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException) && !cancellationToken.IsCancellationRequested)
        {
            // The outcome of the POST is unknown (timeout / connection drop): reconcile via
            // the deterministic subscription reference before surfacing the failure.
            _logger.LogWarning(ex, "Subscription create call for {ProductHandle} failed ambiguously; reconciling by reference.", productHandle);
            var reconciled = await FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
            if (reconciled is not null)
            {
                return reconciled;
            }
            throw;
        }

        throw new MaxioApiException(
            lastResponse?.StatusCode ?? 500,
            lastResponse?.Errors ?? Array.Empty<string>(),
            "Maxio did not create the subscription.");
    }

    // ------------------------------------------------------------------
    // Customer handling
    // ------------------------------------------------------------------

    private async Task<long> EnsureCustomerAsync(string userKey, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(userKey);

        var existing = await LookupCustomerIdAsync(userKey, cancellationToken);
        if (existing.HasValue)
        {
            return existing.Value;
        }

        var (firstName, lastName, email) = DeriveIdentity(userKey);

        var body = new Dictionary<string, object?>
        {
            ["customer"] = new Dictionary<string, object?>
            {
                ["first_name"] = firstName,
                ["last_name"] = lastName,
                ["email"] = email,
                ["reference"] = reference
            },
            // Duplicate prevention: a concurrent create collides here (409) instead of
            // producing a second customer for the same user.
            ["uniqueness_token"] = $"eshopweb-cust:{userKey}"
        };

        var response = await _client.PostAsync("customers.json", body, cancellationToken);

        if (response.IsSuccessStatusCode)
        {
            var id = ExtractCustomerId(response.Json);
            if (id.HasValue)
            {
                return id.Value;
            }
        }

        if (response.StatusCode == 409)
        {
            // The token was spent by a concurrent create; look the customer up again.
            var raced = await LookupCustomerIdAsync(userKey, cancellationToken);
            if (raced.HasValue)
            {
                return raced.Value;
            }
        }

        throw new MaxioApiException(response.StatusCode, response.Errors);
    }

    private async Task<long?> LookupCustomerIdAsync(string userKey, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(userKey);
        var json = await _client.GetOrNullAsync($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return json.HasValue ? ExtractCustomerId(json.Value) : null;
    }

    private static string CustomerReference(string userKey) => $"eshopweb:{userKey}";

    private static string SubscriptionReference(string userKey, string productHandle) => $"eshopweb-sub:{userKey}:{productHandle}";

    private static (string FirstName, string LastName, string Email) DeriveIdentity(string userKey)
    {
        var isEmail = userKey.Contains('@');
        var localPart = isEmail ? userKey.Substring(0, userKey.IndexOf('@')) : userKey;

        var firstName = string.IsNullOrEmpty(localPart)
            ? "eShop"
            : char.ToUpperInvariant(localPart[0]) + localPart[1..];

        // Maxio requires first/last name and a valid email on customers. eShopOnWeb
        // principals only carry a user name (an email address) in their token; derive the
        // rest deterministically so repeat sign-ups always resolve to the same customer.
        var lastName = "User";
        var email = isEmail
            ? userKey
            : $"{localPart}@eshopusers.invalid"; // RFC 6761 reserved TLD: a clearly non-routable placeholder

        return (firstName, lastName, email);
    }

    // ------------------------------------------------------------------
    // Subscription handling
    // ------------------------------------------------------------------

    private async Task<JsonElement> ResolveProductAsync(long? planId, string? planHandle, CancellationToken cancellationToken)
    {
        JsonElement? json = null;

        if (planId.HasValue)
        {
            json = await _client.GetOrNullAsync($"products/{planId.Value}.json", cancellationToken);
        }
        else if (!string.IsNullOrWhiteSpace(planHandle))
        {
            json = await _client.GetOrNullAsync($"products/handle/{Uri.EscapeDataString(planHandle!)}.json", cancellationToken);
        }

        if (json is null)
        {
            throw new SubscriptionPlanNotFoundException(planHandle ?? planId!.Value.ToString(CultureInfo.InvariantCulture));
        }

        if (TryUnwrap(json.Value, "product", out var product))
        {
            return product;
        }

        // Some deployments answer without the wrapper; accept a bare product object.
        if (json.Value.ValueKind == JsonValueKind.Object && json.Value.TryGetProperty("handle", out _))
        {
            return json.Value;
        }

        throw new SubscriptionPlanNotFoundException(planHandle ?? planId!.Value.ToString(CultureInfo.InvariantCulture));
    }

    private async Task<SubscriptionInfo?> FindLiveSubscriptionAsync(
        long customerId, long productId, string productHandle, CancellationToken cancellationToken)
    {
        var subscriptions = await GetListAsync($"customers/{customerId.ToString(CultureInfo.InvariantCulture)}/subscriptions.json", cancellationToken);

        foreach (var item in subscriptions)
        {
            var subscription = MapSubscription(item);
            if (subscription.Id == 0 || EndOfLifeStates.Contains(subscription.State))
            {
                continue;
            }

            if (subscription.PlanId == productId ||
                string.Equals(subscription.PlanHandle, productHandle, StringComparison.OrdinalIgnoreCase))
            {
                return subscription;
            }
        }

        return null;
    }

    private async Task<SubscriptionInfo?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var json = await _client.GetOrNullAsync($"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        if (json is null)
        {
            return null;
        }

        var subscription = ExtractSubscription(json.Value);
        if (subscription is null || EndOfLifeStates.Contains(subscription.State))
        {
            return null;
        }

        return subscription;
    }

    private static object BuildSubscriptionBody(long customerId, string productHandle, string reference, bool remittance, string uniquenessToken)
    {
        var subscription = new Dictionary<string, object?>
        {
            ["product_handle"] = productHandle,
            ["customer_id"] = customerId,
            ["reference"] = reference
        };

        if (remittance)
        {
            // Invoice/remittance collection: creates the subscription without capturing a
            // payment method (documented signup method for the API).
            subscription["payment_collection_method"] = "remittance";
        }

        return new Dictionary<string, object?>
        {
            ["subscription"] = subscription,
            ["uniqueness_token"] = uniquenessToken
        };
    }

    private static bool IsPaymentMethodError(MaxioResponse response)
        => response.Errors.Any(error =>
            error.Contains("payment method", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("credit card", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("payment profile", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("payment information", StringComparison.OrdinalIgnoreCase));

    // ------------------------------------------------------------------
    // Mapping / JSON helpers
    // ------------------------------------------------------------------

    private async Task<List<JsonElement>> GetListAsync(string basePath, CancellationToken cancellationToken)
    {
        var items = new List<JsonElement>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var separator = basePath.Contains('?') ? "&" : "?";
            var response = await _client.GetAsync($"{basePath}{separator}per_page={PageSize}&page={page}", cancellationToken);

            var json = response.Json;
            if (json is not { ValueKind: JsonValueKind.Array })
            {
                break;
            }

            var count = 0;
            foreach (var element in json.Value.EnumerateArray())
            {
                items.Add(element.Clone());
                count++;
            }

            if (count < PageSize)
            {
                break;
            }
        }

        return items;
    }

    private static SubscriptionPlanInfo MapPlan(JsonElement product) => new SubscriptionPlanInfo
    {
        Id = GetInt64(product, "id") ?? 0,
        Handle = GetString(product, "handle") ?? string.Empty,
        Name = GetString(product, "name") ?? string.Empty,
        Description = GetString(product, "description"),
        Price = GetDecimalFromCents(product, "price_in_cents") ?? 0m,
        // Maxio keeps currency at the site level; product objects don't carry it.
        CurrencyCode = GetString(product, "currency"),
        IntervalUnit = GetString(product, "interval_unit") ?? string.Empty,
        IntervalCount = GetInt32(product, "interval") ?? 1,
        TrialPeriodDays = GetInt32(product, "trial_interval"),
        ProductFamilyHandle = GetString(GetElement(product, "product_family"), "handle")
    };

    private static SubscriptionInfo MapSubscription(JsonElement subscription)
    {
        var product = GetElement(subscription, "product");
        var customer = GetElement(subscription, "customer");

        return new SubscriptionInfo
        {
            Id = GetInt64(subscription, "id") ?? 0,
            State = GetString(subscription, "state") ?? string.Empty,
            CustomerId = GetInt64(customer, "id") ?? 0,
            PlanId = GetInt64(product, "id") ?? 0,
            PlanHandle = GetString(product, "handle"),
            PlanName = GetString(product, "name"),
            Price = GetDecimalFromCents(subscription, "product_price_in_cents"),
            CurrencyCode = GetString(subscription, "currency"),
            IntervalUnit = GetString(product, "interval_unit"),
            CreatedAt = GetDate(subscription, "created_at"),
            NextBillingDate = GetDate(subscription, "next_assessment_at")
        };
    }

    private static SubscriptionInfo? ExtractSubscription(JsonElement? json)
    {
        if (json is not { } root)
        {
            return null;
        }

        if (TryUnwrap(root, "subscription", out var subscription))
        {
            return MapSubscription(subscription);
        }

        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("id", out _))
        {
            return MapSubscription(root);
        }

        return null;
    }

    private static long? ExtractCustomerId(JsonElement? json)
    {
        if (json is not { } root)
        {
            return null;
        }

        if (TryUnwrap(root, "customer", out var customer))
        {
            return GetInt64(customer, "id");
        }

        if (root.ValueKind == JsonValueKind.Object)
        {
            return GetInt64(root, "id");
        }

        return null;
    }

    private static bool TryUnwrap(JsonElement root, string key, out JsonElement inner)
    {
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty(key, out var value) &&
            value.ValueKind == JsonValueKind.Object)
        {
            inner = value;
            return true;
        }

        inner = default;
        return false;
    }

    private static JsonElement GetElement(JsonElement parent, string name)
        => parent.ValueKind == JsonValueKind.Object &&
           parent.TryGetProperty(name, out var value) &&
           value.ValueKind == JsonValueKind.Object
            ? value
            : default;

    private static string? GetString(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object &&
           element.TryGetProperty(name, out var value) &&
           value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static long? GetInt64(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object &&
           element.TryGetProperty(name, out var value) &&
           value.ValueKind == JsonValueKind.Number &&
           value.TryGetInt64(out var result)
            ? result
            : null;

    private static int? GetInt32(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object &&
           element.TryGetProperty(name, out var value) &&
           value.ValueKind == JsonValueKind.Number &&
           value.TryGetInt32(out var result)
            ? result
            : null;

    private static decimal? GetDecimalFromCents(JsonElement element, string name)
    {
        var cents = GetInt64(element, name);
        return cents.HasValue ? cents.Value / 100m : null;
    }

    private static DateTime? GetDate(JsonElement element, string name)
    {
        var raw = GetString(element, name);
        if (raw is not null &&
            DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            return parsed.UtcDateTime;
        }

        return null;
    }
}