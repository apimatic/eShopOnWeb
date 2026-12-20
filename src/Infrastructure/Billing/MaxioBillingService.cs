using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Maxio Advanced Billing implementation of the subscription gateway.
///
/// Every route, parameter, request field and response field below is taken from
/// maxio-spec/maxio/openapi.yaml (and its components/ schemas). Numeric ids are
/// never hard-coded: catalog entities and customers are resolved by handle or
/// by the reference value we store on the Maxio customer/subscription.
/// </summary>
public sealed class MaxioBillingService : ISubscriptionBillingService
{
    // Server templates and default environment from x-server-configuration in the spec.
    private const string DefaultEnvironment = "US";
    private const string UsServerTemplate = "https://{site}.chargify.com";
    private const string EuServerTemplate = "https://{site}.ebilling.maxio.com";

    // Collection method is an application policy, not a credential. These plans have no
    // payment method requirement, so remittance keeps signup free of card capture/3-DS.
    private const string CollectionMethod = "remittance";

    private const int PageSize = 200; // spec maximum for per_page

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioBillingService> _logger;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _subscribeGates = new();

    public MaxioBillingService(
        HttpClient httpClient,
        IOptions<MaxioSettings> settings,
        IConfiguration configuration,
        ILogger<MaxioBillingService> logger)
    {
        _httpClient = httpClient;
        _settings = settings.Value;
        _logger = logger;

        if (string.IsNullOrWhiteSpace(_settings.ApiKey))
        {
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it via the MAXIO_API_KEY environment variable and .NET user-secrets.");
        }

        if (string.IsNullOrWhiteSpace(_settings.ProductFamilyHandle))
        {
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is not configured. Set it via the MAXIO_DEFAULT_PRODUCT_FAMILY environment variable and .NET user-secrets.");
        }

        var baseUrl = ResolveBaseUrl(configuration["MAXIO_ENVIRONMENT"]);
        if (string.IsNullOrWhiteSpace(_settings.Subdomain) && string.IsNullOrWhiteSpace(_settings.BaseUrl))
        {
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it via the MAXIO_SITE_SUBDOMAIN environment variable and .NET user-secrets.");
        }

        _httpClient.BaseAddress = new Uri(baseUrl);
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        // Spec security scheme BasicAuth: username is the API key, password is literally "x".
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_settings.ApiKey}:x"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var families = await GetAsync<List<ProductFamilyEnvelope>>("product_families.json", cancellationToken)
            ?? throw new BillingProviderException(500, "Maxio did not return a product family list.");

        var family = families.FirstOrDefault(f =>
            string.Equals(f.ProductFamily?.Handle, _settings.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase));

        if (family?.ProductFamily is null)
        {
            throw new BillingProviderException(
                500,
                $"Configured Maxio product family '{_settings.ProductFamilyHandle}' was not found on this site.");
        }

        var plans = new List<SubscriptionPlan>();
        for (var page = 1; ; page++)
        {
            var products = await GetAsync<List<ProductEnvelope>>(
                $"products.json?page={page}&per_page={PageSize}", cancellationToken);
            if (products is null || products.Count == 0)
            {
                break;
            }

            plans.AddRange(products
                .Where(p => p.Product is not null && p.Product.ArchivedAt is null)
                .Where(p => string.Equals(
                    p.Product!.ProductFamily?.Handle, family.ProductFamily.Handle, StringComparison.OrdinalIgnoreCase))
                .Select(p => new SubscriptionPlan(
                    p.Product!.Handle ?? string.Empty,
                    p.Product.Name ?? string.Empty,
                    p.Product.Description,
                    p.Product.PriceInCents,
                    p.Product.Interval,
                    p.Product.IntervalUnit ?? string.Empty,
                    p.Product.PricePointName))
                .Where(p => !string.IsNullOrWhiteSpace(p.Handle)));

            if (products.Count < PageSize)
            {
                break;
            }
        }

