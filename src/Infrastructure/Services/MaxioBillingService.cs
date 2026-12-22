using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Services;

/// <summary>
/// Maxio (Advanced Billing) Billing API client used as the system of record for
/// recurring subscription billing.
///
/// Authentication: HTTP Basic over TLS with the API key as the username and the
/// literal "X" as the password (per Maxio Billing API authentication docs).
///
/// Idempotency strategy (so a double-click never creates two customers/subscriptions):
///  - Customers are keyed by a deterministic <c>reference</c> derived from the eShopOnWeb
///    user id; lookup happens before create and a duplicate-reference 422 is reconciled
///    by a second lookup (Maxio enforces reference uniqueness).
///  - Subscriptions carry a deterministic <c>reference</c> per (user, plan) and a
///    deterministic <c>uniqueness_token</c>. A live subscription to the same plan is
///    returned as-is; a duplicate-prevention 409 (same token seen within 60 minutes)
///    is reconciled by reading the subscription back by reference instead of blindly
///    retrying, per Maxio duplicate-prevention guidance.
/// </summary>
public class MaxioBillingService : IMaxioBillingService
{
    private const int PageSize = 200; // Maxio maximum per_page
    private const string BasicAuthPassword = "X";

    /// <summary>
    /// Payment collection method used when creating subscriptions.
    ///
    /// The eShopOnWeb subscribe flow enrolls users without capturing a payment method:
    /// the seeded sandbox plans are configured so that no card is required, and the hero
    /// flow must work without card capture / 3-D Secure. Maxio's "automatic" collection
    /// mode requires a payment method on file to capture the initial charge of a no-trial
    /// paid plan (it returns 422 "No payment method was on file for the ... balance"), so
    /// subscriptions are created with "remittance" collection instead: the subscription
    /// becomes active immediately and an invoice is generated at renewal rather than an
    /// automatic card charge. See core-concepts/subscription-signup ("Payment Methods")
    /// in the Billing API docs.
    /// </summary>
    private const string PaymentCollectionMethod = "remittance";

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    // Maxio response bodies are serialized verbatim (no naming policy); request
    // payloads are built with explicit snake_case anonymous objects.
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioSettings _settings;
    private readonly IAppLogger<MaxioBillingService> _logger;

    public MaxioBillingService(
        HttpClient httpClient,
        IOptions<MaxioSettings> settings,
        IAppLogger<MaxioBillingService> logger)
    {
        _httpClient = httpClient;
        _settings = settings.Value;
        _logger = logger;

        if (!string.IsNullOrWhiteSpace(_settings.ApiKey))
        {
            var credentials = Convert.ToBase64String(
                Encoding.ASCII.GetBytes($"{_settings.ApiKey}:{BasicAuthPassword}"));
            _httpClient.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Basic", credentials);
        }

        _httpClient.DefaultRequestHeaders.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task<IReadOnlyList<MaxioPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        EnsureProductFamilyConfigured();

        var plans = new List<MaxioPlan>();
        var page = 1;
        while (true)
        {
            var url = $"/product_families/handle:{Uri.EscapeDataString(_settings.ProductFamilyHandle!)}/products.json" +
                      $"?include_archived=false&per_page={PageSize}&page={page}";
            var batch = await GetWrapperArrayAsync<ProductDto>("product", url, cancellationToken);
            foreach (var product in batch)
            {
                if (product.ArchivedAt is null)
                {
                    plans.Add(MapPlan(product));
                }
            }

            if (batch.Count < PageSize)
            {
                break;
            }

            page++;
        }

        _logger.LogInformation("Retrieved {Count} subscription plan(s) from Maxio product family '{FamilyHandle}'.",
            plans.Count, _settings.ProductFamilyHandle);

        return plans;
    }

    public async Task<MaxioSubscription> SubscribeAsync(
        MaxioSubscriber subscriber,
        string planHandle,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        ArgumentNullException.ThrowIfNull(subscriber);
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new ArgumentException("A plan handle is required.", nameof(planHandle));
        }

        // 1. Validate the plan exists (and belongs to the configured family when known).
        var product = await GetProductByHandleAsync(planHandle, cancellationToken);
        if (product is null)
        {
            throw new MaxioApiException(StatusCodes.NotFound,
                $"Subscription plan '{planHandle}' was not found.");
        }

        if (!string.IsNullOrWhiteSpace(_settings.ProductFamilyHandle) &&
            !string.IsNullOrEmpty(product.ProductFamily?.Handle) &&
            !string.Equals(product.ProductFamily!.Handle, _settings.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase))
        {
            throw new MaxioApiException(StatusCodes.UnprocessableEntity,
                $"Subscription plan '{planHandle}' does not belong to product family '{_settings.ProductFamilyHandle}'.");
        }

