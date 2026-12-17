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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public interface IMaxioBillingClient
{
    Task<IReadOnlyList<MaxioProduct>> ListProductFamilyProductsAsync(string productFamilyHandle, CancellationToken cancellationToken = default);
    Task<MaxioCustomer?> LookupCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);
    Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken = default);
    Task<MaxioSubscription?> LookupSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default);
    Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscription subscription, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);
}

public sealed class MaxioBillingClient : IMaxioBillingClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly IOptions<MaxioOptions> _options;
    private readonly ILogger<MaxioBillingClient> _logger;

    public MaxioBillingClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioBillingClient> logger)
    {
        _httpClient = httpClient;
        _options = options;
        _logger = logger;
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductFamilyProductsAsync(string productFamilyHandle, CancellationToken cancellationToken = default)
    {
        var familySegment = "handle:" + Uri.EscapeDataString(productFamilyHandle);
        var path = $"product_families/{familySegment}/products.json";

        var response = await SendAsync<List<MaxioProductResponse>>(
            HttpMethod.Get,
            path,
            body: null,
            notFoundIsNull: false,
            requestDescription: "list products for product family",
            cancellationToken).ConfigureAwait(false);

        return response?
            .Where(item => item.Product is not null)
            .Select(item => item.Product!)
            .ToList() ?? new List<MaxioProduct>();
    }

    public async Task<MaxioCustomer?> LookupCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await SendAsync<MaxioCustomerResponse>(
            HttpMethod.Get,
            path,
            body: null,
            notFoundIsNull: true,
            requestDescription: "lookup customer by reference",
            cancellationToken).ConfigureAwait(false);

        return response?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken = default)
    {
        var request = new MaxioCreateCustomerRequest { Customer = customer };
        var response = await SendAsync<MaxioCustomerResponse>(
            HttpMethod.Post,
            "customers.json",
            request,
            notFoundIsNull: false,
            requestDescription: "create customer",
            cancellationToken).ConfigureAwait(false);

        return response?.Customer
            ?? throw new InvalidOperationException("Maxio returned an empty response when creating a customer.");
    }

    public async Task<MaxioSubscription?> LookupSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await SendAsync<MaxioSubscriptionResponse>(
            HttpMethod.Get,
            path,
            body: null,
            notFoundIsNull: true,
            requestDescription: "lookup subscription by reference",
            cancellationToken).ConfigureAwait(false);

        return response?.Subscription;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscription subscription, CancellationToken cancellationToken = default)
    {
        var request = new MaxioCreateSubscriptionRequest { Subscription = subscription };
        var response = await SendAsync<MaxioSubscriptionResponse>(
            HttpMethod.Post,
            "subscriptions.json",
            request,
            notFoundIsNull: false,
            requestDescription: "create subscription",
            cancellationToken).ConfigureAwait(false);

        return response?.Subscription
            ?? throw new InvalidOperationException("Maxio returned an empty response when creating a subscription.");
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var path = $"customers/{customerId}/subscriptions.json";
        var response = await SendAsync<List<MaxioSubscriptionResponse>>(
            HttpMethod.Get,
            path,
            body: null,
            notFoundIsNull: false,
            requestDescription: "list customer subscriptions",
            cancellationToken).ConfigureAwait(false);

        return response?
            .Where(item => item.Subscription is not null)
            .Select(item => item.Subscription!)
            .ToList() ?? new List<MaxioSubscription>();
    }

    private async Task<T?> SendAsync<T>(
        HttpMethod method,
        string relativePath,
        object? body,
        bool notFoundIsNull,
        string requestDescription,
        CancellationToken cancellationToken)
    {
        var options = _options.Value;
        var requestUri = options.BuildUri(relativePath);
        var apiKey = options.ResolveApiKey();

        using var request = new HttpRequestMessage(method, requestUri);
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{apiKey}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (body is not null)
        {
            request.Content = new StringContent(
                JsonSerializer.Serialize(body, JsonOptions),
                Encoding.UTF8,
                "application/json");
        }

        HttpResponseMessage response;
        try
        {
            response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (HttpRequestException exception)
        {
            _logger.LogWarning(exception, "Maxio request {Method} {Path} failed due to a transport error", method, relativePath);
            throw new MaxioApiException(
                HttpStatusCode.BadGateway,
                new[] { "Unable to reach the Maxio billing service." },
                string.Empty,
                requestDescription);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio request {Method} {Path} timed out", method, relativePath);
            throw new MaxioApiException(
                HttpStatusCode.GatewayTimeout,
                new[] { "The Maxio billing service request timed out." },
                string.Empty,
                requestDescription);
        }

        using var responseScope = response;
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (notFoundIsNull && response.StatusCode == HttpStatusCode.NotFound)
        {
            return default;
        }

        if (!response.IsSuccessStatusCode)
        {
            var errors = ParseErrors(responseBody);
            _logger.LogWarning(
                "Maxio request {Method} {Path} failed with status {StatusCode}: {Errors}",
                method,
                relativePath,
                (int)response.StatusCode,
                string.Join("; ", errors));

            throw new MaxioApiException(response.StatusCode, errors, responseBody, requestDescription);
        }

        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return default;
        }

        return JsonSerializer.Deserialize<T>(responseBody, JsonOptions);
    }

    private static IReadOnlyList<string> ParseErrors(string responseBody)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return errors;
        }

        try
        {
            using var document = JsonDocument.Parse(responseBody);
            var root = document.RootElement;

            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("errors", out var errorsElement))
                {
                    CollectErrors(errorsElement, errors);
                }
                else if (root.TryGetProperty("error", out var errorElement))
                {
                    CollectErrors(errorElement, errors);
                }
                else
                {
                    CollectErrors(root, errors);
                }
            }
            else
            {
                CollectErrors(root, errors);
            }
        }
        catch (JsonException)
        {
            errors.Add(Truncate(responseBody));
        }

        if (errors.Count == 0)
        {
            errors.Add(Truncate(responseBody));
        }

        return errors;
    }

    private static void CollectErrors(JsonElement element, List<string> errors, string? prefix = null)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                var message = element.GetString();
                if (!string.IsNullOrWhiteSpace(message))
                {
                    errors.Add(prefix is null ? message : $"{prefix}: {message}");
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    CollectErrors(item, errors, prefix);
                }
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    CollectErrors(property.Value, errors, property.Name);
                }
                break;
        }
    }

    private static string Truncate(string value)
    {
        const int maxLength = 1000;
        return value.Length <= maxLength ? value : value[..maxLength];
    }
}
