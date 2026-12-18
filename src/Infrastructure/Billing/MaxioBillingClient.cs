using System;
using System.Collections.Generic;
using System.Globalization;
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
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public class MaxioBillingClient : IMaxioBillingClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;

    public MaxioBillingClient(HttpClient httpClient, MaxioOptions options)
    {
        options.EnsureConfigured();

        _httpClient = httpClient;
        _httpClient.BaseAddress = options.GetBaseUri();
        _httpClient.Timeout = TimeSpan.FromSeconds(100);
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{options.ApiKey}:X"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(string productFamilyHandle, CancellationToken cancellationToken = default)
    {
        var plans = new List<SubscriptionPlan>();
        const int pageSize = 200;

        for (var page = 1; page <= 100; page++)
        {
            var familySegment = Uri.EscapeDataString(productFamilyHandle);
            var requestUri = $"product_families/handle:{familySegment}/products.json?page={page}&per_page={pageSize}";

            using var response = await SendAsync(HttpMethod.Get, requestUri, null, cancellationToken);
            await EnsureSuccessAsync(response, cancellationToken);

            var items = await ReadJsonAsync<List<ProductResponseDto>>(response, cancellationToken);
            if (items.Count == 0)
            {
                break;
            }

            plans.AddRange(items
                .Where(item => item.Product is not null)
                .Select(item => MapProduct(item.Product!)));

            if (items.Count < pageSize)
            {
                break;
            }
        }

        return plans;
    }

    public async Task<BillingCustomer?> GetCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var requestUri = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";

        using var response = await SendAsync(HttpMethod.Get, requestUri, null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        var payload = await ReadJsonAsync<CustomerResponseDto>(response, cancellationToken);
        return payload.Customer is null ? null : MapCustomer(payload.Customer);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(CreateMaxioCustomerRequest request, CancellationToken cancellationToken = default)
    {
        var body = new CreateCustomerRequestDto
        {
            Customer = new CreateCustomerDto
            {
                FirstName = request.FirstName,
                LastName = request.LastName,
                Email = request.Email,
                Reference = request.Reference
            }
        };

        using var response = await SendAsync(HttpMethod.Post, "customers.json", body, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var payload = await ReadJsonAsync<CustomerResponseDto>(response, cancellationToken);
        if (payload.Customer is null)
        {
            throw new MaxioApiException((int)response.StatusCode, new[] { "Maxio returned an empty customer response." });
        }

        return MapCustomer(payload.Customer);
    }

    public async Task<BillingSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var requestUri = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";

        using var response = await SendAsync(HttpMethod.Get, requestUri, null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        var payload = await ReadJsonAsync<SubscriptionResponseDto>(response, cancellationToken);
        return payload.Subscription is null ? null : MapSubscription(payload.Subscription);
    }

    public async Task<BillingSubscription> CreateSubscriptionAsync(CreateMaxioSubscriptionRequest request, CancellationToken cancellationToken = default)
    {
        var body = new CreateSubscriptionRequestDto
        {
            Subscription = new CreateSubscriptionDto
            {
                ProductHandle = request.ProductHandle,
                CustomerId = request.CustomerId,
                Reference = request.Reference,
                PaymentCollectionMethod = "remittance"
            },
            UniquenessToken = request.UniquenessToken
        };

        using var response = await SendAsync(HttpMethod.Post, "subscriptions.json", body, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var payload = await ReadJsonAsync<SubscriptionResponseDto>(response, cancellationToken);
        if (payload.Subscription is null)
        {
            throw new MaxioApiException((int)response.StatusCode, new[] { "Maxio returned an empty subscription response." });
        }

        return MapSubscription(payload.Subscription);
    }

    public async Task<IReadOnlyList<BillingSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var requestUri = $"customers/{customerId}/subscriptions.json";

        using var response = await SendAsync(HttpMethod.Get, requestUri, null, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var items = await ReadJsonAsync<List<SubscriptionResponseDto>>(response, cancellationToken);

        return items
            .Where(item => item.Subscription is not null)
            .Select(item => MapSubscription(item.Subscription!))
            .ToList();
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string requestUri, object? body, CancellationToken cancellationToken)
    {
        const int maxAttempts = 3;

        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, requestUri);
            if (body is not null)
            {
                var json = JsonSerializer.Serialize(body, JsonOptions);
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }

            HttpResponseMessage response;
            try
            {
                response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            }
            catch (HttpRequestException) when (attempt < maxAttempts && method == HttpMethod.Get)
            {
                await Task.Delay(GetBackoff(attempt), cancellationToken);
                continue;
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested && attempt < maxAttempts && method == HttpMethod.Get)
            {
                await Task.Delay(GetBackoff(attempt), cancellationToken);
                continue;
            }

            var retryableStatus = response.StatusCode == HttpStatusCode.TooManyRequests ||
                                  (method == HttpMethod.Get && (int)response.StatusCode >= 500);

            if (retryableStatus && attempt < maxAttempts)
            {
                var delay = GetRetryDelay(response, attempt);
                response.Dispose();
                await Task.Delay(delay, cancellationToken);
                continue;
            }

            return response;
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var errors = ParseErrors(body);
        throw new MaxioApiException((int)response.StatusCode, errors, body);
    }

    private static async Task<T> ReadJsonAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var result = await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken);
        if (result is null)
        {
            throw new MaxioApiException((int)response.StatusCode, new[] { "Maxio returned an empty response." });
        }

        return result;
    }

    private static IReadOnlyList<string> ParseErrors(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;

            if (root.TryGetProperty("errors", out var errors))
            {
                if (errors.ValueKind == JsonValueKind.Array)
                {
                    return errors.EnumerateArray()
                        .Select(error => error.ValueKind == JsonValueKind.String ? error.GetString() ?? string.Empty : error.ToString())
                        .Where(message => !string.IsNullOrWhiteSpace(message))
                        .ToList();
                }

                if (errors.ValueKind == JsonValueKind.Object)
                {
                    return errors.EnumerateObject()
                        .Select(property => $"{property.Name}: {property.Value}")
                        .ToList();
                }

                if (errors.ValueKind == JsonValueKind.String)
                {
                    return new[] { errors.GetString() ?? string.Empty };
                }
            }

            if (root.TryGetProperty("error", out var errorProperty) && errorProperty.ValueKind == JsonValueKind.String)
            {
                return new[] { errorProperty.GetString() ?? string.Empty };
            }
        }
        catch (JsonException)
        {
        }

        var trimmed = body.Trim();
        if (trimmed.Length > 500)
        {
            trimmed = trimmed[..500];
        }

        return trimmed.Length == 0 ? Array.Empty<string>() : new[] { trimmed };
    }

    private static TimeSpan GetRetryDelay(HttpResponseMessage response, int attempt)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
        {
            return delta > TimeSpan.FromSeconds(15) ? TimeSpan.FromSeconds(15) : delta;
        }

        if (retryAfter?.Date is { } date)
        {
            var delay = date - DateTimeOffset.UtcNow;
            if (delay > TimeSpan.Zero)
            {
                return delay > TimeSpan.FromSeconds(15) ? TimeSpan.FromSeconds(15) : delay;
            }
        }

        return GetBackoff(attempt);
    }

    private static TimeSpan GetBackoff(int attempt) => TimeSpan.FromMilliseconds(250 * Math.Pow(2, attempt - 1));

    private static SubscriptionPlan MapProduct(ProductDto product)
    {
        return new SubscriptionPlan
        {
            Id = product.Id,
            Handle = product.Handle ?? string.Empty,
            Name = product.Name ?? string.Empty,
            Description = product.Description,
            PriceInCents = product.PriceInCents,
            Interval = product.Interval,
            IntervalUnit = product.IntervalUnit ?? string.Empty,
            RequireCreditCard = product.RequireCreditCard,
            Archived = !string.IsNullOrWhiteSpace(product.ArchivedAt),
            TrialInterval = product.TrialInterval,
            TrialIntervalUnit = product.TrialIntervalUnit,
            TrialPriceInCents = product.TrialPriceInCents,
            InitialChargeInCents = product.InitialChargeInCents,
            ProductFamilyId = product.ProductFamily?.Id,
            ProductFamilyHandle = product.ProductFamily?.Handle,
            ProductFamilyName = product.ProductFamily?.Name
        };
    }

    private static BillingCustomer MapCustomer(CustomerDto customer)
    {
        return new BillingCustomer
        {
            Id = customer.Id,
            FirstName = customer.FirstName ?? string.Empty,
            LastName = customer.LastName ?? string.Empty,
            Email = customer.Email ?? string.Empty,
            Reference = customer.Reference
        };
    }

    private static BillingSubscription MapSubscription(SubscriptionDto subscription)
    {
        var currentPeriodEndsAt = ParseDate(subscription.CurrentPeriodEndsAt);
        var nextBillingDate = ParseDate(subscription.NextAssessmentAt) ?? currentPeriodEndsAt;
        var plan = subscription.Product is null ? null : MapProduct(subscription.Product);

        return new BillingSubscription
        {
            Id = subscription.Id,
            State = subscription.State ?? string.Empty,
            PriceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0,
            Reference = subscription.Reference,
            CustomerId = subscription.Customer?.Id ?? 0,
            CustomerReference = subscription.Customer?.Reference,
            ProductId = subscription.Product?.Id ?? 0,
            ProductHandle = subscription.Product?.Handle,
            ProductName = subscription.Product?.Name,
            Interval = subscription.Product?.Interval,
            IntervalUnit = subscription.Product?.IntervalUnit,
            NextBillingDate = nextBillingDate,
            CurrentPeriodEndsAt = currentPeriodEndsAt,
            CreatedAt = ParseDate(subscription.CreatedAt),
            UpdatedAt = ParseDate(subscription.UpdatedAt),
            Plan = plan
        };
    }

    private static DateTimeOffset? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed.ToUniversalTime()
            : null;
    }

    private sealed class ProductResponseDto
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
        public long PriceInCents { get; set; }

        [JsonPropertyName("interval")]
        public int Interval { get; set; }

        [JsonPropertyName("interval_unit")]
        public string? IntervalUnit { get; set; }

        [JsonPropertyName("require_credit_card")]
        public bool RequireCreditCard { get; set; }

        [JsonPropertyName("archived_at")]
        public string? ArchivedAt { get; set; }

        [JsonPropertyName("trial_interval")]
        public int? TrialInterval { get; set; }

        [JsonPropertyName("trial_interval_unit")]
        public string? TrialIntervalUnit { get; set; }

        [JsonPropertyName("trial_price_in_cents")]
        public long? TrialPriceInCents { get; set; }

        [JsonPropertyName("initial_charge_in_cents")]
        public long? InitialChargeInCents { get; set; }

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
    }

    private sealed class CustomerResponseDto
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

    private sealed class SubscriptionResponseDto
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

        [JsonPropertyName("product_price_in_cents")]
        public long? ProductPriceInCents { get; set; }

        [JsonPropertyName("next_assessment_at")]
        public string? NextAssessmentAt { get; set; }

        [JsonPropertyName("current_period_ends_at")]
        public string? CurrentPeriodEndsAt { get; set; }

        [JsonPropertyName("created_at")]
        public string? CreatedAt { get; set; }

        [JsonPropertyName("updated_at")]
        public string? UpdatedAt { get; set; }

        [JsonPropertyName("reference")]
        public string? Reference { get; set; }

        [JsonPropertyName("customer")]
        public CustomerDto? Customer { get; set; }

        [JsonPropertyName("product")]
        public ProductDto? Product { get; set; }
    }

    private sealed class CreateCustomerRequestDto
    {
        [JsonPropertyName("customer")]
        public CreateCustomerDto Customer { get; set; } = new();
    }

    private sealed class CreateCustomerDto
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

    private sealed class CreateSubscriptionRequestDto
    {
        [JsonPropertyName("subscription")]
        public CreateSubscriptionDto Subscription { get; set; } = new();

        [JsonPropertyName("uniqueness_token")]
        public string? UniquenessToken { get; set; }
    }

    private sealed class CreateSubscriptionDto
    {
        [JsonPropertyName("product_handle")]
        public string ProductHandle { get; set; } = string.Empty;

        [JsonPropertyName("customer_id")]
        public long CustomerId { get; set; }

        [JsonPropertyName("reference")]
        public string Reference { get; set; } = string.Empty;

        [JsonPropertyName("payment_collection_method")]
        public string PaymentCollectionMethod { get; set; } = string.Empty;
    }
}
