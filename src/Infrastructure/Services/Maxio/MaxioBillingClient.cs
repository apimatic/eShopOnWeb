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
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio;

/// <summary>
/// HTTP client for the Maxio Advanced Billing API (the Maxio-hosted successor of Chargify).
///
/// Contract confirmed against the official Maxio developer documentation
/// (developers.maxio.com, Advanced Billing HTTP API):
///  - Auth: HTTP Basic, API key as username, "x" as password.
///  - Plans:    GET  /product_families/handle:{handle}/products.json      → [{ "product": {...} }]
///  - Customer: GET  /customers/lookup.json?reference={reference}          → { "customer": {...} } (404 when absent)
///              POST /customers.json                                       → { "customer": {...} } (422 when reference taken)
///  - Subs:     GET  /customers/{id}/subscriptions.json                    → [ { "subscription": {...} } ]
///              POST /subscriptions.json                                   → { "subscription": {...} } (201)
///              GET  /subscriptions/lookup.json?reference={reference}      → { "subscription": {...} } (404 when absent)
///  - Mutating requests accept a top-level "uniqueness_token" (UUID); a replay is rejected with 409.
/// </summary>
public class MaxioBillingClient : IMaxioBillingClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
       PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly IAppLogger<MaxioBillingClient> _logger;

    public MaxioBillingClient(HttpClient httpClient, IOptions<MaxioOptions> options, IAppLogger<MaxioBillingClient> logger)
    {
        _httpClient = Guard.Against.Null(httpClient);
        _options = options?.Value ?? throw new MaxioNotConfiguredException(nameof(MaxioOptions));
        _logger = Guard.Against.Null(logger);
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var familyHandle = _options.ProductFamilyHandle!;

        var request = new HttpRequestMessage(HttpMethod.Get,
            $"product_families/handle:{Uri.EscapeDataString(familyHandle)}/products.json?per_page=200");
        using var response = await SendAsync(request, cancellationToken);
        var body = await ReadBodyAsync(response, cancellationToken);
        ThrowIfNotSuccess(response, body, "list plans");

        var wrappers = JsonSerializer.Deserialize<List<ProductWrapper>>(body, JsonOptions) ?? new();
        return wrappers
            .Where(w => w.Product is not null && !w.Product.ArchivedAt.HasValue)
            .Select(w => w.Product!)
            .Select(p => new SubscriptionPlan
            {
                Id = p.Id,
                Name = p.Name ?? string.Empty,
                Handle = p.Handle ?? string.Empty,
                Description = p.Description,
                PriceInCents = p.PriceInCents,
                Interval = p.Interval,
                IntervalUnit = p.IntervalUnit ?? string.Empty
            })
            .ToList();
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        Guard.Against.NullOrWhiteSpace(reference, nameof(reference));

        var request = new HttpRequestMessage(HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}");

        using var response = await SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        var body = await ReadBodyAsync(response, cancellationToken);
        ThrowIfNotSuccess(response, body, "look up customer");
        var wrapper = JsonSerializer.Deserialize<CustomerWrapper>(body, JsonOptions);
        return wrapper?.Customer is null ? null : MapCustomer(wrapper.Customer);
    }

    public async Task<MaxioCustomer> EnsureCustomerAsync(string reference, string email, string firstName, string lastName,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        Guard.Against.NullOrWhiteSpace(reference, nameof(reference));

        var existing = await FindCustomerByReferenceAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var payload = new
        {
            customer = new
            {
                reference,
                email,
                first_name = firstName,
                last_name = lastName
            },
            uniqueness_token = Guid.NewGuid().ToString()
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, "customers.json")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json")
        };

        using var response = await SendAsync(request, cancellationToken);
        var body = await ReadBodyAsync(response, cancellationToken);

        if (response.StatusCode == HttpStatusCode.UnprocessableEntity && IsDuplicateReferenceError(body))
        {
            // Another concurrent request created the customer first — read it back.
            var raced = await FindCustomerByReferenceAsync(reference, cancellationToken);
            if (raced is not null)
            {
                return raced;
            }
        }

        ThrowIfNotSuccess(response, body, "create customer");

        var wrapper = JsonSerializer.Deserialize<CustomerWrapper>(body, JsonOptions)
            ?? throw new MaxioUpstreamException((int)response.StatusCode,
                $"Unexpected response from Maxio while creating customer: {body}");

        if (wrapper.Customer is null)
        {
            throw new MaxioUpstreamException((int)response.StatusCode,
                $"Unexpected response from Maxio while creating customer: {body}");
        }

        return MapCustomer(wrapper.Customer);
    }

    public async Task<IReadOnlyList<CustomerSubscription>> GetCustomerSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();

        var request = new HttpRequestMessage(HttpMethod.Get, $"customers/{customerId}/subscriptions.json?per_page=200");
        using var response = await SendAsync(request, cancellationToken);
        var body = await ReadBodyAsync(response, cancellationToken);
        ThrowIfNotSuccess(response, body, "list customer subscriptions");

        var wrappers = JsonSerializer.Deserialize<List<SubscriptionWrapper>>(body, JsonOptions) ?? new();
        return wrappers
            .Where(w => w.Subscription is not null)
            .Select(w => MapSubscription(w.Subscription!))
            .ToList();
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle,
        string subscriptionReference, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));
        Guard.Against.NullOrWhiteSpace(subscriptionReference, nameof(subscriptionReference));

        var payload = new
        {
            subscription = new
            {
                customer_id = customerId,
                product_handle = planHandle,
                reference = subscriptionReference,
                // This integration signs shoppers up without card capture (the catalog's plans do not
                // require a payment method), so bill by invoice/remittance instead of the site default
                // of automatic collection, which would try to charge a nonexistent payment method.
                payment_collection_method = "remittance"
            },
            uniqueness_token = Guid.NewGuid().ToString()
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, "subscriptions.json")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json")
        };

        using var response = await SendAsync(request, cancellationToken);
        var body = await ReadBodyAsync(response, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Conflict ||
            (response.StatusCode == HttpStatusCode.UnprocessableEntity && IsDuplicateReferenceError(body)))
        {
            throw new SubscriptionAlreadyExistsException(subscriptionReference);
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new MaxioUpstreamException((int)response.StatusCode,
                $"Maxio rejected subscription creation (HTTP {(int)response.StatusCode}): {body}");
        }

        var wrapper = JsonSerializer.Deserialize<SubscriptionWrapper>(body, JsonOptions)
            ?? throw new MaxioUpstreamException((int)response.StatusCode,
                $"Unexpected response from Maxio while creating subscription: {body}");

        if (wrapper.Subscription is null)
        {
            throw new MaxioUpstreamException((int)response.StatusCode,
                $"Unexpected response from Maxio while creating subscription: {body}");
        }

        return MapSubscription(wrapper.Subscription);
    }

    public async Task<CustomerSubscription> FindSubscriptionByReferenceAsync(string reference,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        Guard.Against.NullOrWhiteSpace(reference, nameof(reference));

        var request = new HttpRequestMessage(HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}");

        using var response = await SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new SubscriptionNotFoundException(reference);
        }

        var body = await ReadBodyAsync(response, cancellationToken);
        ThrowIfNotSuccess(response, body, "look up subscription");
        var wrapper = JsonSerializer.Deserialize<SubscriptionWrapper>(body, JsonOptions);
        if (wrapper?.Subscription is null)
        {
            throw new SubscriptionNotFoundException(reference);
        }

        return MapSubscription(wrapper.Subscription);
    }

    private void EnsureConfigured()
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw new MaxioNotConfiguredException(nameof(MaxioOptions.ApiKey));
        }

        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new MaxioNotConfiguredException(nameof(MaxioOptions.ProductFamilyHandle));
        }

        // Validates subdomain/base URL resolution eagerly so misconfiguration surfaces clearly.
        _ = _options.ResolveBaseUri();
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var baseUri = _options.ResolveBaseUri();
        request.RequestUri = new Uri(baseUri, request.RequestUri!);

        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.ApiKey}:x"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        _logger.LogInformation("Maxio request {Method} {Uri}", request.Method, request.RequestUri);

        try
        {
            return await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new MaxioUpstreamException(0, $"Could not reach the Maxio API: {ex.Message}");
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioUpstreamException(0, $"Timed out calling the Maxio API: {ex.Message}");
        }
    }

    private static async Task<string> ReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        return await response.Content.ReadAsStringAsync(cancellationToken);
    }

    private static void ThrowIfNotSuccess(HttpResponseMessage response, string body, string operation)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new MaxioUpstreamException((int)response.StatusCode,
                $"Maxio {operation} failed (HTTP {(int)response.StatusCode}): {body}");
        }
    }

    private static bool IsDuplicateReferenceError(string body)
    {
        return body.Contains("must be unique", StringComparison.OrdinalIgnoreCase) ||
               body.Contains("DuplicateSubmissionError", StringComparison.OrdinalIgnoreCase);
    }

    private static MaxioCustomer MapCustomer(MaxioCustomerDto dto) => new()
    {
        Id = dto.Id,
        Reference = dto.Reference ?? string.Empty,
        Email = dto.Email
    };

    private static CustomerSubscription MapSubscription(MaxioSubscriptionDto dto) => new()
    {
        Id = dto.Id,
        State = dto.State ?? string.Empty,
        Reference = dto.Reference,
        CustomerId = dto.Customer?.Id ?? 0,
        PlanId = dto.Product?.Id,
        PlanHandle = dto.Product?.Handle,
        PlanName = dto.Product?.Name,
        PriceInCents = dto.ProductPriceInCents ?? dto.Product?.PriceInCents,
        Currency = dto.Currency,
        NextBillingDate = dto.NextAssessmentAt,
        CurrentPeriodStart = dto.CurrentPeriodStartedAt,
        CurrentPeriodEnd = dto.CurrentPeriodEndsAt,
        CreatedAt = dto.CreatedAt,
        ActivatedAt = dto.ActivatedAt,
        PaymentCollectionMethod = dto.PaymentCollectionMethod
    };

    #region Maxio JSON DTOs

    private class ProductWrapper
    {
        [JsonPropertyName("product")]
        public MaxioProductDto? Product { get; set; }
    }

    private class CustomerWrapper
    {
        [JsonPropertyName("customer")]
        public MaxioCustomerDto? Customer { get; set; }
    }

    private class SubscriptionWrapper
    {
        [JsonPropertyName("subscription")]
        public MaxioSubscriptionDto? Subscription { get; set; }
    }

    private class MaxioProductDto
    {
        public long Id { get; set; }
        public string? Name { get; set; }
        public string? Handle { get; set; }
        public string? Description { get; set; }
        public int PriceInCents { get; set; }
        public int Interval { get; set; }
        public string? IntervalUnit { get; set; }
        public DateTimeOffset? ArchivedAt { get; set; }
    }

    private class MaxioCustomerDto
    {
        public long Id { get; set; }
        public string? Reference { get; set; }
        public string? Email { get; set; }
    }

    private class MaxioSubscriptionDto
    {
        public long Id { get; set; }
        public string? State { get; set; }
        public string? Reference { get; set; }
        public string? Currency { get; set; }
        public int? ProductPriceInCents { get; set; }
        public string? PaymentCollectionMethod { get; set; }
        public DateTimeOffset? NextAssessmentAt { get; set; }
        public DateTimeOffset? CurrentPeriodStartedAt { get; set; }
        public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
        public DateTimeOffset? CreatedAt { get; set; }
        public DateTimeOffset? ActivatedAt { get; set; }

        public MaxioProductRefDto? Product { get; set; }
        public MaxioCustomerRefDto? Customer { get; set; }
    }

    private class MaxioProductRefDto
    {
        public long Id { get; set; }
        public string? Name { get; set; }
        public string? Handle { get; set; }
        public int? PriceInCents { get; set; }
    }

    private class MaxioCustomerRefDto
    {
        public long Id { get; set; }
    }

    #endregion
}