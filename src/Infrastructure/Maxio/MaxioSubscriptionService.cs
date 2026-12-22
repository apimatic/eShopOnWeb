using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Maxio;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Maxio-backed implementation of <see cref="IMaxioBillingService"/>.
/// </summary>
/// <remarks>
/// Idempotency strategy (Maxio is the billing system of record — no local mapping table):
/// <list type="bullet">
/// <item>Customers are keyed by a stable <c>reference</c> derived from the eShopOnWeb user
/// name. Lookups use <c>GET /customers/lookup.json?reference=…</c>; creation sends a
/// deterministic <c>uniqueness_token</c> so a retried/double-clicked request is rejected by
/// Maxio with 409 instead of creating a second customer, and any "reference taken" race is
/// resolved by re-looking-up.</item>
/// <item>Subscriptions are guarded by listing the customer's existing subscriptions and
/// returning an existing live subscription for the same plan, plus a deterministic
/// <c>uniqueness_token</c> on creation for the same duplicate-submission protection.</item>
/// </list>
/// </remarks>
public class MaxioSubscriptionService : IMaxioBillingService
{
    private const int PageSize = 200;
    private const int MaxPages = 5;

    /// <summary>
    /// Maxio subscription states in which the subscription is still "live" for the customer
    /// (i.e. it should not be duplicated). Per the Maxio Subscription States documentation,
    /// live states are active, assessing, pending, trialing and paused; everything else
    /// (past_due, canceled, expired, …) is a problem or end-of-life state.
    /// </summary>
    private static readonly HashSet<string> LiveStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "active", "assessing", "pending", "trialing", "paused"
    };

    private readonly MaxioBillingClient _client;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioBillingClient client, IOptions<MaxioOptions> options, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<MaxioPlan>> GetSubscriptionPlansAsync(CancellationToken cancellationToken = default)
    {
        var familyHandle = _options.EnsureProductFamilyConfigured();

        var response = await _client.GetAsync(
            $"/product_families/handle:{familyHandle}/products.json?per_page={PageSize}&include_archived=false",
            cancellationToken);

        if (!response.IsSuccess)
        {
            throw ToException(response, "listing subscription plans");
        }

        var plans = new List<MaxioPlan>();
        foreach (var item in MaxioJson.EnumerateItems(response.Root ?? throw new MaxioApiException("Maxio returned an empty response while listing subscription plans.")))
        {
            var product = MaxioJson.GetObject(item, "product") ?? item;

            var handle = MaxioJson.GetString(product, "handle");
            if (string.IsNullOrWhiteSpace(handle))
            {
                _logger.LogWarning("Skipping Maxio product without a handle (id {ProductId}).", MaxioJson.GetInt64(product, "id"));
                continue;
            }

            plans.Add(new MaxioPlan(
                Id: MaxioJson.GetInt64(product, "id") ?? 0,
                Handle: handle,
                Name: MaxioJson.GetString(product, "name") ?? handle,
                Description: MaxioJson.GetString(product, "description"),
                PriceInCents: MaxioJson.GetInt64(product, "price_in_cents") ?? 0,
                Interval: MaxioJson.GetInt32(product, "interval") ?? 1,
                IntervalUnit: MaxioJson.GetString(product, "interval_unit"),
                TrialPriceInCents: MaxioJson.GetInt64(product, "trial_price_in_cents"),
                TrialInterval: MaxioJson.GetInt32(product, "trial_interval"),
                TrialIntervalUnit: MaxioJson.GetString(product, "trial_interval_unit"),
                RequireCreditCard: MaxioJson.GetBoolean(product, "require_credit_card"),
                Taxable: MaxioJson.GetBoolean(product, "taxable")));
        }

        return plans
            .Where(p => p.Handle is not null)
            .OrderBy(p => p.PriceInCents)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<MaxioCustomer> GetOrCreateCustomerAsync(MaxioCustomerInfo customerInfo, CancellationToken cancellationToken = default)
    {
        var existing = await TryGetCustomerByReferenceAsync(customerInfo.Reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var body = new
        {
            customer = new
            {
                first_name = customerInfo.FirstName,
                last_name = customerInfo.LastName,
                email = customerInfo.Email,
                reference = customerInfo.Reference
            },
            uniqueness_token = DeterministicToken($"customer:{customerInfo.Reference}")
        };

        var response = await _client.PostAsync("/customers.json", body, cancellationToken);

        if (response.IsSuccess)
        {
            var customerElement = MaxioJson.GetObject(response.Root!.Value, "customer") ?? response.Root!.Value;
            var created = ParseCustomer(customerElement);
            _logger.LogInformation("Created Maxio customer {CustomerId} for reference {Reference}.", created.Id, created.Reference);
            return created;
        }

        // 409 means Maxio already received a request with this uniqueness token, and a 422
        // "reference … taken" means a concurrent request won the race. In both cases the
        // customer exists — re-look-up instead of failing.
        if (response.StatusCode == System.Net.HttpStatusCode.Conflict || IsReferenceTaken(response))
        {
            var raced = await TryGetCustomerByReferenceAsync(customerInfo.Reference, cancellationToken);
            if (raced is not null)
            {
                _logger.LogInformation("Maxio customer for reference {Reference} was created concurrently; using existing customer {CustomerId}.", customerInfo.Reference, raced.Id);
                return raced;
            }
        }

        throw ToException(response, "creating Maxio customer");
    }

    public async Task<MaxioSubscriptionEnrollment> SubscribeAsync(MaxioCustomerInfo customerInfo, string productHandle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(productHandle))
        {
            // No explicit plan requested — fall back to the first available plan in the
            // configured product family (plans are ordered by price, then name).
            var plans = await GetSubscriptionPlansAsync(cancellationToken);
            if (plans.Count == 0)
            {
                throw new MaxioApiException(System.Net.HttpStatusCode.NotFound,
                    new[] { $"No subscription plans are available in the configured Maxio product family." });
            }

            productHandle = plans[0].Handle;
            _logger.LogInformation("No product handle supplied; defaulting to the first available plan '{ProductHandle}'.", productHandle);
        }

        var customer = await GetOrCreateCustomerAsync(customerInfo, cancellationToken);

        var existing = (await ListSubscriptionsAsync(customer.Id, cancellationToken))
            .FirstOrDefault(s => IsLive(s) && MatchesProduct(s, productHandle));
        if (existing is not null)
        {
            _logger.LogInformation(
                "Customer {CustomerId} already has live subscription {SubscriptionId} ({State}) to plan '{ProductHandle}'; returning it.",
                customer.Id, existing.Id, existing.State, productHandle);
            return new MaxioSubscriptionEnrollment(existing, AlreadyExisted: true);
        }

        var subscriptionReference = $"{customerInfo.Reference}-sub-{productHandle}";
        var created = await CreateSubscriptionAsync(customer.Id, productHandle, subscriptionReference,
            DeterministicToken($"subscription:{subscriptionReference}:{productHandle}"),
            paymentCollectionMethod: null, cancellationToken);

        if (created is not null)
        {
            return new MaxioSubscriptionEnrollment(created, AlreadyExisted: false);
        }

        // The deterministic token was rejected as a duplicate submission (409), which means an
        // earlier identical request was received. Re-check for a live subscription before
        // giving up.
        var raced = (await ListSubscriptionsAsync(customer.Id, cancellationToken))
            .FirstOrDefault(s => IsLive(s) && MatchesProduct(s, productHandle));
        if (raced is not null)
        {
            return new MaxioSubscriptionEnrollment(raced, AlreadyExisted: true);
        }

        // No live subscription exists despite the duplicate-token rejection (e.g. the earlier
        // subscription was canceled in the meantime). Retry once with a fresh random token.
        _logger.LogWarning("Duplicate uniqueness token for subscription to '{ProductHandle}' but no live subscription found; retrying with a fresh token.", productHandle);
        created = await CreateSubscriptionAsync(customer.Id, productHandle, subscriptionReference,
            Guid.NewGuid().ToString(), paymentCollectionMethod: null, cancellationToken);
        if (created is not null)
        {
            return new MaxioSubscriptionEnrollment(created, AlreadyExisted: false);
        }

        throw new MaxioApiException(System.Net.HttpStatusCode.Conflict,
            new[] { $"Could not subscribe to plan '{productHandle}': a duplicate submission was detected but no live subscription exists." });
    }

    public async Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(MaxioCustomerInfo customerInfo, CancellationToken cancellationToken = default)
    {
        var customer = await TryGetCustomerByReferenceAsync(customerInfo.Reference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<MaxioSubscription>();
        }

        return await ListSubscriptionsAsync(customer.Id, cancellationToken);
    }

    /// <summary>
    /// Creates a subscription, transparently falling back to invoice (remittance) collection
    /// when Maxio refuses cardless automatic billing on this site ("No payment method was on
    /// file for the … balance"). Returns null when the attempt was rejected as a duplicate
    /// submission (409) so the caller can re-check for an existing subscription.
    /// </summary>
    private async Task<MaxioSubscription?> CreateSubscriptionAsync(
        long customerId,
        string productHandle,
        string subscriptionReference,
        string uniquenessToken,
        string? paymentCollectionMethod,
        CancellationToken cancellationToken)
    {
        var subscription = new Dictionary<string, object>
        {
            ["product_handle"] = productHandle,
            ["customer_id"] = customerId,
            ["reference"] = subscriptionReference
        };
        if (paymentCollectionMethod is not null)
        {
            subscription["payment_collection_method"] = paymentCollectionMethod;
        }

        var response = await _client.PostAsync("/subscriptions.json", new { subscription, uniqueness_token = uniquenessToken }, cancellationToken);

        if (response.IsSuccess)
        {
            var subscriptionElement = MaxioJson.GetObject(response.Root!.Value, "subscription") ?? response.Root!.Value;
            var created = ParseSubscription(subscriptionElement, productHandle);
            _logger.LogInformation("Created Maxio subscription {SubscriptionId} ({State}) for customer {CustomerId} on plan '{ProductHandle}'.",
                created.Id, created.State, customerId, productHandle);
            return created;
        }

        if (response.StatusCode == System.Net.HttpStatusCode.Conflict)
        {
            return null; // duplicate submission — caller re-checks
        }

        if (response.ErrorMessages().Any(m => m.Contains("payment method", StringComparison.OrdinalIgnoreCase) ||
                                             m.Contains("payment profile", StringComparison.OrdinalIgnoreCase)))
        {
            if (paymentCollectionMethod is null)
            {
                _logger.LogInformation("Maxio requires a payment method for automatic collection on plan '{ProductHandle}'; retrying with invoice (remittance) collection.", productHandle);
                return await CreateSubscriptionAsync(customerId, productHandle, subscriptionReference,
                    Guid.NewGuid().ToString(), paymentCollectionMethod: "remittance", cancellationToken);
            }

            _logger.LogWarning("Maxio rejected the remittance fallback for plan '{ProductHandle}': {Errors}", productHandle, string.Join("; ", response.ErrorMessages()));
        }

        throw ToException(response, $"subscribing to plan '{productHandle}'");
    }

    private async Task<MaxioCustomer?> TryGetCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await _client.GetAsync($"/customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);

        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccess)
        {
            throw ToException(response, $"looking up Maxio customer '{reference}'");
        }

        var customer = MaxioJson.GetObject(response.Root!.Value, "customer") ?? response.Root!.Value;
        return ParseCustomer(customer);
    }

    private async Task<IReadOnlyList<MaxioSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var subscriptions = new List<MaxioSubscription>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var response = await _client.GetAsync($"/customers/{customerId}/subscriptions.json?per_page={PageSize}&page={page}", cancellationToken);
            if (!response.IsSuccess)
            {
                throw ToException(response, $"listing subscriptions for Maxio customer {customerId}");
            }

            var pageItems = new List<JsonElement>();
            foreach (var item in MaxioJson.EnumerateItems(response.Root!.Value))
            {
                pageItems.Add(MaxioJson.GetObject(item, "subscription") ?? item);
            }

            subscriptions.AddRange(pageItems.Select(p => ParseSubscription(p, productHandleFallback: null)));

            if (pageItems.Count < PageSize)
            {
                break;
            }
        }

        return subscriptions;
    }

    private static MaxioCustomer ParseCustomer(JsonElement customer) => new(
        Id: MaxioJson.GetInt64(customer, "id") ?? 0,
        Reference: MaxioJson.GetString(customer, "reference"),
        Email: MaxioJson.GetString(customer, "email"),
        FirstName: MaxioJson.GetString(customer, "first_name"),
        LastName: MaxioJson.GetString(customer, "last_name"),
        CreatedAt: MaxioJson.GetDateTimeOffset(customer, "created_at"));

    private static MaxioSubscription ParseSubscription(JsonElement subscription, string? productHandleFallback)
    {
        var product = MaxioJson.GetObject(subscription, "product");

        return new MaxioSubscription(
            Id: MaxioJson.GetInt64(subscription, "id") ?? 0,
            Reference: MaxioJson.GetString(subscription, "reference"),
            State: MaxioJson.GetString(subscription, "state") ?? "unknown",
            ProductHandle: product is not null ? MaxioJson.GetString(product.Value, "handle") : productHandleFallback,
            ProductName: product is not null ? MaxioJson.GetString(product.Value, "name") : null,
            ProductPriceInCents: MaxioJson.GetInt64(subscription, "product_price_in_cents"),
            ProductInterval: product is not null ? MaxioJson.GetInt32(product.Value, "interval") : null,
            ProductIntervalUnit: product is not null ? MaxioJson.GetString(product.Value, "interval_unit") : null,
            CurrentPeriodEndsAt: MaxioJson.GetDateTimeOffset(subscription, "current_period_ends_at"),
            NextAssessmentAt: MaxioJson.GetDateTimeOffset(subscription, "next_assessment_at"),
            CreatedAt: MaxioJson.GetDateTimeOffset(subscription, "created_at"),
            ActivatedAt: MaxioJson.GetDateTimeOffset(subscription, "activated_at"),
            CancelAtEndOfPeriod: subscription.ValueKind == System.Text.Json.JsonValueKind.Object &&
                                  subscription.TryGetProperty("cancel_at_end_of_period", out var cancelFlag) &&
                                  cancelFlag.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False
                ? cancelFlag.GetBoolean()
                : null,
            BalanceInCents: MaxioJson.GetInt64(subscription, "balance_in_cents") ?? 0);
    }

    private static bool IsLive(MaxioSubscription subscription) => LiveStates.Contains(subscription.State);

    private static bool MatchesProduct(MaxioSubscription subscription, string productHandle) =>
        string.Equals(subscription.ProductHandle, productHandle, StringComparison.OrdinalIgnoreCase);

    private static bool IsReferenceTaken(MaxioHttpResponse response) =>
        response.ErrorMessages().Any(m => m.Contains("reference", StringComparison.OrdinalIgnoreCase) &&
                                          (m.Contains("taken", StringComparison.OrdinalIgnoreCase) ||
                                           m.Contains("already", StringComparison.OrdinalIgnoreCase)));

    private static MaxioApiException ToException(MaxioHttpResponse response, string operation) =>
        new(response.StatusCode, response.ErrorMessages(),
            $"Maxio Billing API failed while {operation}: {string.Join("; ", response.ErrorMessages())}");

    /// <summary>
    /// Derives a stable GUID from a string key so that retries of the same logical request
    /// carry the same Maxio uniqueness token (409 on duplicates within 60 minutes), while
    /// different logical requests never collide.
    /// </summary>
    internal static string DeterministicToken(string key)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"eShopOnWeb:{key}"));
        return new Guid(hash.AsSpan(0, 16)).ToString();
    }
}