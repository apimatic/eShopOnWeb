using System;
using System.Collections.Concurrent;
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
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public class MaxioBillingService : IMaxioBillingService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly IOptions<MaxioOptions> _optionsAccessor;
    private readonly ILogger<MaxioBillingService> _logger;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _customerLocks = new(StringComparer.OrdinalIgnoreCase);

    public MaxioBillingService(HttpClient httpClient, IOptions<MaxioOptions> optionsAccessor, ILogger<MaxioBillingService> logger)
    {
        _httpClient = httpClient;
        _optionsAccessor = optionsAccessor;
        _logger = logger;
    }

    public async Task<IReadOnlyList<MaxioPlan>> GetAvailablePlansAsync(CancellationToken cancellationToken = default)
    {
        var options = GetValidatedOptions();
        var families = await SendForJsonAsync<List<ProductFamilyEnvelope>>(
            HttpMethod.Get,
            "/product_families.json",
            null,
            options,
            cancellationToken);

        var family = families?
            .Select(f => f.ProductFamily)
            .FirstOrDefault(f => f is not null && string.Equals(f.Handle, options.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase));

        if (family is null)
        {
            throw new MaxioApiException($"Maxio product family '{options.ProductFamilyHandle}' was not found.", StatusCodes.NotFound);
        }

        var products = new List<ProductPayload>();
        const int perPage = 100;

        for (var page = 1; page <= 100; page++)
        {
            var pageItems = await SendForJsonAsync<List<ProductEnvelope>>(
                HttpMethod.Get,
                $"/product_families/{family.Id}/products.json?page={page}&per_page={perPage}",
                null,
                options,
                cancellationToken);

            if (pageItems is null || pageItems.Count == 0)
            {
                break;
            }

            products.AddRange(pageItems
                .Select(p => p.Product)
                .Where(p => p is not null && p.ArchivedAt is null)
                .Select(p => p!));

            if (pageItems.Count < perPage)
            {
                break;
            }
        }

        return products
            .GroupBy(p => p.Handle ?? p.Id.ToString(), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(p => p.PriceInCents)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(p => new MaxioPlan
            {
                Id = p.Id,
                Handle = p.Handle ?? string.Empty,
                Name = p.Name ?? string.Empty,
                Description = p.Description,
                PriceInCents = p.PriceInCents,
                Price = p.PriceInCents / 100m,
                Interval = p.Interval,
                IntervalUnit = p.IntervalUnit ?? string.Empty,
                RequireCreditCard = p.RequireCreditCard,
                ProductFamilyHandle = p.ProductFamily?.Handle ?? options.ProductFamilyHandle
            })
            .ToList();
    }

    public async Task<MaxioSubscribeResult> SubscribeAsync(string customerReference, string email, string productHandle, CancellationToken cancellationToken = default)
    {
        var options = GetValidatedOptions();
        var reference = NormalizeReference(customerReference);
        var gate = _customerLocks.GetOrAdd(reference, _ => new SemaphoreSlim(1, 1));

        await gate.WaitAsync(cancellationToken);
        try
        {
            var product = await GetProductAsync(productHandle, options, cancellationToken);
            var customer = await GetOrCreateCustomerAsync(reference, email, options, cancellationToken);
            var subscriptions = await GetCustomerSubscriptionsAsync(customer.Id, options, cancellationToken);

            var existing = subscriptions.FirstOrDefault(s =>
                string.Equals(s.Product?.Handle, product.Handle, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(s.Product?.ProductFamily?.Handle, options.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase) &&
                !IsEndedState(s.State));

            if (existing is not null)
            {
                return new MaxioSubscribeResult
                {
                    Subscription = MapSubscription(existing, customer),
                    AlreadySubscribed = true
                };
            }

            var body = new
            {
                subscription = new
                {
                    product_handle = product.Handle,
                    customer_id = customer.Id,
                    payment_collection_method = "remittance",
                    reference = $"sub:{reference}:{product.Handle}"
                }
            };

            var createdEnvelope = await SendForJsonAsync<SubscriptionEnvelope>(
                HttpMethod.Post,
                "/subscriptions.json",
                body,
                options,
                cancellationToken);

            var created = createdEnvelope?.Subscription;
            if (created is null || created.Id <= 0)
            {
                throw new MaxioApiException("Maxio did not return a subscription when creating one.", StatusCodes.BadGateway);
            }

            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} for customer {CustomerId} and product {ProductHandle}",
                created.Id,
                customer.Id,
                product.Handle);

            return new MaxioSubscribeResult
            {
                Subscription = MapSubscription(created, customer),
                AlreadySubscribed = false
            };
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<MaxioSubscriptionInfo>> GetSubscriptionsAsync(string customerReference, CancellationToken cancellationToken = default)
    {
        var options = GetValidatedOptions();
        var reference = NormalizeReference(customerReference);
        var customer = await FindCustomerByReferenceAsync(reference, options, cancellationToken);

        if (customer is null)
        {
            return Array.Empty<MaxioSubscriptionInfo>();
        }

        var subscriptions = await GetCustomerSubscriptionsAsync(customer.Id, options, cancellationToken);

        return subscriptions
            .Where(s => !IsEndedState(s.State))
            .Where(s => string.Equals(s.Product?.ProductFamily?.Handle, options.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .Select(s => MapSubscription(s, customer))
            .ToList();
    }

    private async Task<ProductPayload> GetProductAsync(string productHandle, MaxioOptions options, CancellationToken cancellationToken)
    {
        var handle = productHandle.Trim();
        if (string.IsNullOrWhiteSpace(handle))
        {
            throw new MaxioApiException("A product handle is required.", StatusCodes.BadRequest);
        }

        ProductEnvelope? envelope;
        try
        {
            envelope = await SendForJsonAsync<ProductEnvelope>(
                HttpMethod.Get,
                $"/products/handle/{Uri.EscapeDataString(handle)}.json",
                null,
                options,
                cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == StatusCodes.NotFound)
        {
            throw new MaxioApiException($"Subscription plan '{handle}' was not found.", StatusCodes.NotFound);
        }

        var product = envelope?.Product;
        if (product is null ||
            product.ArchivedAt is not null ||
            !string.Equals(product.ProductFamily?.Handle, options.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase))
        {
            throw new MaxioApiException(
                $"Subscription plan '{handle}' was not found in product family '{options.ProductFamilyHandle}'.",
                StatusCodes.NotFound);
        }

        if (string.IsNullOrWhiteSpace(product.Handle))
        {
            product.Handle = handle;
        }

        return product;
    }

    private async Task<CustomerPayload?> FindCustomerByReferenceAsync(string reference, MaxioOptions options, CancellationToken cancellationToken)
    {
        try
        {
            var envelope = await SendForJsonAsync<CustomerEnvelope>(
                HttpMethod.Get,
                $"/customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
                null,
                options,
                cancellationToken);

            return envelope?.Customer is { Id: > 0 } customer ? customer : null;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == StatusCodes.NotFound)
        {
            return null;
        }
    }

    private async Task<CustomerPayload> GetOrCreateCustomerAsync(string reference, string email, MaxioOptions options, CancellationToken cancellationToken)
    {
        var existing = await FindCustomerByReferenceAsync(reference, options, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var normalizedEmail = string.IsNullOrWhiteSpace(email) ? reference : email.Trim();
        var (firstName, lastName) = DeriveName(normalizedEmail);
        var body = new
        {
            customer = new
            {
                first_name = firstName,
                last_name = lastName,
                email = normalizedEmail,
                reference = reference
            }
        };

        var createdEnvelope = await SendForJsonAsync<CustomerEnvelope>(
            HttpMethod.Post,
            "/customers.json",
            body,
            options,
            cancellationToken);

        var created = createdEnvelope?.Customer;
        if (created is null || created.Id <= 0)
        {
            throw new MaxioApiException("Maxio did not return a customer when creating one.", StatusCodes.BadGateway);
        }

        _logger.LogInformation("Created Maxio customer {CustomerId}", created.Id);
        return created;
    }

    private async Task<List<SubscriptionPayload>> GetCustomerSubscriptionsAsync(long customerId, MaxioOptions options, CancellationToken cancellationToken)
    {
        var envelopes = await SendForJsonAsync<List<SubscriptionEnvelope>>(
            HttpMethod.Get,
            $"/customers/{customerId}/subscriptions.json",
            null,
            options,
            cancellationToken);

        return envelopes?
            .Select(e => e.Subscription)
            .Where(s => s is not null)
            .Select(s => s!)
            .ToList() ?? new List<SubscriptionPayload>();
    }

    private async Task<T> SendForJsonAsync<T>(HttpMethod method, string relativePath, object? body, MaxioOptions options, CancellationToken cancellationToken)
    {
        using var response = await SendRawAsync(method, relativePath, body, options, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);

        if (string.IsNullOrWhiteSpace(content))
        {
            throw new MaxioApiException("Maxio returned an empty response.", StatusCodes.BadGateway);
        }

        try
        {
            var result = JsonSerializer.Deserialize<T>(content, JsonOptions);
            if (result is null)
            {
                throw new MaxioApiException("Maxio returned an empty JSON response.", StatusCodes.BadGateway);
            }

            return result;
        }
        catch (JsonException ex)
        {
            throw new MaxioApiException("Maxio returned an invalid JSON response.", StatusCodes.BadGateway, ex);
        }
    }

    private async Task<HttpResponseMessage> SendRawAsync(HttpMethod method, string relativePath, object? body, MaxioOptions options, CancellationToken cancellationToken)
    {
        var baseUrl = GetBaseUrl(options);
        var url = $"{baseUrl}/{relativePath.TrimStart('/')}";
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new MaxioApiException("Unable to reach Maxio Advanced Billing API.", StatusCodes.BadGateway, ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioApiException("Maxio Advanced Billing API request timed out.", StatusCodes.GatewayTimeout, ex);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
            var statusCode = (int)response.StatusCode;
            var message = ParseErrorMessage(errorBody, statusCode);
            response.Dispose();
            throw new MaxioApiException(message, statusCode);
        }

        return response;
    }

    private MaxioOptions GetValidatedOptions()
    {
        var options = _optionsAccessor.Value;

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new MaxioConfigurationException("Maxio API key is not configured. Set Maxio:ApiKey (for example via user-secrets or MAXIO_API_KEY).");
        }

        if (string.IsNullOrWhiteSpace(options.BaseUrl) && string.IsNullOrWhiteSpace(options.Subdomain))
        {
            throw new MaxioConfigurationException("Maxio subdomain is not configured. Set Maxio:Subdomain (for example via user-secrets or MAXIO_SITE_SUBDOMAIN) or Maxio:BaseUrl.");
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            throw new MaxioConfigurationException("Maxio product family handle is not configured. Set Maxio:ProductFamilyHandle (for example via user-secrets or MAXIO_DEFAULT_PRODUCT_FAMILY).");
        }

        return options;
    }

    private static string GetBaseUrl(MaxioOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            return options.BaseUrl.Trim().TrimEnd('/');
        }

        return $"https://{options.Subdomain.Trim()}.chargify.com";
    }

    private static string NormalizeReference(string reference)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            throw new MaxioApiException("A customer reference is required.", StatusCodes.BadRequest);
        }

        return reference.Trim().ToLowerInvariant();
    }

    private static bool IsEndedState(string? state)
    {
        return string.Equals(state, "canceled", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(state, "expired", StringComparison.OrdinalIgnoreCase);
    }

    private static (string FirstName, string LastName) DeriveName(string email)
    {
        var localPart = email.Split('@')[0];
        var firstName = string.IsNullOrWhiteSpace(localPart) ? "eShop" : localPart.Trim();
        if (firstName.Length > 50)
        {
            firstName = firstName[..50];
        }

        return (firstName, "Shopper");
    }

    private static MaxioSubscriptionInfo MapSubscription(SubscriptionPayload subscription, CustomerPayload customer)
    {
        var product = subscription.Product;
        var priceInCents = subscription.ProductPriceInCents > 0
            ? subscription.ProductPriceInCents
            : product?.PriceInCents ?? 0;

        return new MaxioSubscriptionInfo
        {
            Id = subscription.Id,
            CustomerId = subscription.Customer?.Id ?? customer.Id,
            CustomerReference = subscription.Customer?.Reference ?? customer.Reference,
            ProductId = product?.Id ?? 0,
            ProductHandle = product?.Handle ?? string.Empty,
            PlanName = product?.Name ?? string.Empty,
            PriceInCents = priceInCents,
            Price = priceInCents / 100m,
            Currency = subscription.Currency,
            State = subscription.State ?? string.Empty,
            Interval = product?.Interval,
            IntervalUnit = product?.IntervalUnit,
            NextBillingDate = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CurrentPeriodStartsAt = subscription.CurrentPeriodStartsAt,
            ActivatedAt = subscription.ActivatedAt,
            CreatedAt = subscription.CreatedAt,
            PaymentCollectionMethod = subscription.PaymentCollectionMethod,
            Reference = subscription.Reference
        };
    }

    private static string ParseErrorMessage(string body, int statusCode)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return $"Maxio API request failed with status code {statusCode}.";
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;

            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("errors", out var errors))
                {
                    var message = ExtractErrorValue(errors);
                    if (!string.IsNullOrWhiteSpace(message))
                    {
                        return message;
                    }
                }

                if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
                {
                    return error.GetString() ?? $"Maxio API request failed with status code {statusCode}.";
                }

                if (root.TryGetProperty("message", out var rootMessage) && rootMessage.ValueKind == JsonValueKind.String)
                {
                    return rootMessage.GetString() ?? $"Maxio API request failed with status code {statusCode}.";
                }
            }
            else if (root.ValueKind == JsonValueKind.String)
            {
                return root.GetString() ?? $"Maxio API request failed with status code {statusCode}.";
            }
        }
        catch (JsonException)
        {
        }

        var raw = body.Length > 1000 ? body[..1000] : body;
        return $"Maxio API request failed with status code {statusCode}: {raw}";
    }

    private static string ExtractErrorValue(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                return element.GetString() ?? string.Empty;
            case JsonValueKind.Array:
                return string.Join("; ", element.EnumerateArray().Select(ExtractErrorValue).Where(v => !string.IsNullOrWhiteSpace(v)));
            case JsonValueKind.Object:
                return string.Join("; ", element.EnumerateObject().Select(p => ExtractErrorValue(p.Value)).Where(v => !string.IsNullOrWhiteSpace(v)));
            default:
                return element.ToString();
        }
    }

    private static class StatusCodes
    {
        public const int BadRequest = 400;
        public const int NotFound = 404;
        public const int BadGateway = 502;
        public const int GatewayTimeout = 504;
    }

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
        public int PriceInCents { get; set; }

        [JsonPropertyName("interval")]
        public int Interval { get; set; }

        [JsonPropertyName("interval_unit")]
        public string? IntervalUnit { get; set; }

        [JsonPropertyName("require_credit_card")]
        public bool RequireCreditCard { get; set; }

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
        public long Id { get; set; }

        [JsonPropertyName("email")]
        public string? Email { get; set; }

        [JsonPropertyName("reference")]
        public string? Reference { get; set; }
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

        [JsonPropertyName("next_assessment_at")]
        public DateTimeOffset? NextAssessmentAt { get; set; }

        [JsonPropertyName("current_period_ends_at")]
        public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

        [JsonPropertyName("current_period_started_at")]
        public DateTimeOffset? CurrentPeriodStartsAt { get; set; }

        [JsonPropertyName("activated_at")]
        public DateTimeOffset? ActivatedAt { get; set; }

        [JsonPropertyName("created_at")]
        public DateTimeOffset? CreatedAt { get; set; }

        [JsonPropertyName("product_price_in_cents")]
        public int ProductPriceInCents { get; set; }

        [JsonPropertyName("currency")]
        public string? Currency { get; set; }

        [JsonPropertyName("payment_collection_method")]
        public string? PaymentCollectionMethod { get; set; }

        [JsonPropertyName("reference")]
        public string? Reference { get; set; }

        [JsonPropertyName("product")]
        public ProductPayload? Product { get; set; }

        [JsonPropertyName("customer")]
        public CustomerPayload? Customer { get; set; }
    }
}
