using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioApiClient
{
    private const int PageSize = 200;
    private const int MaxPages = 1000;

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    public MaxioApiClient(HttpClient httpClient, IOptions<MaxioOptions> options)
    {
        _httpClient = httpClient;
        _options = options.Value;
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken = default)
    {
        var results = new List<MaxioProduct>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var pageItems = await GetAsync<List<MaxioProductResponse>>(
                $"products.json?per_page={PageSize}&page={page}", cancellationToken);

            if (pageItems is null || pageItems.Count == 0)
            {
                break;
            }

            results.AddRange(pageItems
                .Where(item => item.Product is not null)
                .Select(item => item.Product!));

            if (pageItems.Count < PageSize)
            {
                break;
            }
        }

        return results;
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var encodedReference = Uri.EscapeDataString(reference);
        using var response = await SendAsync(
            HttpMethod.Get,
            $"customers/lookup.json?reference={encodedReference}",
            null,
            cancellationToken);

        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var result = Deserialize<MaxioCustomerResponse>(body);
        return result?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken = default)
    {
        var request = new MaxioCreateCustomerRequest { Customer = customer };
        using var response = await SendAsync(
            HttpMethod.Post,
            "customers.json",
            request,
            cancellationToken);

        await EnsureSuccessAsync(response, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var result = Deserialize<MaxioCustomerResponse>(body);
        return result?.Customer ?? throw new MaxioApiException((int)response.StatusCode, "Maxio returned an empty customer response.", body);
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListSubscriptionsForCustomerAsync(int customerId, CancellationToken cancellationToken = default)
    {
        var results = new List<MaxioSubscription>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var pageItems = await GetAsync<List<MaxioSubscriptionResponse>>(
                $"subscriptions.json?customer_id={customerId}&per_page={PageSize}&page={page}",
                cancellationToken);

            if (pageItems is null || pageItems.Count == 0)
            {
                break;
            }

            results.AddRange(pageItems
                .Where(item => item.Subscription is not null)
                .Select(item => item.Subscription!));

            if (pageItems.Count < PageSize)
            {
                break;
            }
        }

        return results;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        string productHandle,
        int customerId,
        CancellationToken cancellationToken = default)
    {
        var request = new MaxioCreateSubscriptionRequest
        {
            Subscription = new MaxioCreateSubscription
            {
                ProductHandle = productHandle,
                CustomerId = customerId,
                PaymentCollectionMethod = "remittance"
            }
        };

        using var response = await SendAsync(
            HttpMethod.Post,
            "subscriptions.json",
            request,
            cancellationToken);

        await EnsureSuccessAsync(response, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var result = Deserialize<MaxioSubscriptionResponse>(body);
        return result?.Subscription ?? throw new MaxioApiException((int)response.StatusCode, "Maxio returned an empty subscription response.", body);
    }

    private async Task<T?> GetAsync<T>(string relativePath, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, relativePath, null, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        return Deserialize<T>(body);
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string relativePath,
        object? payload,
        CancellationToken cancellationToken)
    {
        var baseUrl = _options.GetBaseUrl();
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new InvalidOperationException("Maxio billing is not configured: set Maxio:BaseUrl or Maxio:Subdomain.");
        }

        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw new InvalidOperationException("Maxio billing is not configured: set Maxio:ApiKey.");
        }

        var uri = new Uri($"{baseUrl}/{relativePath.TrimStart('/')}");
        using var request = new HttpRequestMessage(method, uri);
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.ApiKey}:x"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (payload is not null)
        {
            var json = JsonSerializer.Serialize(payload, _jsonOptions);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        return await _httpClient.SendAsync(request, cancellationToken);
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var message = ExtractErrorMessage(body);
        if (string.IsNullOrWhiteSpace(message))
        {
            message = $"Maxio API request failed with status {(int)response.StatusCode} ({response.ReasonPhrase}).";
        }

        throw new MaxioApiException((int)response.StatusCode, message, body);
    }

    private T? Deserialize<T>(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return default;
        }

        return JsonSerializer.Deserialize<T>(body, _jsonOptions);
    }

    private static string ExtractErrorMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return string.Empty;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var messages = new List<string>();
            CollectErrorMessages(document.RootElement, messages);
            return string.Join(" ", messages.Distinct(StringComparer.Ordinal));
        }
        catch (JsonException)
        {
            return body.Trim();
        }
    }

    private static void CollectErrorMessages(JsonElement element, List<string> messages)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                var value = element.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    messages.Add(value);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    CollectErrorMessages(item, messages);
                }
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.NameEquals("errors") || property.Value.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
                    {
                        CollectErrorMessages(property.Value, messages);
                    }
                    else if (property.Value.ValueKind == JsonValueKind.String)
                    {
                        var propertyMessage = property.Value.GetString();
                        if (!string.IsNullOrWhiteSpace(propertyMessage))
                        {
                            messages.Add($"{property.Name}: {propertyMessage}");
                        }
                    }
                }
                break;
        }
    }
}