        // 2. Ensure the Maxio customer exists (idempotent, keyed on reference).
        var customer = await EnsureCustomerAsync(subscriber, cancellationToken);

        // 3. Return an existing live subscription to the same plan, if any.
        var existing = (await ListCustomerSubscriptionsAsync(customer.Id, cancellationToken))
            .FirstOrDefault(s => s.IsLive &&
                                 string.Equals(s.PlanHandle, planHandle, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            _logger.LogInformation(
                "Customer {CustomerReference} already has live subscription {SubscriptionId} to plan '{PlanHandle}'; returning the existing subscription.",
                subscriber.CustomerReference, existing.Id, planHandle);
            return existing;
        }

        // 4. Create the subscription. The deterministic reference + uniqueness token make
        //    concurrent double-submit safe: the second request is rejected with 409 and is
        //    reconciled by reading the subscription back.
        var reference = BuildSubscriptionReference(subscriber, planHandle);
        var uniquenessToken = BuildUniquenessToken(subscriber.UserId, planHandle);
        try
        {
            var created = await CreateSubscriptionAsync(customer.Id, planHandle, reference, uniquenessToken, cancellationToken);
            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} (state {State}) for customer {CustomerReference} on plan '{PlanHandle}'.",
                created.Id, created.State, subscriber.CustomerReference, planHandle);
            return created;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == StatusCodes.Conflict)
        {
            return await ReconcileDuplicateSubmissionAsync(subscriber, planHandle, reference, ex, cancellationToken);
        }
    }

    public async Task<IReadOnlyList<MaxioSubscription>> GetSubscriptionsAsync(
        string customerReference,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        if (string.IsNullOrWhiteSpace(customerReference))
        {
            return Array.Empty<MaxioSubscription>();
        }

        var customer = await LookupCustomerAsync(customerReference, cancellationToken);
        if (customer is null)
        {
            // No Maxio customer yet => the user has never subscribed.
            return Array.Empty<MaxioSubscription>();
        }

        return await ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
    }

    // --------------------------------------------------------------------------------
    // Idempotent flows
    // --------------------------------------------------------------------------------

    private async Task<MaxioCustomerRef> EnsureCustomerAsync(MaxioSubscriber subscriber, CancellationToken cancellationToken)
    {
        var existing = await LookupCustomerAsync(subscriber.CustomerReference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        try
        {
            var created = await CreateCustomerAsync(subscriber, cancellationToken);
            _logger.LogInformation("Created Maxio customer {CustomerId} with reference '{Reference}'.",
                created.Id, created.Reference);
            return created;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == StatusCodes.UnprocessableEntity)
        {
            // Reference uniqueness is the only create-time validation restriction in Maxio:
            // a concurrent request may have created the customer between our lookup and create.
            var raced = await LookupCustomerAsync(subscriber.CustomerReference, cancellationToken);
            if (raced is not null)
            {
                _logger.LogInformation("Maxio customer with reference '{Reference}' was created concurrently; using it.",
                    subscriber.CustomerReference);
                return raced;
            }

            throw;
        }
    }

    private async Task<MaxioSubscription> ReconcileDuplicateSubmissionAsync(
        MaxioSubscriber subscriber,
        string planHandle,
        string reference,
        MaxioApiException conflict,
        CancellationToken cancellationToken)
    {
        // A 409 means the same uniqueness token was already submitted within the last
        // 60 minutes. Per Maxio guidance, do not blindly retry: read the resource back.
        var found = await FindSubscriptionByReferenceAsync(reference, cancellationToken);
        if (found is { IsLive: true })
        {
            _logger.LogInformation(
                "Reconciled duplicate subscribe request to existing subscription {SubscriptionId} for customer {CustomerReference}.",
                found.Id, subscriber.CustomerReference);
            return found;
        }

        // Either the earlier attempt is still in flight (its subscription may not be visible
        // yet) or it failed validation / was canceled. Surface a conflict rather than risk
        // creating a duplicate; the caller can retry shortly, at which point the live
        // subscription (if any) is found by the pre-check.
        _logger.LogWarning(
            "Duplicate subscribe request for customer {CustomerReference} on plan '{PlanHandle}' could not be reconciled to a live subscription (upstream: {Upstream}).",
            subscriber.CustomerReference, planHandle, conflict.Message);

        var errors = new List<string>
        {
            "A subscription request for this plan is already being processed or was recently completed. Please retry in a moment."
        };
        errors.AddRange(conflict.Errors);
        throw new MaxioApiException(StatusCodes.Conflict, errors.First(), errors);
    }

    // --------------------------------------------------------------------------------
    // Billing API calls
    // --------------------------------------------------------------------------------

    private async Task<MaxioCustomerRef?> LookupCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var url = $"/customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        using var document = await GetDocumentAsync(url, notFoundIsNull: true, "lookup customer", cancellationToken);
        if (document is null)
        {
            return null;
        }

        var response = document.Deserialize<CustomerResponse>(ReadOptions);
        var customer = response?.Customer;
        return customer is null ? null : new MaxioCustomerRef(customer.Id, customer.Reference);
    }

    private async Task<MaxioCustomerRef> CreateCustomerAsync(MaxioSubscriber subscriber, CancellationToken cancellationToken)
    {
        var payload = new
        {
            customer = new
            {
                first_name = subscriber.FirstName,
                last_name = subscriber.LastName,
                email = subscriber.Email,
                reference = subscriber.CustomerReference
            }
        };

        using var document = await PostDocumentAsync("/customers.json", payload, "create customer", cancellationToken);
        var response = document.Deserialize<CustomerResponse>(ReadOptions);
        var customer = response?.Customer
                       ?? throw new MaxioApiException(StatusCodes.UnprocessableEntity,
                           "Maxio did not return the created customer.");
        return new MaxioCustomerRef(customer.Id, customer.Reference);
    }

    private async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var subscriptions = new List<MaxioSubscription>();
        var page = 1;
        while (true)
        {
            var url = $"/customers/{customerId}/subscriptions.json?per_page={PageSize}&page={page}";
            var batch = await GetWrapperArrayAsync<SubscriptionDto>("subscription", url, cancellationToken);
            subscriptions.AddRange(batch.Select(MapSubscription));
            if (batch.Count < PageSize)
            {
                break;
            }

            page++;
        }

        return subscriptions;
    }

    private async Task<ProductDto?> GetProductByHandleAsync(string handle, CancellationToken cancellationToken)
    {
        var url = $"/products/handle/{Uri.EscapeDataString(handle)}.json";
        using var document = await GetDocumentAsync(url, notFoundIsNull: true, "read product by handle", cancellationToken);
        if (document is null)
        {
            return null;
        }

        var response = document.Deserialize<ProductResponse>(ReadOptions);
        return response?.Product;
    }

    private async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var url = $"/subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        using var document = await GetDocumentAsync(url, notFoundIsNull: true, "find subscription", cancellationToken);
        if (document is null)
        {
            return null;
        }

        var response = document.Deserialize<SubscriptionResponse>(ReadOptions);
        return response?.Subscription is null ? null : MapSubscription(response.Subscription);
    }

    private async Task<MaxioSubscription> CreateSubscriptionAsync(
        long customerId,
        string planHandle,
        string reference,
        string uniquenessToken,
        CancellationToken cancellationToken)
    {
        var payload = new
        {
            subscription = new
            {
                product_handle = planHandle,
                customer_id = customerId,
                reference,
                payment_collection_method = PaymentCollectionMethod
            },
            uniqueness_token = uniquenessToken
        };

        using var document = await PostDocumentAsync("/subscriptions.json", payload, "create subscription", cancellationToken);
        var response = document.Deserialize<SubscriptionResponse>(ReadOptions);
        return response?.Subscription is null
            ? throw new MaxioApiException(StatusCodes.UnprocessableEntity, "Maxio did not return the created subscription.")
            : MapSubscription(response.Subscription);
    }

    // --------------------------------------------------------------------------------
    // HTTP plumbing
    // --------------------------------------------------------------------------------

    private async Task<JsonDocument?> GetDocumentAsync(string url, bool notFoundIsNull, string operation, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (notFoundIsNull && response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        EnsureSuccess(response, body, operation);
        return ParseBody(body, operation);
    }

    private async Task<JsonDocument> PostDocumentAsync(string url, object payload, string operation, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(payload, WriteOptions);
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        EnsureSuccess(response, body, operation);
        return ParseBody(body, operation)
               ?? throw new MaxioApiException((int)response.StatusCode, $"Maxio API {operation} returned an empty response.");
    }

    private async Task<List<T>> GetWrapperArrayAsync<T>(string wrapperKey, string url, CancellationToken cancellationToken)
        where T : class
    {
        // Maxio list endpoints return a JSON array whose elements wrap the resource,
        // e.g. [{"product": {...}}] or [{"subscription": {...}}].
        using var document = await GetDocumentAsync(url, notFoundIsNull: false, url, cancellationToken)
                             ?? throw new MaxioApiException(StatusCodes.NotFound, $"Maxio API resource '{url}' was not found.");

        var results = new List<T>();
        if (document.RootElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (element.ValueKind == JsonValueKind.Object &&
                    element.TryGetProperty(wrapperKey, out var wrapped) &&
                    wrapped.ValueKind == JsonValueKind.Object)
                {
                    var item = wrapped.Deserialize<T>(ReadOptions);
                    if (item is not null)
                    {
                        results.Add(item);
                    }
                }
            }
        }

        return results;
    }

    private static JsonDocument? ParseBody(string body, string operation)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw new MaxioApiException(StatusCodes.BadGateway,
                $"Maxio API {operation} returned a malformed response.");
        }
    }

    private void EnsureSuccess(HttpResponseMessage response, string body, string operation)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var errors = ParseErrors(body);
        var detail = errors.Count > 0 ? string.Join(" ", errors) : response.ReasonPhrase;
        _logger.LogWarning("Maxio API '{Operation}' failed with {StatusCode}: {Body}",
            operation, (int)response.StatusCode, Truncate(body, 500));

        throw new MaxioApiException((int)response.StatusCode,
            $"Maxio API {operation} failed: {detail}", errors);
    }

    private static IReadOnlyList<string> ParseErrors(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("errors", out var errorsElement))
            {
                return FlattenErrors(errorsElement);
            }

            return new[] { Truncate(body, 300) };
        }
        catch (JsonException)
        {
            return new[] { Truncate(body, 300) };
        }
    }

    private static List<string> FlattenErrors(JsonElement element)
    {
        var errors = new List<string>();
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                errors.Add(element.GetString() ?? string.Empty);
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    errors.AddRange(FlattenErrors(item));
                }
                break;
            default:
                errors.Add(element.GetRawText());
                break;
        }

        return errors.Where(e => !string.IsNullOrWhiteSpace(e)).ToList();
    }

    private static string Truncate(string value, int maxLength) =>
        string.IsNullOrEmpty(value) || value.Length <= maxLength ? value : value[..maxLength] + "...";

    // --------------------------------------------------------------------------------
    // Mapping & helpers
    // --------------------------------------------------------------------------------

    private static MaxioPlan MapPlan(ProductDto product) => new()
    {
        Id = product.Id,
        Handle = product.Handle,
        Name = product.Name ?? string.Empty,
        Description = product.Description,
        PriceInCents = product.PriceInCents,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit ?? string.Empty,
        RequireCreditCard = product.RequireCreditCard,
        Taxable = product.Taxable,
        InitialChargeInCents = product.InitialChargeInCents,
        TrialPriceInCents = product.TrialPriceInCents,
        TrialInterval = product.TrialInterval,
        TrialIntervalUnit = product.TrialIntervalUnit
    };

    private static MaxioSubscription MapSubscription(SubscriptionDto subscription) => new()
    {
        Id = subscription.Id,
        State = subscription.State ?? string.Empty,
        Reference = subscription.Reference,
        PlanHandle = subscription.Product?.Handle,
        PlanName = subscription.Product?.Name,
        PriceInCents = subscription.Product?.PriceInCents ?? subscription.ProductPriceInCents,
        Interval = subscription.Product?.Interval,
        IntervalUnit = subscription.Product?.IntervalUnit,
        NextBillingAt = subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt,
        CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
        ActivatedAt = subscription.ActivatedAt,
        CreatedAt = subscription.CreatedAt,
        BalanceInCents = subscription.BalanceInCents ?? 0
    };

    internal static string BuildSubscriptionReference(MaxioSubscriber subscriber, string planHandle) =>
        $"eshop-{subscriber.UserId}-{planHandle}";

    /// <summary>
    /// Deterministic uniqueness token for a (user, plan) subscribe operation. Maxio rejects
    /// repeats of the same token within 60 minutes with 409, which is what makes concurrent
    /// double-clicks safe. See about-the-api/duplicate-prevention.
    /// </summary>
    internal static string BuildUniquenessToken(string userId, string planHandle)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"eshop-subscribe|{userId}|{planHandle}"));
        return new Guid(hash.AsSpan(0, 16)).ToString("D");
    }

    private void EnsureConfigured()
    {
        if (!_settings.IsConfigured)
        {
            throw new MaxioConfigurationException(
                "Maxio billing is not configured. Set Maxio:ApiKey and Maxio:Subdomain (or Maxio:BaseUrl).");
        }
    }

    private void EnsureProductFamilyConfigured()
    {
        if (string.IsNullOrWhiteSpace(_settings.ProductFamilyHandle))
        {
            throw new MaxioConfigurationException(
                "Maxio billing is not fully configured. Set Maxio:ProductFamilyHandle to the product family that contains the subscription plans.");
        }
    }

    private sealed record MaxioCustomerRef(long Id, string? Reference);

    private static class StatusCodes
    {
        public const int BadRequest = 400;
        public const int NotFound = 404;
        public const int Conflict = 409;
        public const int UnprocessableEntity = 422;
        public const int BadGateway = 502;
    }

    // --------------------------------------------------------------------------------
    // Response DTOs (Maxio JSON uses snake_case)
    // --------------------------------------------------------------------------------

    private sealed class CustomerResponse
    {
        [JsonPropertyName("customer")]
        public CustomerDto? Customer { get; set; }
    }

    private sealed class CustomerDto
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("reference")]
        public string? Reference { get; set; }
    }

    private sealed class ProductResponse
    {
        [JsonPropertyName("product")]
        public ProductDto? Product { get; set; }
    }

    private sealed class ProductDto
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("handle")]
        public string? Handle { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("description")]
        public string? Description { get; set; }

        [JsonPropertyName("price_in_cents")]
        public long PriceInCents { get; set; }

        [JsonPropertyName("interval")]
        public int Interval { get; set; }

        [JsonPropertyName("interval_unit")]
        public string? IntervalUnit { get; set; }

        [JsonPropertyName("require_credit_card")]
        public bool RequireCreditCard { get; set; }

        [JsonPropertyName("taxable")]
        public bool Taxable { get; set; }

        [JsonPropertyName("initial_charge_in_cents")]
        public long? InitialChargeInCents { get; set; }

        [JsonPropertyName("trial_price_in_cents")]
        public long? TrialPriceInCents { get; set; }

        [JsonPropertyName("trial_interval")]
        public int? TrialInterval { get; set; }

        [JsonPropertyName("trial_interval_unit")]
        public string? TrialIntervalUnit { get; set; }

        [JsonPropertyName("archived_at")]
        [JsonConverter(typeof(TolerantDateTimeOffsetConverter))]
        public DateTimeOffset? ArchivedAt { get; set; }

        [JsonPropertyName("product_family")]
        public ProductFamilyDto? ProductFamily { get; set; }
    }

    private sealed class ProductFamilyDto
    {
        [JsonPropertyName("handle")]
        public string? Handle { get; set; }
    }

    private sealed class SubscriptionResponse
    {
        [JsonPropertyName("subscription")]
        public SubscriptionDto? Subscription { get; set; }
    }

    private sealed class SubscriptionDto
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("state")]
        public string? State { get; set; }

        [JsonPropertyName("reference")]
        public string? Reference { get; set; }

        [JsonPropertyName("product_price_in_cents")]
        public long? ProductPriceInCents { get; set; }

        [JsonPropertyName("current_period_ends_at")]
        [JsonConverter(typeof(TolerantDateTimeOffsetConverter))]
        public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

        [JsonPropertyName("next_assessment_at")]
        [JsonConverter(typeof(TolerantDateTimeOffsetConverter))]
        public DateTimeOffset? NextAssessmentAt { get; set; }

        [JsonPropertyName("current_period_started_at")]
        [JsonConverter(typeof(TolerantDateTimeOffsetConverter))]
        public DateTimeOffset? CurrentPeriodStartedAt { get; set; }

        [JsonPropertyName("activated_at")]
        [JsonConverter(typeof(TolerantDateTimeOffsetConverter))]
        public DateTimeOffset? ActivatedAt { get; set; }

        [JsonPropertyName("created_at")]
        [JsonConverter(typeof(TolerantDateTimeOffsetConverter))]
        public DateTimeOffset? CreatedAt { get; set; }

        [JsonPropertyName("balance_in_cents")]
        public long? BalanceInCents { get; set; }

        [JsonPropertyName("product")]
        public ProductDto? Product { get; set; }
    }

    /// <summary>
    /// Maxio date values are ISO 8601 in API responses, but webhook-style payloads have been
    /// observed with "yyyy-MM-dd HH:mm:ss ±ZZzz". Parse tolerantly so an unexpected format
    /// degrades to a null date instead of failing the whole response.
    /// </summary>
    private sealed class TolerantDateTimeOffsetConverter : JsonConverter<DateTimeOffset?>
    {
        public override DateTimeOffset? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Null)
            {
                return null;
            }

            var value = reader.GetString();
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
                ? parsed
                : null;
        }

        public override void Write(Utf8JsonWriter writer, DateTimeOffset? value, JsonSerializerOptions options) =>
            throw new NotSupportedException();
    }
}