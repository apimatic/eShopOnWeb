using System;
using System.Collections.Generic;
using System.Linq;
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
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioBillingClient : IMaxioBillingClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;

    public MaxioBillingClient(HttpClient httpClient, IOptions<MaxioOptions> options)
    {
        _httpClient = httpClient;
        _options = options.Value;

        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw new MaxioConfigurationException(
                "Maxio:ApiKey is not configured. Provide it through user-secrets or configuration.");
        }

        if (string.IsNullOrWhiteSpace(_options.BaseUrl) && string.IsNullOrWhiteSpace(_options.Subdomain))
        {
            throw new MaxioConfigurationException(
                "Either Maxio:BaseUrl or Maxio:Subdomain must be configured.");
        }

        _httpClient.Timeout = TimeSpan.FromSeconds(30);
        _httpClient.BaseAddress = ResolveBaseAddress(_options);
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:x")));
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    private static Uri ResolveBaseAddress(MaxioOptions options)
    {
        var baseUrl = !string.IsNullOrWhiteSpace(options.BaseUrl)
            ? options.BaseUrl!.Trim()
            : $"https://{options.Subdomain.Trim()}.chargify.com";

        return new Uri(baseUrl.TrimEnd('/') + "/", UriKind.Absolute);
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsForFamilyAsync(
        string productFamilyHandle,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(productFamilyHandle))
        {
            throw new MaxioConfigurationException(
                "Maxio:ProductFamilyHandle is not configured. Provide it through user-secrets or configuration.");
        }

        var familySegment = $"handle:{Uri.EscapeDataString(productFamilyHandle.Trim())}";
        var json = await SendAndReadAsync(
            HttpMethod.Get,
            $"product_families/{familySegment}/products.json?include_archived=false",
            null,
            cancellationToken);

        return UnwrapList<MaxioProduct>(json, "product");
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(
        string reference,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var json = await SendAndReadAsync(
                HttpMethod.Get,
                $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
                null,
                cancellationToken);

            return Unwrap<MaxioCustomer>(json, "customer");
        }
        catch (MaxioApiException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(
        CreateMaxioCustomerRequest request,
        CancellationToken cancellationToken = default)
    {
        var payload = new CustomerEnvelope
        {
            Customer = new CustomerPayload
            {
                FirstName = request.FirstName,
                LastName = request.LastName,
                Email = request.Email,
                Reference = request.Reference
            }
        };

        var json = await SendAndReadAsync(HttpMethod.Post, "customers.json", payload, cancellationToken);
        return Unwrap<MaxioCustomer>(json, "customer");
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(
        string reference,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var json = await SendAndReadAsync(
                HttpMethod.Get,
                $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}",
                null,
                cancellationToken);

            return Unwrap<MaxioSubscription>(json, "subscription");
        }
        catch (MaxioApiException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(
        long customerId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var json = await SendAndReadAsync(
                HttpMethod.Get,
                $"customers/{customerId}/subscriptions.json",
                null,
                cancellationToken);

            return UnwrapList<MaxioSubscription>(json, "subscription");
        }
        catch (MaxioApiException ex) when (ex.StatusCode == 404)
        {
            return Array.Empty<MaxioSubscription>();
        }
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        CreateMaxioSubscriptionRequest request,
        CancellationToken cancellationToken = default)
    {
        var payload = new SubscriptionEnvelope
        {
            Subscription = new SubscriptionPayload
            {
                ProductHandle = request.ProductHandle,
                CustomerId = request.CustomerId,
                Reference = request.Reference,
                PaymentCollectionMethod = request.PaymentCollectionMethod
            }
        };

        var json = await SendAndReadAsync(HttpMethod.Post, "subscriptions.json", payload, cancellationToken);
        return Unwrap<MaxioSubscription>(json, "subscription");
    }

    private async Task<string> SendAndReadAsync(
        HttpMethod method,
        string relativeUrl,
        object? body,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, relativeUrl);

        if (body is not null)
        {
            var json = JsonSerializer.Serialize(body, JsonOptions);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw BuildException(response, content);
        }

        return content;
    }

    private static T Unwrap<T>(string json, string wrapperProperty)
    {
        using var document = JsonDocument.Parse(json);
        return Unwrap<T>(document.RootElement, wrapperProperty);
    }

    private static T Unwrap<T>(JsonElement element, string wrapperProperty)
    {
        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(wrapperProperty, out var inner) &&
            inner.ValueKind == JsonValueKind.Object)
        {
            return inner.Deserialize<T>(JsonOptions)
                ?? throw new MaxioApiException(502, $"Maxio returned an empty '{wrapperProperty}' object.");
        }

        return element.Deserialize<T>(JsonOptions)
            ?? throw new MaxioApiException(502, "Maxio returned an empty response.");
    }

    private static IReadOnlyList<T> UnwrapList<T>(string json, string wrapperProperty)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<T>();
        }

        var items = new List<T>();
        foreach (var element in document.RootElement.EnumerateArray())
        {
            items.Add(Unwrap<T>(element, wrapperProperty));
        }

        return items;
    }

    private static MaxioApiException BuildException(HttpResponseMessage response, string content)
    {
        var errors = new List<string>();
        if (!string.IsNullOrWhiteSpace(content))
        {
            try
            {
                using var document = JsonDocument.Parse(content);
                ExtractErrors(document.RootElement, errors);
            }
            catch (JsonException)
            {
                // Non-JSON error bodies are included in the message below.
            }
        }

        var message = errors.Count > 0
            ? string.Join(" ", errors)
            : $"Maxio API request failed with status {(int)response.StatusCode} ({response.ReasonPhrase}).";

        return new MaxioApiException((int)response.StatusCode, message, errors, content);
    }

    private static void ExtractErrors(JsonElement root, List<string> errors)
    {
        switch (root.ValueKind)
        {
            case JsonValueKind.Object:
                if (root.TryGetProperty("errors", out var errorsElement))
                {
                    ExtractErrors(errorsElement, errors);
                }
                else if (root.TryGetProperty("error", out var errorElement))
                {
                    ExtractErrors(errorElement, errors);
                }
                else if (root.TryGetProperty("message", out var messageElement))
                {
                    ExtractErrors(messageElement, errors);
                }
                else
                {
                    foreach (var property in root.EnumerateObject())
                    {
                        if (property.Value.ValueKind == JsonValueKind.String)
                        {
                            errors.Add($"{property.Name}: {property.Value.GetString()}");
                        }
                        else if (property.Value.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var item in property.Value.EnumerateArray())
                            {
                                if (item.ValueKind == JsonValueKind.String)
                                {
                                    errors.Add($"{property.Name}: {item.GetString()}");
                                }
                            }
                        }
                        else if (property.Value.ValueKind == JsonValueKind.Object)
                        {
                            ExtractErrors(property.Value, errors);
                        }
                    }
                }

                break;
            case JsonValueKind.Array:
                foreach (var item in root.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var value = item.GetString();
                        if (!string.IsNullOrWhiteSpace(value))
                        {
                            errors.Add(value!);
                        }
                    }
                    else
                    {
                        ExtractErrors(item, errors);
                    }
                }

                break;
            case JsonValueKind.String:
                var text = root.GetString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    errors.Add(text!);
                }

                break;
        }
    }

    private sealed class CustomerEnvelope
    {
        [JsonPropertyName("customer")]
        public CustomerPayload Customer { get; set; } = new();
    }

    private sealed class CustomerPayload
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

    private sealed class SubscriptionEnvelope
    {
        [JsonPropertyName("subscription")]
        public SubscriptionPayload Subscription { get; set; } = new();
    }

    private sealed class SubscriptionPayload
    {
        [JsonPropertyName("product_handle")]
        public string ProductHandle { get; set; } = string.Empty;

        [JsonPropertyName("customer_id")]
        public long CustomerId { get; set; }

        [JsonPropertyName("reference")]
        public string Reference { get; set; } = string.Empty;

        [JsonPropertyName("payment_collection_method")]
        public string PaymentCollectionMethod { get; set; } = "remittance";
    }
}
