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
using Microsoft.eShopWeb.ApplicationCore.Models.Billing;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Thin HTTP client for the Maxio Advanced Billing API. Every path, payload and
/// response shape used here comes from maxio-spec/maxio/openapi.yaml.
/// Authentication is HTTP Basic with the API key as username and "x" as the
/// password, as declared by the spec's BasicAuth security scheme.
/// </summary>
internal sealed class MaxioApiClient
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly IOptions<MaxioSettings> _settings;

    public MaxioApiClient(HttpClient httpClient, IOptions<MaxioSettings> settings)
    {
        _httpClient = httpClient;
        _settings = settings;
    }

    private MaxioSettings Settings => _settings.Value;

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(string productFamilyHandle, CancellationToken cancellationToken)
    {
        var path = $"product_families/handle:{Uri.EscapeDataString(productFamilyHandle)}/products.json";
        var envelopes = await SendAsync<List<MaxioProductEnvelope>>(CreateRequest(HttpMethod.Get, path), cancellationToken);
        return envelopes.Where(envelope => envelope.Product is not null).Select(envelope => envelope.Product!).ToList();
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        using var request = CreateRequest(HttpMethod.Get, path);
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw await BuildExceptionAsync(response, cancellationToken);
        }

        var envelope = await DeserializeAsync<MaxioCustomerEnvelope>(response, cancellationToken);
        return envelope.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(BillingCustomer customer, CancellationToken cancellationToken)
    {
        var payload = new MaxioCreateCustomerRequest
        {
            Customer = new MaxioCustomerAttributes
            {
                FirstName = customer.FirstName,
                LastName = customer.LastName,
                Email = customer.Email,
                Reference = customer.Reference
            }
        };

        var request = CreateRequest(HttpMethod.Post, "customers.json");
        request.Content = ToJsonContent(payload);
        var envelope = await SendAsync<MaxioCustomerEnvelope>(request, cancellationToken);
        return envelope.Customer ?? throw new MaxioApiException(502, "Maxio returned an empty customer response.");
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var path = $"customers/{customerId}/subscriptions.json";
        var envelopes = await SendAsync<List<MaxioSubscriptionEnvelope>>(CreateRequest(HttpMethod.Get, path), cancellationToken);
        return envelopes.Where(envelope => envelope.Subscription is not null).Select(envelope => envelope.Subscription!).ToList();
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        long customerId,
        string productHandle,
        string reference,
        CancellationToken cancellationToken)
    {
        var payload = new MaxioCreateSubscriptionRequest
        {
            Subscription = new MaxioSubscriptionAttributes
            {
                ProductHandle = productHandle,
                CustomerId = customerId,
                Reference = reference
            }
        };

        var request = CreateRequest(HttpMethod.Post, "subscriptions.json");
        request.Content = ToJsonContent(payload);
        var envelope = await SendAsync<MaxioSubscriptionEnvelope>(request, cancellationToken);
        return envelope.Subscription ?? throw new MaxioApiException(502, "Maxio returned an empty subscription response.");
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string relativePath)
    {
        var baseAddress = Settings.GetBaseAddress();
        var request = new HttpRequestMessage(method, new Uri(baseAddress, relativePath));

        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{Settings.ApiKey}:x"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    private async Task<T> SendAsync<T>(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using (request)
        using (var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
        {
            if (!response.IsSuccessStatusCode)
            {
                throw await BuildExceptionAsync(response, cancellationToken);
            }

            return await DeserializeAsync<T>(response, cancellationToken);
        }
    }

    private static async Task<T> DeserializeAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var value = await JsonSerializer.DeserializeAsync<T>(stream, SerializerOptions, cancellationToken);
        return value ?? throw new MaxioApiException((int)response.StatusCode, "Maxio returned an empty response body.");
    }

    private static StringContent ToJsonContent<T>(T value) =>
        new(JsonSerializer.Serialize(value, SerializerOptions), Encoding.UTF8, "application/json");

    private static async Task<MaxioApiException> BuildExceptionAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var detail = ExtractErrorDetail(body) ?? Truncate(body, 500) ?? response.ReasonPhrase ?? "Unknown error";
        return new MaxioApiException(
            (int)response.StatusCode,
            $"Maxio request failed with HTTP {(int)response.StatusCode} ({response.ReasonPhrase}): {detail}");
    }

    private static string? ExtractErrorDetail(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (!document.RootElement.TryGetProperty("errors", out var errors))
            {
                return null;
            }

            return errors.ValueKind switch
            {
                JsonValueKind.Array => string.Join("; ", errors.EnumerateArray().Select(ElementToText)),
                JsonValueKind.String => errors.GetString(),
                JsonValueKind.Object => string.Join("; ", errors.EnumerateObject().Select(
                    property => $"{property.Name}: {ElementToText(property.Value)}")),
                _ => null
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string ElementToText(JsonElement element) =>
        element.ValueKind switch
        {
            JsonValueKind.String => element.GetString() ?? string.Empty,
            JsonValueKind.Array => string.Join(", ", element.EnumerateArray().Select(ElementToText)),
            _ => element.ToString()
        };

    private static string? Truncate(string? value, int maxLength) =>
        string.IsNullOrWhiteSpace(value) ? null :
        value.Length <= maxLength ? value :
        value[..maxLength] + "...";
}