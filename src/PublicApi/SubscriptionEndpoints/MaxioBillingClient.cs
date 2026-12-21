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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Operations used by the subscription capability. Every path, parameter, payload member and
/// response member below is taken from maxio-spec/maxio/openapi.yaml; no other Maxio endpoint
/// or field is used.
/// </summary>
public interface IMaxioBillingClient
{
    /// <summary>GET /product_families/{product_family_id}/products.json</summary>
    Task<IReadOnlyList<MaxioCatalogProduct>> ListFamilyProductsAsync(string familyHandle, CancellationToken cancellationToken = default);

    /// <summary>GET /customers/lookup.json</summary>
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>POST /customers.json</summary>
    Task<MaxioCustomer> CreateCustomerAsync(string firstName, string lastName, string email, string reference, CancellationToken cancellationToken = default);

    /// <summary>GET /subscriptions/lookup.json</summary>
    Task<MaxioBillingSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>POST /subscriptions.json</summary>
    Task<MaxioBillingSubscription> CreateSubscriptionAsync(int customerId, string productHandle, string reference, CancellationToken cancellationToken = default);

    /// <summary>GET /customers/{customer_id}/subscriptions.json</summary>
    Task<IReadOnlyList<MaxioBillingSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Resolves the API base address. Maxio:BaseUrl wins when configured; otherwise the server
/// templates published in the spec are used (US production: https://{site}.chargify.com,
/// EU production: https://{site}.ebilling.maxio.com).
/// </summary>
internal static class MaxioBaseAddress
{
    public static string Resolve(MaxioOptions options)
    {
        var raw = string.IsNullOrWhiteSpace(options.BaseUrl)
            ? DeriveFromSubdomain(options)
            : options.BaseUrl!;

        // A trailing slash keeps relative spec paths (e.g. customers.json) under any
        // path component present in an explicit override.
        return raw.EndsWith('/') ? raw : raw + "/";
    }

    private static string DeriveFromSubdomain(MaxioOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.Subdomain))
        {
            throw new InvalidOperationException("Maxio:Subdomain must be configured when Maxio:BaseUrl is not set.");
        }

        var site = Uri.EscapeDataString(options.Subdomain.Trim());
        return string.Equals(options.Environment, "EU", StringComparison.OrdinalIgnoreCase)
            ? $"https://{site}.ebilling.maxio.com/"
            : $"https://{site}.chargify.com/";
    }
}

/// <summary>HTTP client for Maxio Advanced Billing using the spec's HTTP Basic scheme.</summary>
public sealed class MaxioBillingClient : IMaxioBillingClient
{
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();
    private const int MaxAttempts = 3;

    private readonly HttpClient _httpClient;
    private readonly ILogger<MaxioBillingClient> _logger;

