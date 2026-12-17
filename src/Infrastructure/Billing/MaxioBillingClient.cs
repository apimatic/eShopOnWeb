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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public class MaxioBillingClient : IMaxioBillingClient
{
    private const string PaymentCollectionMethod = "remittance";
    private const int PageSize = 100;
    private const int MaxPages = 100;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly ILogger<MaxioBillingClient> _logger;

    public MaxioBillingClient(HttpClient httpClient, ILogger<MaxioBillingClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(
        string productFamilyHandle,
        CancellationToken cancellationToken = default)
    {
        var plans = new List<SubscriptionPlan>();
        var familySegment = Uri.EscapeDataString(productFamilyHandle);

        for (var page = 1; page <= MaxPages; page++)
        {
            var path = $"product_families/handle:{familySegment}/products.json?page={page}&per_page={PageSize}";
            var envelopes = await SendAsync<List<ProductEnvelope>>(
                HttpMethod.Get,
                path,
                content: null,
                cancellationToken);

            if (envelopes is null || envelopes.Count == 0)
            {
                break;
            }

            foreach (var envelope in envelopes)
            {
                var product = envelope.Product;
                if (product is null || product.ArchivedAt is not null)
                {
                    continue;
                }

                plans.Add(MapPlan(product));
            }

            if (envelopes.Count < PageSize)
            {
                break;
            }
        }

        return plans;
    }

    public async Task<MaxioCustomer?> GetCustomerByReferenceAsync(
        string reference,
        CancellationToken cancellationToken = default)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var envelope = await SendAsync<CustomerEnvelope>(
            HttpMethod.Get,
            path,
            content: null,
            cancellationToken,
            allowNotFound: true);

        return envelope?.Customer is null ? null : MapCustomer(envelope.Customer);
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(
        string reference,
        string firstName,
        string lastName,
        string email,
        CancellationToken cancellationToken = default)
    {
        var payload = new
        {
            customer = new
            {
                first_name = firstName,
                last_name = lastName,
                email,
                reference
            }
        };

        var envelope = await SendJsonAsync<CustomerEnvelope>(
            HttpMethod.Post,
            "customers.json",
            payload,
            cancellationToken);

        if (envelope?.Customer is null)
        {
            throw new InvalidOperationException("Maxio returned an empty customer response.");
        }

        return MapCustomer(envelope.Customer);
    }

    public async Task<CustomerSubscription?> GetSubscriptionByReferenceAsync(
        string reference,
        CancellationToken cancellationToken = default)
    {
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var envelope = await SendAsync<SubscriptionEnvelope>(
            HttpMethod.Get,
            path,
            content: null,
            cancellationToken,
            allowNotFound: true);

        return envelope?.Subscription is null ? null : MapSubscription(envelope.Subscription);
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(
        int customerId,
        string productHandle,
        string reference,
        CancellationToken cancellationToken = default)
    {
        var payload = new
        {
            subscription = new
            {
                product_handle = productHandle,
                customer_id = customerId,
                reference,
                payment_collection_method = PaymentCollectionMethod
            }
        };

        var envelope = await SendJsonAsync<SubscriptionEnvelope>(
            HttpMethod.Post,
            "subscriptions.json",
            payload,
            cancellationToken);

        if (envelope?.Subscription is null)
        {
            throw new InvalidOperationException("Maxio returned an empty subscription response.");
        }

        return MapSubscription(envelope.Subscription);
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListCustomerSubscriptionsAsync(
        int customerId,
        CancellationToken cancellationToken = default)
    {
        var path = $"customers/{customerId}/subscriptions.json";
        var envelopes = await SendAsync<List<SubscriptionEnvelope>>(
            HttpMethod.Get,
            path,
            content: null,
            cancellationToken);

        if (envelopes is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        return envelopes
            .Where(e => e.Subscription is not null)
            .Select(e => MapSubscription(e.Subscription!))
            .ToList();
    }

    private async Task<T?> SendJsonAsync<T>(
        HttpMethod method,
        string relativePath,
        object payload,
        CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(payload, JsonOptions);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        return await SendAsync<T>(method, relativePath, content, cancellationToken);
    }

    private async Task<T?> SendAsync<T>(
        HttpMethod method,
        string relativePath,
        HttpContent? content,
        CancellationToken cancellationToken,
        bool allowNotFound = false)
    {
        using var request = new HttpRequestMessage(method, relativePath)
        {
            Content = content
        };

        using var response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
        {
            return default;
        }

        if (!response.IsSuccessStatusCode)
        {
            var logPath = relativePath.Split('?')[0];
            _logger.LogWarning(
                "Maxio API {Method} {Path} failed with status {StatusCode}.",
                method,
                logPath,
                (int)response.StatusCode);

            throw MaxioApiException.FromResponse(response.StatusCode, responseBody);
        }

        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return default;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(responseBody, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"Failed to parse the Maxio response for {relativePath.Split('?')[0]}.",
                ex);
        }
    }

    private static MaxioCustomer MapCustomer(CustomerDto customer)
    {
        return new MaxioCustomer(
            customer.Id,
            customer.Reference,
            customer.FirstName,
            customer.LastName,
            customer.Email);
    }

    private static SubscriptionPlan MapPlan(ProductDto product)
    {
        return new SubscriptionPlan(
            product.Id,
            product.Handle ?? string.Empty,
            product.Name ?? string.Empty,
            product.Description,
            product.PriceInCents,
            product.Interval,
            product.IntervalUnit ?? string.Empty,
            product.TrialInterval,
            product.TrialIntervalUnit,
            product.TrialPriceInCents,
            product.RequireCreditCard,
            product.Taxable,
            product.ProductFamily?.Id ?? 0,
            product.ProductFamily?.Handle ?? string.Empty,
            product.ProductFamily?.Name ?? string.Empty,
            product.ProductPricePointId ?? product.DefaultProductPricePointId,
            product.ProductPricePointName);
    }

    private static CustomerSubscription MapSubscription(SubscriptionDto subscription)
    {
        return new CustomerSubscription(
            subscription.Id,
            subscription.Customer?.Id ?? 0,
            subscription.Product?.Handle ?? string.Empty,
            subscription.Product?.Name ?? string.Empty,
            subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0,
            subscription.Currency,
            subscription.State ?? string.Empty,
            subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            subscription.CurrentPeriodEndsAt,
            subscription.ActivatedAt,
            subscription.CreatedAt,
            subscription.Reference,
            subscription.PaymentCollectionMethod);
    }

    private sealed class ProductEnvelope
    {
        [JsonPropertyName("product")]
        public ProductDto? Product { get; set; }
    }

    private sealed class ProductDto
    {
        [JsonPropertyName("id")]
        public int Id { get; set; }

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

        [JsonPropertyName("trial_interval")]
        public int? TrialInterval { get; set; }

        [JsonPropertyName("trial_interval_unit")]
        public string? TrialIntervalUnit { get; set; }

        [JsonPropertyName("trial_price_in_cents")]
        public long? TrialPriceInCents { get; set; }

        [JsonPropertyName("require_credit_card")]
        public bool RequireCreditCard { get; set; }

        [JsonPropertyName("taxable")]
        public bool Taxable { get; set; }

        [JsonPropertyName("archived_at")]
        public DateTimeOffset? ArchivedAt { get; set; }

        [JsonPropertyName("default_product_price_point_id")]
        public int? DefaultProductPricePointId { get; set; }

        [JsonPropertyName("product_price_point_id")]
        public int? ProductPricePointId { get; set; }

        [JsonPropertyName("product_price_point_name")]
        public string? ProductPricePointName { get; set; }

        [JsonPropertyName("product_family")]
        public ProductFamilyDto? ProductFamily { get; set; }
    }

    private sealed class ProductFamilyDto
    {
        [JsonPropertyName("id")]
        public int Id { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("handle")]
        public string? Handle { get; set; }
    }

    private sealed class CustomerEnvelope
    {
        [JsonPropertyName("customer")]
        public CustomerDto? Customer { get; set; }
    }

    private sealed class CustomerDto
    {
        [JsonPropertyName("id")]
        public int Id { get; set; }

        [JsonPropertyName("reference")]
        public string? Reference { get; set; }

        [JsonPropertyName("first_name")]
        public string? FirstName { get; set; }

        [JsonPropertyName("last_name")]
        public string? LastName { get; set; }

        [JsonPropertyName("email")]
        public string? Email { get; set; }
    }

    private sealed class SubscriptionEnvelope
    {
        [JsonPropertyName("subscription")]
        public SubscriptionDto? Subscription { get; set; }
    }

    private sealed class SubscriptionDto
    {
        [JsonPropertyName("id")]
        public int Id { get; set; }

        [JsonPropertyName("state")]
        public string? State { get; set; }

        [JsonPropertyName("reference")]
        public string? Reference { get; set; }

        [JsonPropertyName("currency")]
        public string? Currency { get; set; }

        [JsonPropertyName("product_price_in_cents")]
        public long? ProductPriceInCents { get; set; }

        [JsonPropertyName("current_period_ends_at")]
        public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

        [JsonPropertyName("next_assessment_at")]
        public DateTimeOffset? NextAssessmentAt { get; set; }

        [JsonPropertyName("activated_at")]
        public DateTimeOffset? ActivatedAt { get; set; }

        [JsonPropertyName("created_at")]
        public DateTimeOffset? CreatedAt { get; set; }

        [JsonPropertyName("payment_collection_method")]
        public string? PaymentCollectionMethod { get; set; }

        [JsonPropertyName("customer")]
        public CustomerDto? Customer { get; set; }

        [JsonPropertyName("product")]
        public SubscriptionProductDto? Product { get; set; }
    }

    private sealed class SubscriptionProductDto
    {
        [JsonPropertyName("id")]
        public int Id { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("handle")]
        public string? Handle { get; set; }

        [JsonPropertyName("price_in_cents")]
        public long? PriceInCents { get; set; }
    }
}
