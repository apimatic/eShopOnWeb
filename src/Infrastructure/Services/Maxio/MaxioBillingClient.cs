using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio;

/// <summary>
/// HttpClient-based client for the subset of the Maxio Advanced Billing API used by
/// the eShopOnWeb subscription flow.
///
/// Authentication is HTTP Basic with the site API key as the username and "X" as the password,
/// per the Maxio Billing API documentation. The base address is resolved from the
/// "Maxio" configuration section (see <see cref="MaxioOptions"/>).
/// </summary>
public class MaxioBillingClient : IMaxioBillingClient
{
    // The Billing API uses the API key as the Basic auth username and "X" as the password.
    private const string BasicAuthPassword = "X";

    private const int PageSize = 200; // Max allowed per_page on list endpoints.
    private const int MaxPages = 100; // Safety valve for the pagination loop.

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static readonly JsonDocument EmptyItems = JsonDocument.Parse("[]");

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioBillingClient> _logger;

    public MaxioBillingClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioBillingClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;

        _httpClient.BaseAddress = new Uri(_options.ResolveBaseUrl());
        _httpClient.Timeout = TimeSpan.FromSeconds(30);
        _httpClient.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();

        var request = new HttpRequestMessage(HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}");
        AddAuth(request);

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
        var customer = ReadObject(document.RootElement, "customer");
        return MapCustomer(customer);
    }

    public async Task<MaxioCustomer> EnsureCustomerAsync(
        string reference,
        string firstName,
        string lastName,
        string email,
        CancellationToken cancellationToken = default)
    {
        var existing = await FindCustomerByReferenceAsync(reference, cancellationToken);
        if (existing != null)
        {
            return existing;
        }

        var body = new CreateCustomerBody
        {
            Customer = new CreateCustomerBody.CustomerPayload
            {
                Reference = reference,
                FirstName = firstName,
                LastName = lastName,
                Email = email
            }
        };

        var request = new HttpRequestMessage(HttpMethod.Post, "customers.json")
        {
            Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/json")
        };
        AddAuth(request);

        using var response = await _httpClient.SendAsync(request, cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            // A duplicate-reference error means another concurrent request won the race and
            // already created the customer; re-fetch instead of failing (keeps this idempotent).
            var exception = await BuildExceptionAsync(response, cancellationToken);
            if (IsDuplicateReferenceError(exception))
            {
                _logger.LogInformation(
                    "Maxio customer with reference {Reference} was created concurrently; re-fetching.", reference);
                var raced = await FindCustomerByReferenceAsync(reference, cancellationToken);
                if (raced != null)
                {
                    return raced;
                }
            }

            throw exception;
        }

        using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
        var customer = MapCustomer(ReadObject(document.RootElement, "customer"));
        _logger.LogInformation("Created Maxio customer {CustomerId} for reference {Reference}.", customer.Id, reference);
        return customer;
    }

    public async Task<IReadOnlyList<MaxioSubscriptionPlan>> ListSubscriptionPlansAsync(CancellationToken cancellationToken = default)
    {
        EnsureConfigured();

        var familyHandle = Uri.EscapeDataString($"handle:{_options.ProductFamilyHandle}");
        var plans = new List<MaxioSubscriptionPlan>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var request = new HttpRequestMessage(HttpMethod.Get,
                $"product_families/{familyHandle}/products.json?per_page={PageSize}&page={page}");
            AddAuth(request);

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            await EnsureSuccessAsync(response, cancellationToken);

            using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
            var items = ReadItems(document.RootElement);
            foreach (var item in items.EnumerateArray())
            {
                if (item.TryGetProperty("product", out var product))
                {
                    plans.Add(MapPlan(product));
                }
            }

            if (items.GetArrayLength() < PageSize)
            {
                break;
            }
        }

        return plans;
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(
        long customerId,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();

        var request = new HttpRequestMessage(HttpMethod.Get, $"customers/{customerId}/subscriptions.json");
        AddAuth(request);

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);

        using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
        var items = ReadItems(document.RootElement);
        return items.EnumerateArray()
            .Select(item => item.TryGetProperty("subscription", out var subscription)
                ? MapSubscription(subscription)
                : MapSubscription(item))
            .ToList();
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        string customerReference,
        string productHandle,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();

        try
        {
            return await PostSubscriptionAsync(customerReference, productHandle, paymentCollectionMethod: null, cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity && RequiresPaymentMethod(ex))
        {
            // The plan is configured as not requiring a payment method, but the site defaults
            // to automatic collection. Fall back to invoice-based collection so enrollment
            // works without card capture.
            _logger.LogInformation(
                "Maxio rejected signup for customer reference {Reference} on product {ProductHandle} without a payment method; retrying with invoice collection.",
                customerReference, productHandle);
            return await PostSubscriptionAsync(customerReference, productHandle, paymentCollectionMethod: "invoice", cancellationToken);
        }
    }

    private async Task<MaxioSubscription> PostSubscriptionAsync(
        string customerReference,
        string productHandle,
        string? paymentCollectionMethod,
        CancellationToken cancellationToken)
    {
        var body = new CreateSubscriptionBody
        {
            Subscription = new CreateSubscriptionBody.SubscriptionPayload
            {
                CustomerReference = customerReference,
                ProductHandle = productHandle,
                PaymentCollectionMethod = paymentCollectionMethod
            }
        };

        var request = new HttpRequestMessage(HttpMethod.Post, "subscriptions.json")
        {
            Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/json")
        };
        AddAuth(request);

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);

        using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
        var subscription = MapSubscription(ReadObject(document.RootElement, "subscription"));
        _logger.LogInformation(
            "Created Maxio subscription {SubscriptionId} (state {State}) for customer reference {Reference} on product {ProductHandle}.",
            subscription.Id, subscription.State, customerReference, productHandle);
        return subscription;
    }

    private static bool RequiresPaymentMethod(MaxioApiException exception)
    {
        var text = exception.Message + " " + string.Join(" ", exception.Errors.SelectMany(e => e.Value));
        return text.Contains("payment method", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("credit card", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("payment profile", StringComparison.OrdinalIgnoreCase);
    }

    #region Plumbing

    private void EnsureConfigured()
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw new InvalidOperationException(
                "Maxio integration is not configured: 'Maxio:ApiKey' (env MAXIO_API_KEY) is missing.");
        }

        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new InvalidOperationException(
                "Maxio integration is not configured: 'Maxio:ProductFamilyHandle' (env MAXIO_DEFAULT_PRODUCT_FAMILY) is missing.");
        }
    }

    private void AddAuth(HttpRequestMessage request)
    {
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:{BasicAuthPassword}"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    }

    private static JsonElement ReadItems(JsonElement root)
    {
        // The API returns list endpoints as bare arrays; also tolerate resource-keyed or
        // "items"-keyed envelopes seen in the API reference.
        if (root.ValueKind == JsonValueKind.Array)
        {
            return root;
        }

        foreach (var key in new[] { "products", "subscriptions", "customers", "items" })
        {
            if (root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Array)
            {
                return value;
            }
        }

        return EmptyItems.RootElement;
    }

    /// <summary>
    /// Reads a single resource object, tolerating both {"resource": {...}} envelopes and
    /// bare-object (or single-element array) responses.
    /// </summary>
    private static JsonElement ReadObject(JsonElement root, string resourceName)
    {
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty(resourceName, out var nested) && nested.ValueKind == JsonValueKind.Object)
            {
                return nested;
            }

            return root;
        }

        if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0)
        {
            return ReadObject(root[0], resourceName);
        }

        throw new MaxioApiException(System.Net.HttpStatusCode.OK,
            $"Unexpected response shape from Maxio API: expected a '{resourceName}' object.");
    }

    private async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw await BuildExceptionAsync(response, cancellationToken);
        }
    }

    private async Task<MaxioApiException> BuildExceptionAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        Dictionary<string, string[]>? errors = null;
        string message = $"Maxio API request failed with status {(int)response.StatusCode} ({response.ReasonPhrase}).";

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("errors", out var errorsElement))
            {
                errors = new Dictionary<string, string[]>();
                if (errorsElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in errorsElement.EnumerateObject())
                    {
                        errors[property.Name] = property.Value.ValueKind == JsonValueKind.Array
                            ? property.Value.EnumerateArray().Select(e => e.GetString() ?? string.Empty).ToArray()
                            : new[] { property.Value.GetString() ?? string.Empty };
                    }
                }
                else if (errorsElement.ValueKind == JsonValueKind.Array)
                {
                    // Flat error list, e.g. {"errors": ["No payment method was on file ..."]}
                    errors["errors"] = errorsElement.EnumerateArray()
                        .Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() ?? string.Empty : e.GetRawText())
                        .ToArray();
                }

                var detail = string.Join("; ", errors.SelectMany(e => e.Value.Select(v =>
                    string.IsNullOrEmpty(e.Key) || e.Key == "errors" ? v : $"{e.Key}: {v}")));
                if (!string.IsNullOrWhiteSpace(detail))
                {
                    message = $"Maxio API error: {detail}";
                }
            }
        }
        catch (JsonException)
        {
            // Non-JSON error body; keep the generic message.
        }

        _logger.LogWarning("Maxio API error {StatusCode}: {Message} {Body}", (int)response.StatusCode, message, Truncate(body));
        return new MaxioApiException(response.StatusCode, message, errors);
    }

    private static bool IsDuplicateReferenceError(MaxioApiException exception)
    {
        if (exception.StatusCode != HttpStatusCode.UnprocessableEntity &&
            exception.StatusCode != HttpStatusCode.Conflict)
        {
            return false;
        }

        return exception.Errors.TryGetValue("reference", out var messages) &&
               messages.Any(m => m.Contains("taken", StringComparison.OrdinalIgnoreCase) ||
                                 m.Contains("unique", StringComparison.OrdinalIgnoreCase) ||
                                 m.Contains("duplicate", StringComparison.OrdinalIgnoreCase) ||
                                 m.Contains("already", StringComparison.OrdinalIgnoreCase))
               || exception.Errors.ContainsKey("reference");
    }

    private static string Truncate(string value) => value.Length <= 500 ? value : value.Substring(0, 500) + "...";

    #endregion

    #region Mapping

    private static MaxioCustomer MapCustomer(JsonElement element) => new()
    {
        Id = ReadInt64(element, "id"),
        Reference = ReadString(element, "reference"),
        FirstName = ReadString(element, "first_name") ?? string.Empty,
        LastName = ReadString(element, "last_name") ?? string.Empty,
        Email = ReadString(element, "email") ?? string.Empty
    };

    private static MaxioSubscriptionPlan MapPlan(JsonElement element) => new()
    {
        Id = ReadInt64(element, "id"),
        Handle = ReadString(element, "handle"),
        Name = ReadString(element, "name") ?? string.Empty,
        Description = ReadString(element, "description"),
        PriceInCents = ReadInt64(element, "price_in_cents"),
        Interval = ReadInt32(element, "interval") ?? 1,
        IntervalUnit = ReadString(element, "interval_unit"),
        InitialChargeInCents = ReadNullableInt64(element, "initial_charge_in_cents"),
        TrialPriceInCents = ReadNullableInt64(element, "trial_price_in_cents"),
        TrialInterval = ReadNullableInt32(element, "trial_interval"),
        TrialIntervalUnit = ReadString(element, "trial_interval_unit"),
        RequiresCreditCard = ReadBoolean(element, "require_credit_card") ?? false,
        IsTaxable = ReadBoolean(element, "taxable") ?? false
    };

    private static MaxioSubscription MapSubscription(JsonElement element)
    {
        var subscription = new MaxioSubscription
        {
            Id = ReadInt64(element, "id"),
            State = ReadString(element, "state") ?? string.Empty,
            ProductPriceInCents = ReadNullableInt64(element, "product_price_in_cents"),
            CurrentPeriodEndsAt = ReadDate(element, "current_period_ends_at"),
            NextAssessmentAt = ReadDate(element, "next_assessment_at"),
            CreatedAt = ReadDate(element, "created_at"),
            ActivatedAt = ReadDate(element, "activated_at")
        };

        if (element.TryGetProperty("product", out var product) && product.ValueKind == JsonValueKind.Object)
        {
            subscription.ProductHandle = ReadString(product, "handle");
            subscription.ProductName = ReadString(product, "name");
        }

        return subscription;
    }

    private static string? ReadString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind != JsonValueKind.Null
            ? value.GetString()
            : null;

    private static long ReadInt64(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.TryGetInt64(out var result) ? result : 0;

    private static long? ReadNullableInt64(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind != JsonValueKind.Null && value.TryGetInt64(out var result)
            ? result
            : null;

    private static int? ReadInt32(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.TryGetInt32(out var result) ? result : null;

    private static int? ReadNullableInt32(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind != JsonValueKind.Null && value.TryGetInt32(out var result)
            ? result
            : null;

    private static bool? ReadBoolean(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;

    private static DateTime? ReadDate(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String &&
        DateTime.TryParse(value.GetString(), null, System.Globalization.DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;

    #endregion

    #region Request bodies

    private class CreateCustomerBody
    {
        [JsonPropertyName("customer")]
        public CustomerPayload Customer { get; set; } = new();

        public class CustomerPayload
        {
            [JsonPropertyName("reference")]
            public string Reference { get; set; } = string.Empty;

            [JsonPropertyName("first_name")]
            public string FirstName { get; set; } = string.Empty;

            [JsonPropertyName("last_name")]
            public string LastName { get; set; } = string.Empty;

            [JsonPropertyName("email")]
            public string Email { get; set; } = string.Empty;
        }
    }

    private class CreateSubscriptionBody
    {
        [JsonPropertyName("subscription")]
        public SubscriptionPayload Subscription { get; set; } = new();

        public class SubscriptionPayload
        {
            [JsonPropertyName("customer_reference")]
            public string CustomerReference { get; set; } = string.Empty;

            [JsonPropertyName("product_handle")]
            public string ProductHandle { get; set; } = string.Empty;

            [JsonPropertyName("payment_collection_method")]
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            public string? PaymentCollectionMethod { get; set; }
        }
    }

    #endregion
}