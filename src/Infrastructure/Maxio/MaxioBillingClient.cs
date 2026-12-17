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

internal interface IMaxioBillingClient
{
    Task<IReadOnlyList<MaxioProduct>> GetProductsForFamilyAsync(string familyHandle, CancellationToken cancellationToken);
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken);
    Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken);
    Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken);
    Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscription subscription, CancellationToken cancellationToken);
}

internal sealed class MaxioBillingClient : IMaxioBillingClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly IOptionsMonitor<MaxioOptions> _options;
    private readonly ILogger<MaxioBillingClient> _logger;

    public MaxioBillingClient(
        HttpClient httpClient,
        IOptionsMonitor<MaxioOptions> options,
        ILogger<MaxioBillingClient> logger)
    {
        _httpClient = httpClient;
        _options = options;
        _logger = logger;
    }

    public async Task<IReadOnlyList<MaxioProduct>> GetProductsForFamilyAsync(string familyHandle, CancellationToken cancellationToken)
    {
        var path = $"product_families/handle:{Uri.EscapeDataString(familyHandle)}/products.json?per_page=200";
        var response = await SendAsync<List<MaxioProductEnvelope>>(HttpMethod.Get, path, null, cancellationToken) ?? new List<MaxioProductEnvelope>();
        return response
            .Where(item => item.Product != null)
            .Select(item => item.Product!)
            .ToList();
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await SendAsync<MaxioCustomerEnvelope>(HttpMethod.Get, path, null, cancellationToken, allowNotFound: true);
        return response?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken)
    {
        var request = new MaxioCreateCustomerRequest { Customer = customer };
        var response = await SendAsync<MaxioCustomerEnvelope>(HttpMethod.Post, "customers.json", request, cancellationToken);
        return response.Customer ?? throw new SubscriptionBillingException(
            "The billing provider returned an empty customer response.",
            SubscriptionBillingFailure.ProviderUnavailable);
    }

    public async Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        var path = $"customers/{customerId}/subscriptions.json";
        var response = await SendAsync<List<MaxioSubscriptionEnvelope>>(HttpMethod.Get, path, null, cancellationToken) ?? new List<MaxioSubscriptionEnvelope>();
        return response
            .Where(item => item.Subscription != null)
            .Select(item => item.Subscription!)
            .ToList();
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscription subscription, CancellationToken cancellationToken)
    {
        var request = new MaxioCreateSubscriptionRequest { Subscription = subscription };
        var response = await SendAsync<MaxioSubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json", request, cancellationToken);
        return response.Subscription ?? throw new SubscriptionBillingException(
            "The billing provider returned an empty subscription response.",
            SubscriptionBillingFailure.ProviderUnavailable);
    }

    private async Task<T> SendAsync<T>(
        HttpMethod method,
        string path,
        object? body,
        CancellationToken cancellationToken,
        bool allowNotFound = false)
    {
        var options = _options.CurrentValue;
        var baseUrl = options.ResolveBaseUrl();
        var uri = new Uri($"{baseUrl}/{path.TrimStart('/')}");

        using var request = new HttpRequestMessage(method, uri);
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey}:x"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (body != null)
        {
            var json = JsonSerializer.Serialize(body, JsonOptions);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SubscriptionBillingException(
                "The billing provider request timed out.",
                SubscriptionBillingFailure.ProviderUnavailable);
        }
        catch (HttpRequestException ex)
        {
            throw new SubscriptionBillingException(
                "The billing provider could not be reached.",
                SubscriptionBillingFailure.ProviderUnavailable,
                innerException: ex);
        }

        using (response)
        {
            var content = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                if (string.IsNullOrWhiteSpace(content))
                {
                    return default!;
                }

                try
                {
                    var result = JsonSerializer.Deserialize<T>(content, JsonOptions);
                    return result ?? default!;
                }
                catch (JsonException ex)
                {
                    throw new SubscriptionBillingException(
                        "The billing provider returned an unexpected response.",
                        SubscriptionBillingFailure.ProviderUnavailable,
                        innerException: ex);
                }
            }

            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
            {
                return default!;
            }

            var errors = ExtractErrors(content);
            var statusCode = (int)response.StatusCode;
            _logger.LogWarning(
                "Maxio API request {Method} {Path} failed with status {StatusCode}.",
                method.Method,
                path,
                statusCode);

            var failure = response.StatusCode == HttpStatusCode.UnprocessableEntity
                ? SubscriptionBillingFailure.Validation
                : SubscriptionBillingFailure.ProviderUnavailable;
            var message = errors.Count > 0
                ? string.Join(" ", errors)
                : $"The billing provider returned status {statusCode}.";

            throw new SubscriptionBillingException(message, failure, errors, statusCode);
        }
    }

    private static IReadOnlyList<string> ExtractErrors(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = JsonDocument.Parse(content);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("errors", out var errors))
            {
                if (errors.ValueKind == JsonValueKind.Array)
                {
                    return errors.EnumerateArray()
                        .Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() : item.ToString())
                        .Where(message => !string.IsNullOrWhiteSpace(message))
                        .Select(message => message!)
                        .ToList();
                }

                if (errors.ValueKind == JsonValueKind.String)
                {
                    var message = errors.GetString();
                    return string.IsNullOrWhiteSpace(message) ? Array.Empty<string>() : new[] { message };
                }

                if (errors.ValueKind == JsonValueKind.Object)
                {
                    var messages = new List<string>();
                    foreach (var property in errors.EnumerateObject())
                    {
                        if (property.Value.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var item in property.Value.EnumerateArray())
                            {
                                messages.Add($"{property.Name}: {item}");
                            }
                        }
                        else
                        {
                            messages.Add($"{property.Name}: {property.Value}");
                        }
                    }

                    return messages;
                }
            }
        }
        catch (JsonException)
        {
        }

        return new[] { content.Length > 500 ? content.Substring(0, 500) : content };
    }
}
