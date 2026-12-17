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
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public class MaxioApiClient : IMaxioApiClient
{
    private const int PageSize = 200;
    private const int MaxPages = 100;
    private const string RemittanceCollectionMethod = "remittance";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly IOptions<MaxioOptions> _options;
    private readonly ILogger<MaxioApiClient> _logger;

    public MaxioApiClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioApiClient> logger)
    {
        _httpClient = httpClient;
        _options = options;
        _logger = logger;
    }

    public async Task<IReadOnlyList<MaxioProduct>> GetProductsForFamilyAsync(string productFamilyHandle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(productFamilyHandle))
        {
            throw new MaxioConfigurationException("Maxio:ProductFamilyHandle is not configured.");
        }

        var results = new List<MaxioProduct>();
        var familySegment = Uri.EscapeDataString(productFamilyHandle.Trim());

        for (var page = 1; page <= MaxPages; page++)
        {
            var path = $"product_families/handle:{familySegment}/products.json?per_page={PageSize}&page={page}";
            using var response = await SendAsync(HttpMethod.Get, path, null, cancellationToken);
            var envelope = await ReadAsync<List<ProductEnvelope>>(response, "list products", cancellationToken, notFoundIsNull: false);
            var batch = envelope?
                .Where(item => item.Product is not null)
                .Select(item => item.Product!)
                .ToList() ?? new List<MaxioProduct>();

            results.AddRange(batch);
            if (batch.Count < PageSize)
            {
                break;
            }
        }

        return results;
    }

    public async Task<MaxioCustomer?> GetCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        using var response = await SendAsync(HttpMethod.Get, path, null, cancellationToken);
        var envelope = await ReadAsync<CustomerEnvelope>(response, "lookup customer", cancellationToken, notFoundIsNull: true);
        return envelope?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(string reference, string email, string firstName, string lastName, CancellationToken cancellationToken = default)
    {
        var payload = new CreateCustomerEnvelope
        {
            Customer = new CreateCustomerBody
            {
                Reference = reference,
                Email = email,
                FirstName = firstName,
                LastName = lastName
            }
        };

        using var response = await SendAsync(HttpMethod.Post, "customers.json", payload, cancellationToken);
        var envelope = await ReadAsync<CustomerEnvelope>(response, "create customer", cancellationToken, notFoundIsNull: false);
        return envelope?.Customer ?? throw new MaxioApiException(502, new[] { "Maxio returned an empty customer response." });
    }

    public async Task<MaxioSubscription?> GetSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        using var response = await SendAsync(HttpMethod.Get, path, null, cancellationToken);
        var envelope = await ReadAsync<SubscriptionEnvelope>(response, "lookup subscription", cancellationToken, notFoundIsNull: true);
        return envelope?.Subscription;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(string productHandle, int customerId, string reference, CancellationToken cancellationToken = default)
    {
        var payload = new CreateSubscriptionEnvelope
        {
            Subscription = new CreateSubscriptionBody
            {
                ProductHandle = productHandle,
                CustomerId = customerId,
                Reference = reference,
                PaymentCollectionMethod = RemittanceCollectionMethod
            }
        };

        using var response = await SendAsync(HttpMethod.Post, "subscriptions.json", payload, cancellationToken);
        var envelope = await ReadAsync<SubscriptionEnvelope>(response, "create subscription", cancellationToken, notFoundIsNull: false);
        return envelope?.Subscription ?? throw new MaxioApiException(502, new[] { "Maxio returned an empty subscription response." });
    }

    public async Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default)
    {
        var results = new List<MaxioSubscription>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var path = $"subscriptions.json?customer_id={customerId}&per_page={PageSize}&page={page}";
            using var response = await SendAsync(HttpMethod.Get, path, null, cancellationToken);
            var envelope = await ReadAsync<List<SubscriptionEnvelope>>(response, "list customer subscriptions", cancellationToken, notFoundIsNull: false);
            var batch = envelope?
                .Where(item => item.Subscription is not null)
                .Select(item => item.Subscription!)
                .ToList() ?? new List<MaxioSubscription>();

            results.AddRange(batch);
            if (batch.Count < PageSize)
            {
                break;
            }
        }

        return results;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string relativePath, object? payload, CancellationToken cancellationToken)
    {
        var options = _options.Value;
        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new MaxioConfigurationException("Maxio:ApiKey is not configured.");
        }

        var baseUrl = ResolveBaseUrl(options);
        var requestUri = new Uri(baseUrl + "/" + relativePath.TrimStart('/'), UriKind.Absolute);
        using var request = new HttpRequestMessage(method, requestUri);

        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{options.ApiKey}:x"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (payload is not null)
        {
            var json = JsonSerializer.Serialize(payload, JsonOptions);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        return await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    private static string ResolveBaseUrl(MaxioOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            return options.BaseUrl.TrimEnd('/');
        }

        if (!string.IsNullOrWhiteSpace(options.Subdomain))
        {
            return $"https://{options.Subdomain.Trim()}.chargify.com";
        }

        throw new MaxioConfigurationException("Maxio:BaseUrl or Maxio:Subdomain is not configured.");
    }

    private async Task<T?> ReadAsync<T>(HttpResponseMessage response, string operation, CancellationToken cancellationToken, bool notFoundIsNull)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (response.IsSuccessStatusCode)
        {
            if (string.IsNullOrWhiteSpace(body))
            {
                return default;
            }

            try
            {
                return JsonSerializer.Deserialize<T>(body, JsonOptions);
            }
            catch (JsonException ex)
            {
                throw new MaxioApiException(502, new[] { $"Maxio returned an invalid JSON response while trying to {operation}." }, body);
            }
        }

        if (response.StatusCode == HttpStatusCode.NotFound && notFoundIsNull)
        {
            return default;
        }

        var errors = ParseErrors(body);
        if (errors.Count == 0)
        {
            errors.Add($"Maxio API returned {(int)response.StatusCode} {response.ReasonPhrase} while trying to {operation}.");
        }

        _logger.LogWarning(
            "Maxio API request failed while trying to {Operation} with status {StatusCode}: {Errors}",
            operation,
            (int)response.StatusCode,
            string.Join("; ", errors));

        throw new MaxioApiException((int)response.StatusCode, errors, body);
    }

    private static List<string> ParseErrors(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return new List<string>();
        }

        try
        {
            var envelope = JsonSerializer.Deserialize<ErrorEnvelope>(body, JsonOptions);
            return envelope?.Errors?.Where(error => !string.IsNullOrWhiteSpace(error)).ToList() ?? new List<string>();
        }
        catch (JsonException)
        {
            return new List<string>();
        }
    }

    private sealed class ProductEnvelope
    {
        [JsonPropertyName("product")]
        public MaxioProduct? Product { get; set; }
    }

    private sealed class CustomerEnvelope
    {
        [JsonPropertyName("customer")]
        public MaxioCustomer? Customer { get; set; }
    }

    private sealed class SubscriptionEnvelope
    {
        [JsonPropertyName("subscription")]
        public MaxioSubscription? Subscription { get; set; }
    }

    private sealed class ErrorEnvelope
    {
        [JsonPropertyName("errors")]
        public List<string>? Errors { get; set; }
    }

    private sealed class CreateCustomerEnvelope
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

    private sealed class CreateSubscriptionEnvelope
    {
        [JsonPropertyName("subscription")]
        public CreateSubscriptionBody Subscription { get; set; } = new();
    }

    private sealed class CreateSubscriptionBody
    {
        [JsonPropertyName("product_handle")]
        public string ProductHandle { get; set; } = string.Empty;

        [JsonPropertyName("customer_id")]
        public int CustomerId { get; set; }

        [JsonPropertyName("reference")]
        public string Reference { get; set; } = string.Empty;

        [JsonPropertyName("payment_collection_method")]
        public string PaymentCollectionMethod { get; set; } = string.Empty;
    }
}
