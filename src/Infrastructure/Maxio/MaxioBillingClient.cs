using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// HttpClient-based implementation of <see cref="IMaxioBillingClient"/>.
/// Authenticates with HTTP Basic auth using the Billing API key as the username and "X" as the password,
/// as specified by the Maxio Billing API.
/// </summary>
public class MaxioBillingClient : IMaxioBillingClient
{
    private const string JsonContentType = "application/json";

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _httpClient;
    private readonly MaxioSettings _settings;

    public MaxioBillingClient(HttpClient httpClient, IOptions<MaxioSettings> settings)
    {
        _settings = settings.Value;
        if (string.IsNullOrWhiteSpace(_settings.ApiKey))
        {
            throw new InvalidOperationException(
                $"Maxio integration is not configured: set '{MaxioSettings.SectionName}:ApiKey'.");
        }

        _httpClient = httpClient;
        _httpClient.BaseAddress = _settings.ResolveBaseUrl();

        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_settings.ApiKey}:X"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue(JsonContentType));
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(
            new HttpRequestMessage(HttpMethod.Get, $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}"),
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        var body = await ReadBodyAsync(response, cancellationToken);
        var payload = Deserialize<MaxioCustomerResponse>(body);
        return payload?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerRequest customer, CancellationToken cancellationToken = default)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "customers.json")
        {
            Content = CreateJsonContent(new { customer })
        };

        var response = await SendAsync(request, cancellationToken);
        var body = await ReadBodyAsync(response, cancellationToken);
        var payload = Deserialize<MaxioCustomerResponse>(body);

        return payload?.Customer ?? throw new MaxioApiException(response.StatusCode,
            "The Maxio API returned an unexpected response while creating the customer.");
    }

    public async Task<IReadOnlyList<MaxioPlan>> ListPlansAsync(string productFamilyHandle, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(
            new HttpRequestMessage(HttpMethod.Get,
                $"product_families/handle:{Uri.EscapeDataString(productFamilyHandle)}/products.json?per_page=200"),
            cancellationToken);

        var body = await ReadBodyAsync(response, cancellationToken);
        return ReadList<MaxioPlan>(body, "product")
            .Where(plan => plan.ArchivedAt is null)
            .ToList();
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(
            new HttpRequestMessage(HttpMethod.Get, $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}"),
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        var body = await ReadBodyAsync(response, cancellationToken);
        var payload = Deserialize<MaxioSubscriptionResponse>(body);
        return payload?.Subscription;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionRequest subscription, CancellationToken cancellationToken = default)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "subscriptions.json")
        {
            Content = CreateJsonContent(new { subscription })
        };

        var response = await SendAsync(request, cancellationToken);
        var body = await ReadBodyAsync(response, cancellationToken);
        var payload = Deserialize<MaxioSubscriptionResponse>(body);

        return payload?.Subscription ?? throw new MaxioApiException(response.StatusCode,
            "The Maxio API returned an unexpected response while creating the subscription.");
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(
            new HttpRequestMessage(HttpMethod.Get, $"customers/{customerId}/subscriptions.json?per_page=200"),
            cancellationToken);

        var body = await ReadBodyAsync(response, cancellationToken);
        return ReadList<MaxioSubscription>(body, "subscription").ToList();
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            return await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new MaxioApiException(HttpStatusCode.BadGateway,
                $"Could not reach the Maxio API at '{_httpClient.BaseAddress}': {ex.Message}");
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioApiException(HttpStatusCode.GatewayTimeout,
                $"The request to the Maxio API timed out: {ex.Message}");
        }
    }

    private async Task<string> ReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new MaxioApiException(response.StatusCode, MaxioApiException.ExtractErrorMessage(body));
        }

        return body;
    }

    private static HttpContent CreateJsonContent(object payload)
    {
        return new StringContent(JsonSerializer.Serialize(payload, SerializerOptions), Encoding.UTF8, JsonContentType);
    }

    private static T? Deserialize<T>(string json) where T : class
    {
        return string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<T>(json, SerializerOptions);
    }

    /// <summary>
    /// Reads a JSON array response whose items are either wrapped in a named property
    /// (e.g. [ { "product": { ... } } ]) or are the objects themselves.
    /// </summary>
    private static IEnumerable<T> ReadList<T>(string json, string itemName) where T : class
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Array.Empty<T>();
        }

        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<T>();
        }

        var results = new List<T>();
        foreach (var element in document.RootElement.EnumerateArray())
        {
            var target = element;
            if (element.ValueKind == JsonValueKind.Object &&
                element.TryGetProperty(itemName, out var wrapped) &&
                wrapped.ValueKind == JsonValueKind.Object)
            {
                target = wrapped;
            }

            var item = target.Deserialize<T>(SerializerOptions);
            if (item is not null)
            {
                results.Add(item);
            }
        }

        return results;
    }
}