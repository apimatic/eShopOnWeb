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

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public sealed class MaxioApiClient : IMaxioApiClient
{
    private const int PageSize = 200;
    private const int MaxPages = 1000;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly IOptions<MaxioOptions> _options;
    private readonly ILogger<MaxioApiClient> _logger;

    public MaxioApiClient(
        HttpClient httpClient,
        IOptions<MaxioOptions> options,
        ILogger<MaxioApiClient> logger)
    {
        _httpClient = httpClient;
        _options = options;
        _logger = logger;
    }

    public async Task<IReadOnlyList<MaxioProductFamily>> GetProductFamiliesAsync(CancellationToken cancellationToken = default)
    {
        var families = new List<MaxioProductFamily>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await SendAsync<List<ProductFamilyEnvelope>>(
                HttpMethod.Get,
                $"product_families.json?page={page}&per_page={PageSize}",
                null,
                allowNotFound: false,
                cancellationToken).ConfigureAwait(false);

            if (batch is null || batch.Count == 0)
            {
                break;
            }

            foreach (var item in batch)
            {
                if (item.ProductFamily is not { } family)
                {
                    continue;
                }

                families.Add(new MaxioProductFamily(
                    family.Id,
                    family.Name ?? string.Empty,
                    family.Handle ?? string.Empty,
                    family.ArchivedAt));
            }

            if (batch.Count < PageSize)
            {
                break;
            }
        }

        return families;
    }

    public async Task<IReadOnlyList<MaxioProduct>> GetProductsAsync(long productFamilyId, CancellationToken cancellationToken = default)
    {
        var products = new List<MaxioProduct>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await SendAsync<List<ProductEnvelope>>(
                HttpMethod.Get,
                $"product_families/{productFamilyId}/products.json?page={page}&per_page={PageSize}",
                null,
                allowNotFound: false,
                cancellationToken).ConfigureAwait(false);

            if (batch is null || batch.Count == 0)
            {
                break;
            }

            foreach (var item in batch)
            {
                if (item.Product is { } product)
                {
                    products.Add(ToProduct(product));
                }
            }

            if (batch.Count < PageSize)
            {
                break;
            }
        }

        return products;
    }

    public async Task<MaxioCustomer?> LookupCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        var envelope = await SendAsync<CustomerEnvelope>(
            HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            null,
            allowNotFound: true,
            cancellationToken).ConfigureAwait(false);

        return envelope?.Customer is { } customer ? ToCustomer(customer) : null;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerCreateRequest request, CancellationToken cancellationToken = default)
    {
        var body = new CreateCustomerRequest
        {
            Customer = new CreateCustomerBody
            {
                FirstName = request.FirstName,
                LastName = request.LastName,
                Email = request.Email,
                Reference = request.Reference
            }
        };

        var envelope = await SendAsync<CustomerEnvelope>(
            HttpMethod.Post,
            "customers.json",
            body,
            allowNotFound: false,
            cancellationToken).ConfigureAwait(false);

        if (envelope?.Customer is not { } customer)
        {
            throw new MaxioApiException("Maxio API returned an empty customer response.");
        }

        return ToCustomer(customer);
    }

    public async Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var subscriptions = new List<MaxioSubscription>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await SendAsync<List<SubscriptionEnvelope>>(
                HttpMethod.Get,
                $"customers/{customerId}/subscriptions.json?page={page}&per_page={PageSize}",
                null,
                allowNotFound: false,
                cancellationToken).ConfigureAwait(false);

            if (batch is null || batch.Count == 0)
            {
                break;
            }

            foreach (var item in batch)
            {
                if (item.Subscription is { } subscription)
                {
                    subscriptions.Add(ToSubscription(subscription));
                }
            }

            if (batch.Count < PageSize)
            {
                break;
            }
        }

        return subscriptions;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionCreateRequest request, CancellationToken cancellationToken = default)
    {
        var body = new CreateSubscriptionRequest
        {
            Subscription = new CreateSubscriptionBody
            {
                ProductHandle = request.ProductHandle,
                CustomerId = request.CustomerId,
                PaymentCollectionMethod = request.PaymentCollectionMethod
            }
        };

        var envelope = await SendAsync<SubscriptionEnvelope>(
            HttpMethod.Post,
            "subscriptions.json",
            body,
            allowNotFound: false,
            cancellationToken).ConfigureAwait(false);

        if (envelope?.Subscription is not { } subscription)
        {
            throw new MaxioApiException("Maxio API returned an empty subscription response.");
        }

        return ToSubscription(subscription);
    }

    private async Task<T?> SendAsync<T>(
        HttpMethod method,
        string pathAndQuery,
        object? body,
        bool allowNotFound,
        CancellationToken cancellationToken)
    {
        using var request = BuildRequest(method, pathAndQuery, body);

        HttpResponseMessage response;
        try
        {
            response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioApiException("The request to Maxio timed out.");
        }
        catch (HttpRequestException ex)
        {
            throw new MaxioApiException("Unable to reach Maxio.", innerException: ex);
        }

        using (response)
        {
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
            {
                return default;
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var message = ExtractErrorMessage(content)
                    ?? $"Maxio API returned {(int)response.StatusCode} ({response.ReasonPhrase}).";

                _logger.LogWarning(
                    "Maxio API request {Method} {Path} failed with status {StatusCode}: {Message}",
                    method.Method,
                    GetPathForLog(pathAndQuery),
                    (int)response.StatusCode,
                    message);

                throw new MaxioApiException(message, (int)response.StatusCode);
            }

            if (string.IsNullOrWhiteSpace(content))
            {
                return default;
            }

            try
            {
                return JsonSerializer.Deserialize<T>(content, JsonOptions);
            }
            catch (JsonException ex)
            {
                throw new MaxioApiException("Maxio API returned an unreadable response.", innerException: ex);
            }
        }
    }

    private HttpRequestMessage BuildRequest(HttpMethod method, string pathAndQuery, object? body)
    {
        var options = _options.Value;
        var baseUrl = options.GetApiBaseUrl();
        var apiKey = options.GetApiKey();

        var requestUri = new Uri(baseUrl.TrimEnd('/') + "/" + pathAndQuery.TrimStart('/'));
        var request = new HttpRequestMessage(method, requestUri);

        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{apiKey}:x"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (body is not null)
        {
            var json = JsonSerializer.Serialize(body, JsonOptions);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        return request;
    }

    private static string? ExtractErrorMessage(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        try
        {
            var error = JsonSerializer.Deserialize<ErrorResponse>(content, JsonOptions);
            var errors = error?.Errors?
                .Where(e => !string.IsNullOrWhiteSpace(e))
                .ToArray();

            if (errors is { Length: > 0 })
            {
                return string.Join("; ", errors);
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    private static string GetPathForLog(string pathAndQuery)
    {
        var separatorIndex = pathAndQuery.IndexOf('?');
        return separatorIndex >= 0 ? pathAndQuery[..separatorIndex] : pathAndQuery;
    }

    private static MaxioProduct ToProduct(ProductDto product)
    {
        return new MaxioProduct(
            product.Id,
            product.Name ?? string.Empty,
            product.Handle ?? string.Empty,
            product.Description,
            product.PriceInCents ?? 0,
            product.Interval ?? 0,
            product.IntervalUnit ?? string.Empty,
            product.ProductPricePointId,
            product.ProductPricePointHandle,
            product.DefaultProductPricePointId,
            product.RequireCreditCard ?? false,
            product.RequestCreditCard ?? false,
            product.Taxable ?? false,
            product.ArchivedAt);
    }

    private static MaxioCustomer ToCustomer(CustomerDto customer)
    {
        return new MaxioCustomer(
            customer.Id,
            customer.FirstName,
            customer.LastName,
            customer.Email,
            customer.Reference);
    }

    private static MaxioSubscription ToSubscription(SubscriptionDto subscription)
    {
        return new MaxioSubscription(
            subscription.Id,
            subscription.State ?? string.Empty,
            subscription.NextAssessmentAt,
            subscription.CurrentPeriodEndsAt,
            subscription.CurrentPeriodStartsAt,
            subscription.CreatedAt,
            subscription.ActivatedAt,
            subscription.CanceledAt,
            subscription.ProductPriceInCents ?? 0,
            subscription.PaymentCollectionMethod,
            subscription.Product is null ? null : ToProduct(subscription.Product),
            subscription.Customer is null ? null : ToCustomer(subscription.Customer));
    }

    private sealed class ProductFamilyEnvelope
    {
        [JsonPropertyName("product_family")]
        public ProductFamilyDto? ProductFamily { get; set; }
    }

    private sealed class ProductFamilyDto
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("handle")]
        public string? Handle { get; set; }

        [JsonPropertyName("archived_at")]
        public DateTimeOffset? ArchivedAt { get; set; }
    }

    private sealed class ProductEnvelope
    {
        [JsonPropertyName("product")]
        public ProductDto? Product { get; set; }
    }

    private sealed class ProductDto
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
        public int? PriceInCents { get; set; }

        [JsonPropertyName("interval")]
        public int? Interval { get; set; }

        [JsonPropertyName("interval_unit")]
        public string? IntervalUnit { get; set; }

        [JsonPropertyName("product_price_point_id")]
        public long? ProductPricePointId { get; set; }

        [JsonPropertyName("product_price_point_handle")]
        public string? ProductPricePointHandle { get; set; }

        [JsonPropertyName("default_product_price_point_id")]
        public long? DefaultProductPricePointId { get; set; }

        [JsonPropertyName("require_credit_card")]
        public bool? RequireCreditCard { get; set; }

        [JsonPropertyName("request_credit_card")]
        public bool? RequestCreditCard { get; set; }

        [JsonPropertyName("taxable")]
        public bool? Taxable { get; set; }

        [JsonPropertyName("archived_at")]
        public DateTimeOffset? ArchivedAt { get; set; }
    }

    private sealed class CustomerEnvelope
    {
        [JsonPropertyName("customer")]
        public CustomerDto? Customer { get; set; }
    }

    private sealed class CustomerDto
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("first_name")]
        public string? FirstName { get; set; }

        [JsonPropertyName("last_name")]
        public string? LastName { get; set; }

        [JsonPropertyName("email")]
        public string? Email { get; set; }

        [JsonPropertyName("reference")]
        public string? Reference { get; set; }
    }

    private sealed class SubscriptionEnvelope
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

        [JsonPropertyName("next_assessment_at")]
        public DateTimeOffset? NextAssessmentAt { get; set; }

        [JsonPropertyName("current_period_ends_at")]
        public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

        [JsonPropertyName("current_period_starts_at")]
        public DateTimeOffset? CurrentPeriodStartsAt { get; set; }

        [JsonPropertyName("created_at")]
        public DateTimeOffset? CreatedAt { get; set; }

        [JsonPropertyName("activated_at")]
        public DateTimeOffset? ActivatedAt { get; set; }

        [JsonPropertyName("canceled_at")]
        public DateTimeOffset? CanceledAt { get; set; }

        [JsonPropertyName("product_price_in_cents")]
        public int? ProductPriceInCents { get; set; }

        [JsonPropertyName("payment_collection_method")]
        public string? PaymentCollectionMethod { get; set; }

        [JsonPropertyName("product")]
        public ProductDto? Product { get; set; }

        [JsonPropertyName("customer")]
        public CustomerDto? Customer { get; set; }
    }

    private sealed class ErrorResponse
    {
        [JsonPropertyName("errors")]
        public List<string>? Errors { get; set; }
    }

    private sealed class CreateCustomerRequest
    {
        [JsonPropertyName("customer")]
        public CreateCustomerBody Customer { get; set; } = new();
    }

    private sealed class CreateCustomerBody
    {
        [JsonPropertyName("first_name")]
        public string FirstName { get; set; } = string.Empty;

        [JsonPropertyName("last_name")]
        public string LastName { get; set; } = string.Empty;

        [JsonPropertyName("email")]
        public string Email { get; set; } = string.Empty;

        [JsonPropertyName("reference")]
        public string Reference { get; set; } = string.Empty;
    }

    private sealed class CreateSubscriptionRequest
    {
        [JsonPropertyName("subscription")]
        public CreateSubscriptionBody Subscription { get; set; } = new();
    }

    private sealed class CreateSubscriptionBody
    {
        [JsonPropertyName("product_handle")]
        public string ProductHandle { get; set; } = string.Empty;

        [JsonPropertyName("customer_id")]
        public long CustomerId { get; set; }

        [JsonPropertyName("payment_collection_method")]
        public string PaymentCollectionMethod { get; set; } = string.Empty;
    }
}