    public MaxioBillingClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioBillingClient> logger)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        var settings = options?.Value ?? throw new ArgumentNullException(nameof(options));
        if (_httpClient.BaseAddress is null)
        {
            _httpClient.BaseAddress = new Uri(MaxioBaseAddress.Resolve(settings), UriKind.Absolute);
        }

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            throw new InvalidOperationException("Maxio:ApiKey must be configured.");
        }

        // Spec security scheme: HTTP Basic, username = API key, password = "x".
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{settings.ApiKey}:x")));
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _httpClient.Timeout = TimeSpan.FromSeconds(30);
    }

    public async Task<IReadOnlyList<MaxioCatalogProduct>> ListFamilyProductsAsync(string familyHandle, CancellationToken cancellationToken = default)
    {
        var handle = Uri.EscapeDataString(familyHandle);
        var json = await SendAsync(HttpMethod.Get,
            $"product_families/handle:{handle}/products.json?per_page=200",
            payload: null,
            allowNotFound: false,
            retryGet: true,
            cancellationToken) ?? "[]";

        var envelopes = JsonSerializer.Deserialize<List<ProductEnvelope>>(json, JsonOptions) ?? new List<ProductEnvelope>();
        return envelopes.Where(e => e.Product?.Handle is not null)
            .Select(e => e.Product!.ToModel())
            .ToList();
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var json = await SendAsync(HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            payload: null,
            allowNotFound: true,
            retryGet: true,
            cancellationToken);

        return json is null ? null : JsonSerializer.Deserialize<CustomerEnvelope>(json, JsonOptions)?.Customer?.ToModel();
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(string firstName, string lastName, string email, string reference, CancellationToken cancellationToken = default)
    {
        var payload = new Dictionary<string, object>
        {
            ["customer"] = new Dictionary<string, object>
            {
                ["first_name"] = firstName,
                ["last_name"] = lastName,
                ["email"] = email,
                ["reference"] = reference
            }
        };

        var json = await SendAsync(HttpMethod.Post, "customers.json", payload, false, false, cancellationToken);
        return JsonSerializer.Deserialize<CustomerEnvelope>(json!, JsonOptions)?.Customer?.ToModel()
            ?? throw new MaxioApiException(HttpStatusCode.BadGateway, new[] { "Maxio returned a customer response without a customer." }, "customers.json");
    }

    public async Task<MaxioBillingSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var json = await SendAsync(HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}",
            payload: null,
            allowNotFound: true,
            retryGet: true,
            cancellationToken);

        return json is null ? null : JsonSerializer.Deserialize<SubscriptionEnvelope>(json, JsonOptions)?.Subscription?.ToModel();
    }

    public async Task<MaxioBillingSubscription> CreateSubscriptionAsync(int customerId, string productHandle, string reference, CancellationToken cancellationToken = default)
    {
        var payload = new Dictionary<string, object>
        {
            ["subscription"] = new Dictionary<string, object>
            {
                ["product_handle"] = productHandle,
                ["customer_id"] = customerId,
                ["reference"] = reference,
                // The seeded plans do not require a payment method. Remittance collection
                // keeps signup free of card capture / 3-DS while remaining a valid enum value.
                ["payment_collection_method"] = "remittance",
                ["receives_invoice_emails"] = "false"
            }
        };

        var json = await SendAsync(HttpMethod.Post, "subscriptions.json", payload, false, false, cancellationToken);
        return JsonSerializer.Deserialize<SubscriptionEnvelope>(json!, JsonOptions)?.Subscription?.ToModel()
            ?? throw new MaxioApiException(HttpStatusCode.BadGateway, new[] { "Maxio returned a subscription response without a subscription." }, "subscriptions.json");
    }

    public async Task<IReadOnlyList<MaxioBillingSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default)
    {
        var json = await SendAsync(HttpMethod.Get,
            $"customers/{Uri.EscapeDataString(customerId.ToString(System.Globalization.CultureInfo.InvariantCulture))}/subscriptions.json",
            payload: null,
            allowNotFound: true,
            retryGet: true,
            cancellationToken) ?? "[]";

        var envelopes = JsonSerializer.Deserialize<List<SubscriptionEnvelope>>(json, JsonOptions) ?? new List<SubscriptionEnvelope>();
        return envelopes.Where(e => e.Subscription is not null).Select(e => e.Subscription!.ToModel()).ToList();
    }

    private async Task<string?> SendAsync(
        HttpMethod method,
        string path,
        object? payload,
        bool allowNotFound,
        bool retryGet,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            using var request = new HttpRequestMessage(method, path);
            if (payload is not null)
            {
                request.Content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json");
            }

            using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }

            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            _logger.LogWarning("Maxio request {Path} failed with status {StatusCode}.", path, (int)response.StatusCode);

            if (retryGet && attempt < MaxAttempts && IsTransient(response.StatusCode))
            {
                await DelayForRetryAsync(response, attempt, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var errorBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            throw new MaxioApiException(response.StatusCode, ParseErrors(errorBody), path);
        }

        throw new MaxioApiException(HttpStatusCode.ServiceUnavailable, new[] { "Maxio request did not complete." }, path);
    }

    private static bool IsTransient(HttpStatusCode status) =>
        status == HttpStatusCode.TooManyRequests || (int)status >= 500;

    private static async Task DelayForRetryAsync(HttpResponseMessage response, int attempt, CancellationToken cancellationToken)
    {
        var delay = TimeSpan.FromMilliseconds(200 * Math.Pow(2, attempt - 1));
        if (response.Headers.RetryAfter?.Delta is { } delta && delta > delay)
        {
            delay = delta;
        }

        if (delay > TimeSpan.FromSeconds(30))
        {
            delay = TimeSpan.FromSeconds(30);
        }

        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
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
                document.RootElement.TryGetProperty("errors", out var errors))
            {
                if (errors.ValueKind == JsonValueKind.Array)
                {
                    return errors.EnumerateArray().Select(e => e.ToString())
                        .Where(m => !string.IsNullOrWhiteSpace(m)).Take(10).ToArray();
                }

                if (errors.ValueKind == JsonValueKind.Object)
                {
                    return errors.EnumerateObject()
                        .Select(p => $"{p.Name}: {p.Value}")
                        .Take(10).ToArray();
                }

                if (errors.ValueKind == JsonValueKind.String)
                {
                    return new[] { errors.GetString() ?? string.Empty };
                }
            }
        }
        catch (JsonException)
        {
            // Non-JSON error pages are reported verbatim (truncated).
        }

        return new[] { body.Length > 500 ? body[..500] : body };
    }

    private static JsonSerializerOptions CreateJsonOptions() => new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        PropertyNameCaseInsensitive = true
    };

    // Wire types mirror only the fields consumed from the spec's schemas.
    internal sealed class ProductEnvelope
    {
        [JsonPropertyName("product")] public ProductWire? Product { get; set; }
    }

    internal sealed class ProductWire
    {
        [JsonPropertyName("id")] public int Id { get; set; }
        [JsonPropertyName("handle")] public string? Handle { get; set; }
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("description")] public string? Description { get; set; }
        [JsonPropertyName("price_in_cents")] public int PriceInCents { get; set; }
        [JsonPropertyName("interval")] public int Interval { get; set; }
        [JsonPropertyName("interval_unit")] public string? IntervalUnit { get; set; }
        [JsonPropertyName("initial_charge_in_cents")] public int? InitialChargeInCents { get; set; }
        [JsonPropertyName("trial_interval")] public int? TrialInterval { get; set; }
        [JsonPropertyName("trial_interval_unit")] public string? TrialIntervalUnit { get; set; }
        [JsonPropertyName("require_credit_card")] public bool RequiresPaymentMethod { get; set; }
        [JsonPropertyName("archived_at")] public DateTimeOffset? ArchivedAt { get; set; }
        [JsonPropertyName("product_family")] public FamilyWire? ProductFamily { get; set; }

        public MaxioCatalogProduct ToModel() => new(
            Id, Handle ?? string.Empty, Name, Description, PriceInCents, Interval,
            IntervalUnit ?? string.Empty, InitialChargeInCents, TrialInterval, TrialIntervalUnit,
            RequiresPaymentMethod, ProductFamily?.Handle, ArchivedAt);
    }

    internal sealed class FamilyWire
    {
        [JsonPropertyName("id")] public int Id { get; set; }
        [JsonPropertyName("handle")] public string? Handle { get; set; }
        [JsonPropertyName("name")] public string? Name { get; set; }
    }

    internal sealed class CustomerEnvelope
    {
        [JsonPropertyName("customer")] public CustomerWire? Customer { get; set; }
    }

    internal sealed class CustomerWire
    {
        [JsonPropertyName("id")] public int Id { get; set; }
        [JsonPropertyName("email")] public string? Email { get; set; }
        [JsonPropertyName("first_name")] public string? FirstName { get; set; }
        [JsonPropertyName("last_name")] public string? LastName { get; set; }
        [JsonPropertyName("reference")] public string? Reference { get; set; }

        public MaxioCustomer ToModel() => new(Id, Email ?? string.Empty, Reference ?? string.Empty);
    }

    internal sealed class SubscriptionEnvelope
    {
        [JsonPropertyName("subscription")] public SubscriptionWire? Subscription { get; set; }
    }

    internal sealed class SubscriptionWire
    {
        [JsonPropertyName("id")] public int Id { get; set; }
        [JsonPropertyName("state")] public string? State { get; set; }
        [JsonPropertyName("reference")] public string? Reference { get; set; }
        [JsonPropertyName("product_price_in_cents")] public int PriceInCents { get; set; }
        [JsonPropertyName("next_assessment_at")] public DateTimeOffset? NextAssessmentAt { get; set; }
        [JsonPropertyName("current_period_ends_at")] public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
        [JsonPropertyName("activated_at")] public DateTimeOffset? ActivatedAt { get; set; }
        [JsonPropertyName("expires_at")] public DateTimeOffset? ExpiresAt { get; set; }
        [JsonPropertyName("created_at")] public DateTimeOffset? CreatedAt { get; set; }
        [JsonPropertyName("product")] public ProductWire? Product { get; set; }
        [JsonPropertyName("customer")] public CustomerWire? Customer { get; set; }

        public MaxioBillingSubscription ToModel() => new(
            Id, State ?? string.Empty, Reference, PriceInCents, NextAssessmentAt, CurrentPeriodEndsAt,
            ActivatedAt, ExpiresAt, CreatedAt, Product?.Handle, Product?.Name,
            Product?.Interval is null ? null : Product.Interval, Product?.IntervalUnit, Customer?.Id);
    }
}
