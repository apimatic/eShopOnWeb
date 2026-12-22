using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// <see cref="IMaxioBillingClient"/> implementation over the Maxio Billing API.
/// Authentication is HTTP Basic with the API key as username and "X" as password
/// (per the Billing API authentication docs). Never log the API key or the auth header.
/// </summary>
public class MaxioBillingClient : IMaxioBillingClient
{
    public const string HttpClientName = "Maxio";

    private const int MaxPerPage = 200;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Converters = { new MaxioDateTimeOffsetConverter() }
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioBillingClient> _logger;
    private readonly AuthenticationHeaderValue _authHeader;

    public MaxioBillingClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioBillingClient> logger)
    {
        _options = options.Value;
        _logger = logger;

        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw new InvalidOperationException(
                "Maxio configuration is incomplete: set Maxio:ApiKey " +
                "(populated from the MAXIO_API_KEY environment variable via .NET user-secrets).");
        }

        _httpClient = httpClient;
        _httpClient.BaseAddress = new Uri(_options.ResolveBaseUrl());
        _authHeader = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.ApiKey}:X")));
    }

    public async Task<IReadOnlyList<MaxioProduct>> GetProductsAsync(string productFamilyIdOrHandle, CancellationToken cancellationToken = default)
    {
        var path = $"product_families/{EncodePathSegment(productFamilyIdOrHandle)}/products.json?per_page={MaxPerPage}";
        var products = await GetAsync<List<MaxioProductEnvelope>>(path, cancellationToken);

        var result = new List<MaxioProduct>();
        foreach (var envelope in products)
        {
            if (envelope?.Product is { } product)
            {
                result.Add(product);
            }
        }

        return result;
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";

        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var response = await SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        var body = await ReadBodyAsync(response, cancellationToken);
        EnsureSuccess(response, body, path);

        var envelope = JsonSerializer.Deserialize<MaxioCustomerEnvelope>(body, JsonOptions);
        return envelope?.Customer
            ?? throw new MaxioApiException(response.StatusCode, new[] { "Customer lookup returned an empty body." }, body);
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerCreate customer, CancellationToken cancellationToken = default)
    {
        var payload = new MaxioCustomerCreateRequest { Customer = customer };
        var body = await PostAsync("customers.json", payload, cancellationToken);

        var envelope = JsonSerializer.Deserialize<MaxioCustomerEnvelope>(body, JsonOptions);
        return envelope?.Customer
            ?? throw new MaxioApiException(HttpStatusCode.OK, new[] { "Create customer returned an empty body." }, body);
    }

    public async Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var path = $"customers/{customerId}/subscriptions.json?per_page={MaxPerPage}";
        var envelopes = await GetAsync<List<MaxioSubscriptionEnvelope>>(path, cancellationToken);

        var result = new List<MaxioSubscription>();
        foreach (var envelope in envelopes)
        {
            if (envelope?.Subscription is { } subscription)
            {
                result.Add(subscription);
            }
        }

        return result;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionCreate subscription, CancellationToken cancellationToken = default)
    {
        var payload = new MaxioSubscriptionCreateRequest { Subscription = subscription };
        var body = await PostAsync("subscriptions.json", payload, cancellationToken);

        var envelope = JsonSerializer.Deserialize<MaxioSubscriptionEnvelope>(body, JsonOptions);
        return envelope?.Subscription
            ?? throw new MaxioApiException(HttpStatusCode.OK, new[] { "Create subscription returned an empty body." }, body);
    }

    private async Task<T> GetAsync<T>(string path, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var response = await SendAsync(request, cancellationToken);
        var body = await ReadBodyAsync(response, cancellationToken);
        EnsureSuccess(response, body, path);
        return Deserialize<T>(body, path);
    }

    private async Task<string> PostAsync<TPayload>(string path, TPayload payload, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json")
        };

        using var response = await SendAsync(request, cancellationToken);
        var body = await ReadBodyAsync(response, cancellationToken);
        EnsureSuccess(response, body, path);
        return body;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Headers.Authorization = _authHeader;
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        try
        {
            return await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "Maxio API request to {Path} failed at the transport level.", request.RequestUri?.AbsolutePath);
            throw;
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Maxio API request to {Path} timed out.", request.RequestUri?.AbsolutePath);
            throw;
        }
    }

    private static async Task<string> ReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        return response.Content is null
            ? string.Empty
            : await response.Content.ReadAsStringAsync(cancellationToken);
    }

    private void EnsureSuccess(HttpResponseMessage response, string body, string path)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var errors = ParseErrors(body);
        _logger.LogWarning("Maxio API returned {StatusCode} for {Path}: {Errors}",
            (int)response.StatusCode, path, string.Join("; ", errors));

        throw new MaxioApiException(response.StatusCode, errors, body);
    }

    private static List<string> ParseErrors(string body)
    {
        var errors = new List<string>();

        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                var errorList = JsonSerializer.Deserialize<MaxioErrorList>(body, JsonOptions);
                if (errorList?.Errors is { Count: > 0 })
                {
                    errors.AddRange(errorList.Errors);
                }
            }
            catch (JsonException)
            {
                // Non-JSON error body; fall through to the raw body snippet below.
            }
        }

        if (errors.Count == 0 && !string.IsNullOrWhiteSpace(body))
        {
            var snippet = body.Length > 500 ? body.Substring(0, 500) : body;
            errors.Add(snippet);
        }

        return errors;
    }

    private static T Deserialize<T>(string body, string path)
    {
        try
        {
            var value = JsonSerializer.Deserialize<T>(body, JsonOptions);
            return value ?? throw new InvalidOperationException($"Maxio API returned an empty body for {path}.");
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Failed to deserialize the Maxio API response for {path}.", ex);
        }
    }

    /// <summary>
    /// Encodes a product family identifier that may be numeric or in "handle:{handle}" form,
    /// preserving the "handle:" prefix required by the Billing API.
    /// </summary>
    private static string EncodePathSegment(string productFamilyIdOrHandle)
    {
        const string handlePrefix = "handle:";
        return productFamilyIdOrHandle.StartsWith(handlePrefix, StringComparison.OrdinalIgnoreCase)
            ? handlePrefix + Uri.EscapeDataString(productFamilyIdOrHandle.Substring(handlePrefix.Length))
            : Uri.EscapeDataString(productFamilyIdOrHandle);
    }
}