        _logger.LogInformation("Loaded {PlanCount} subscription plans from Maxio family {FamilyHandle}.",
            plans.Count, _settings.ProductFamilyHandle);
        return plans;
    }

    public async Task<SubscriptionDetails> SubscribeAsync(
        SubscriptionSubscriber subscriber,
        string planHandle,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(subscriber.UserId) || string.IsNullOrWhiteSpace(subscriber.Email))
        {
            throw new ArgumentException("A subscriber with a user id and email is required.", nameof(subscriber));
        }

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new ArgumentException("A plan handle is required.", nameof(planHandle));
        }

        // Only plans in the configured family can be subscribed to. This also resolves
        // handles (never numeric ids) to a plan the site actually publishes.
        var plans = await GetPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
            ?? throw new BillingProviderException(404, $"Subscription plan '{planHandle}' is not available.");

        var subscriptionReference = SubscriptionReference(subscriber.UserId, plan.Handle);
        var gate = _subscribeGates.GetOrAdd(subscriptionReference, _ => new SemaphoreSlim(1, 1));

        await gate.WaitAsync(cancellationToken);
        try
        {
            // Idempotency: a double-click (or retry) finds the existing subscription
            // instead of enrolling the shopper twice.
            var existing = await GetAsync<SubscriptionEnvelope>(
                $"subscriptions/lookup.json?reference={Uri.EscapeDataString(subscriptionReference)}",
                cancellationToken);
            if (existing?.Subscription is not null)
            {
                _logger.LogInformation("Subscription {SubscriptionId} already exists for reference {Reference}; returning it.",
                    existing.Subscription.Id, subscriptionReference);
                return Map(existing.Subscription);
            }

            var customer = await EnsureCustomerAsync(subscriber, cancellationToken);

            var payload = new
            {
                subscription = new
                {
                    product_handle = plan.Handle,
                    customer_id = customer.Id,
                    reference = subscriptionReference,
                    payment_collection_method = CollectionMethod
                }
            };

            var created = await PostAsync<SubscriptionEnvelope>("subscriptions.json", payload, cancellationToken);
            if (created.Subscription is null)
            {
                throw new BillingProviderException(502, "Maxio created a subscription but returned no subscription details.");
            }

            _logger.LogInformation("Created Maxio subscription {SubscriptionId} for plan {PlanHandle}.",
                created.Subscription.Id, plan.Handle);
            return Map(created.Subscription);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> GetSubscriptionsForSubscriberAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new ArgumentException("A user id is required.", nameof(userId));
        }

        // Reads never create provider entities. If the shopper has never subscribed,
        // they simply have no subscriptions.
        var customer = await FindCustomerAsync(userId, cancellationToken);
        if (customer?.Id is null)
        {
            return Array.Empty<SubscriptionDetails>();
        }

        var subscriptions = await GetAsync<List<SubscriptionEnvelope>>(
            $"customers/{customer.Id}/subscriptions.json", cancellationToken);
        return subscriptions is null
            ? Array.Empty<SubscriptionDetails>()
            : subscriptions
                .Where(s => s.Subscription is not null)
                .Select(s => Map(s.Subscription!))
                .ToArray();
    }

    private async Task<CustomerPayload> EnsureCustomerAsync(
        SubscriptionSubscriber subscriber,
        CancellationToken cancellationToken)
    {
        var reference = CustomerReference(subscriber.UserId);
        var existing = await FindCustomerAsync(subscriber.UserId, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var payload = new
        {
            customer = new
            {
                first_name = subscriber.FirstName,
                last_name = subscriber.LastName,
                email = subscriber.Email,
                reference
            }
        };

        try
        {
            var created = await PostAsync<CustomerEnvelope>("customers.json", payload, cancellationToken);
            if (created.Customer?.Id is null)
            {
                throw new BillingProviderException(502, "Maxio created a customer but returned no customer details.");
            }

            _logger.LogInformation("Created Maxio customer {CustomerId} for eShopOnWeb user {UserId}.",
                created.Customer.Id, subscriber.UserId);
            return created.Customer;
        }
        catch (BillingProviderException ex) when (ex.StatusCode is 409 or 422)
        {
            // Another request created the customer between our lookup and create.
            // The spec guarantees customer references are unique, so re-read it.
            var raced = await FindCustomerAsync(subscriber.UserId, cancellationToken)
                ?? throw new BillingProviderException(409,
                    "A Maxio customer with this reference already exists but could not be read.", ex.Errors, ex);
            return raced;
        }
    }

    private async Task<CustomerPayload?> FindCustomerAsync(string userId, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(userId);
        var customer = await GetAsync<CustomerEnvelope>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return customer?.Customer;
    }

    private string ResolveBaseUrl(string? environment)
    {
        if (!string.IsNullOrWhiteSpace(_settings.BaseUrl))
        {
            return EnsureTrailingSlash(_settings.BaseUrl);
        }

        var template = (environment ?? DefaultEnvironment).Trim().ToUpperInvariant() switch
        {
            "EU" => EuServerTemplate,
            _ => UsServerTemplate
        };

        return EnsureTrailingSlash(template.Replace("{site}", _settings.Subdomain.Trim()));
    }

    private static string EnsureTrailingSlash(string value) =>
        value.EndsWith('/') ? value : value + "/";

    private static string CustomerReference(string userId) => $"eshopweb:user:{userId}";

    private static string SubscriptionReference(string userId, string planHandle) =>
        $"eshopweb:user:{userId}:{planHandle}";

    private async Task<T?> GetAsync<T>(string relativeUri, CancellationToken cancellationToken) where T : class
    {
        using var response = await SendAsync(() => _httpClient.GetAsync(relativeUri, cancellationToken), relativeUri);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, relativeUri, cancellationToken);
        return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken);
    }

    private async Task<T> PostAsync<T>(string relativeUri, object payload, CancellationToken cancellationToken) where T : class
    {
        using var response = await SendAsync(
            () => _httpClient.PostAsJsonAsync(relativeUri, payload, JsonOptions, cancellationToken), relativeUri);
        await EnsureSuccessAsync(response, relativeUri, cancellationToken);
        return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
            ?? throw new BillingProviderException(502, $"Maxio returned an empty response for {relativeUri}.");
    }

    private static async Task<HttpResponseMessage> SendAsync(
        Func<Task<HttpResponseMessage>> send,
        string relativeUri)
    {
        try
        {
            return await send();
        }
        catch (HttpRequestException ex)
        {
            throw new BillingProviderException(502, $"Unable to reach the billing provider for {relativeUri}.", innerException: ex);
        }
        catch (TaskCanceledException ex) when (!ex.CancellationToken.IsCancellationRequested)
        {
            throw new BillingProviderException(504, $"The billing provider timed out for {relativeUri}.", innerException: ex);
        }
    }

    private static async Task EnsureSuccessAsync(
        HttpResponseMessage response,
        string relativeUri,
        CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var errors = ParseErrors(body);
        var statusCode = (int)response.StatusCode;
        var detail = errors.Count > 0 ? string.Join("; ", errors) : response.ReasonPhrase ?? "Unknown error";
        throw new BillingProviderException(
            statusCode >= 500 ? 502 : statusCode,
            $"Maxio request '{relativeUri}' failed with {(int)response.StatusCode}: {detail}",
            errors);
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
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Array.Empty<string>();
            }

            if (!root.TryGetProperty("errors", out var errors))
            {
                if (root.TryGetProperty("error", out var singleError) && singleError.ValueKind == JsonValueKind.String)
                {
                    return new[] { singleError.GetString() ?? string.Empty };
                }

                return Array.Empty<string>();
            }

            var messages = new List<string>();
            if (errors.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in errors.EnumerateArray())
                {
                    messages.Add(item.ValueKind == JsonValueKind.String
                        ? item.GetString() ?? string.Empty
                        : item.GetRawText());
                }
            }
            else if (errors.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in errors.EnumerateObject())
                {
                    var value = property.Value.ValueKind == JsonValueKind.String
                        ? property.Value.GetString() ?? string.Empty
                        : property.Value.GetRawText();
                    messages.Add($"{property.Name}: {value}");
                }
            }

            return messages.Where(m => !string.IsNullOrWhiteSpace(m)).ToArray();
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private static SubscriptionDetails Map(SubscriptionPayload subscription) => new(
        subscription.Id,
        subscription.State ?? string.Empty,
        subscription.Reference,
        subscription.Product?.Handle,
        subscription.Product?.Name,
        subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
        subscription.Product?.Interval,
        subscription.Product?.IntervalUnit,
        subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
        subscription.CurrentPeriodEndsAt,
        subscription.Customer?.Id,
        subscription.Customer?.Reference,
        subscription.ActivatedAt);

    // Wire types below mirror the referenced component schemas in the Maxio spec.
    // Only fields actually consumed by the app are modelled; Maxio ignores extra
    // response fields and these types never add fields to outgoing requests.

    private sealed class ProductFamilyEnvelope
    {
        [JsonPropertyName("product_family")]
        public ProductFamilyPayload? ProductFamily { get; set; }
    }

    private sealed class ProductFamilyPayload
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("handle")]
        public string? Handle { get; set; }
    }

    private sealed class ProductEnvelope
    {
        [JsonPropertyName("product")]
        public ProductPayload? Product { get; set; }
    }

    private sealed class ProductPayload
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("handle")]
        public string? Handle { get; set; }

        [JsonPropertyName("description")]
        public string? Description { get; set; }

        [JsonPropertyName("price_in_cents")]
        public long PriceInCents { get; set; }

        [JsonPropertyName("interval")]
        public int Interval { get; set; }

        [JsonPropertyName("interval_unit")]
        public string? IntervalUnit { get; set; }

        [JsonPropertyName("product_price_point_name")]
        public string? PricePointName { get; set; }

        [JsonPropertyName("archived_at")]
        public DateTimeOffset? ArchivedAt { get; set; }

        [JsonPropertyName("product_family")]
        public ProductFamilyPayload? ProductFamily { get; set; }
    }

    private sealed class CustomerEnvelope
    {
        [JsonPropertyName("customer")]
        public CustomerPayload? Customer { get; set; }
    }

    private sealed class CustomerPayload
    {
        [JsonPropertyName("id")]
        public long? Id { get; set; }

        [JsonPropertyName("email")]
        public string? Email { get; set; }

        [JsonPropertyName("reference")]
        public string? Reference { get; set; }

        [JsonPropertyName("first_name")]
        public string? FirstName { get; set; }

        [JsonPropertyName("last_name")]
        public string? LastName { get; set; }
    }

    private sealed class SubscriptionEnvelope
    {
        [JsonPropertyName("subscription")]
        public SubscriptionPayload? Subscription { get; set; }
    }

    private sealed class SubscriptionPayload
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("state")]
        public string? State { get; set; }

        [JsonPropertyName("reference")]
        public string? Reference { get; set; }

        [JsonPropertyName("product_price_in_cents")]
        public long? ProductPriceInCents { get; set; }

        [JsonPropertyName("next_assessment_at")]
        public DateTimeOffset? NextAssessmentAt { get; set; }

        [JsonPropertyName("current_period_ends_at")]
        public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

        [JsonPropertyName("activated_at")]
        public DateTimeOffset? ActivatedAt { get; set; }

        [JsonPropertyName("customer")]
        public CustomerPayload? Customer { get; set; }

        [JsonPropertyName("product")]
        public ProductPayload? Product { get; set; }
    }
}
