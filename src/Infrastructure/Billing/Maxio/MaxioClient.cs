using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Thin client for the Maxio Advanced Billing REST API. Failures surface either as
/// <see cref="MaxioValidationException"/> (a rejected write) or <see cref="BillingUnavailableException"/>.
/// </summary>
internal class MaxioClient
{
    private const int PageSize = 200; // the maximum Maxio allows

    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly IOptions<MaxioOptions> _options;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _httpClient = httpClient;
        _options = options;
        _logger = logger;
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(string productFamilyHandle, CancellationToken cancellationToken)
    {
        var path = $"product_families/handle:{Uri.EscapeDataString(productFamilyHandle)}/products.json";
        var products = await GetAllPagesAsync<MaxioProductEnvelope>(path, cancellationToken);
        return products.Select(p => p.Product).ToList();
    }

    public async Task<MaxioSite?> GetSiteAsync(CancellationToken cancellationToken)
        => (await GetAsync<MaxioSiteEnvelope>("site.json", cancellationToken))?.Site;

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
        => (await GetAsync<MaxioCustomerEnvelope>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken))?.Customer;

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioNewCustomer customer, CancellationToken cancellationToken)
        => (await PostAsync<MaxioCustomerEnvelope>("customers.json", new MaxioCreateCustomerRequest(customer), cancellationToken)).Customer;

    public async Task<IReadOnlyList<MaxioSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var subscriptions = await GetAllPagesAsync<MaxioSubscriptionEnvelope>($"customers/{customerId}/subscriptions.json", cancellationToken);
        return subscriptions.Select(s => s.Subscription).ToList();
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioNewSubscription subscription, CancellationToken cancellationToken)
        => (await PostAsync<MaxioSubscriptionEnvelope>("subscriptions.json", new MaxioCreateSubscriptionRequest(subscription), cancellationToken)).Subscription;

    private async Task<List<T>> GetAllPagesAsync<T>(string path, CancellationToken cancellationToken)
    {
        var items = new List<T>();
        for (var page = 1; ; page++)
        {
            var batch = await GetAsync<List<T>>($"{path}?page={page}&per_page={PageSize}", cancellationToken);
            if (batch is null)
            {
                // The collection's parent does not exist, so the configured site or family is wrong.
                _logger.LogError("Maxio returned 404 Not Found for {Path}", path);
                throw new BillingUnavailableException();
            }

            items.AddRange(batch);
            if (batch.Count < PageSize)
            {
                return items;
            }
        }
    }

    private Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class
        => SendAsync<T>(HttpMethod.Get, path, null, cancellationToken);

    private async Task<T> PostAsync<T>(string path, object body, CancellationToken cancellationToken) where T : class
        => (await SendAsync<T>(HttpMethod.Post, path, body, cancellationToken))!;

    /// <returns>The deserialized response, or null when Maxio answered a GET with 404 Not Found.</returns>
    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken cancellationToken) where T : class
    {
        // Query strings carry customer references, so they are kept out of the logs.
        var resource = path.Split('?')[0];
        try
        {
            using var request = CreateRequest(method, path, body);
            using var response = await _httpClient.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.NotFound && method == HttpMethod.Get)
            {
                return null;
            }

            if (response.StatusCode == HttpStatusCode.UnprocessableEntity && method != HttpMethod.Get)
            {
                throw new MaxioValidationException(ReadErrors(await response.Content.ReadAsStringAsync(cancellationToken)));
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogError("Maxio returned {StatusCode} for {Method} {Resource}", (int)response.StatusCode, method, resource);
                throw new BillingUnavailableException();
            }

            return await response.Content.ReadFromJsonAsync<T>(_json, cancellationToken)
                ?? throw new JsonException("The response body was null.");
        }
        catch (OptionsValidationException ex)
        {
            _logger.LogError("Maxio billing is not configured: {Failures}", ex.Message);
            throw new BillingUnavailableException(ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or ExecutionRejectedException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogError(ex, "Maxio request {Method} {Resource} failed", method, resource);
            throw new BillingUnavailableException(ex);
        }
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string path, object? body)
    {
        var options = _options.Value;
        var request = new HttpRequestMessage(method, new Uri(options.GetBaseAddress(), path));

        // Maxio uses the API key as the user name; the password is ignored and conventionally "x".
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey}:x"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (body is not null)
        {
            // Buffered so that a retry can resend it.
            request.Content = new StringContent(JsonSerializer.Serialize(body, _json), Encoding.UTF8, "application/json");
        }

        return request;
    }

    private static string ReadErrors(string body)
    {
        const string fallback = "The request was rejected.";
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("errors", out var errors))
            {
                return fallback;
            }

            // Usually an array of messages, but some validations return an object keyed by field.
            return errors.ValueKind == JsonValueKind.Array
                ? string.Join("; ", errors.EnumerateArray().Select(e => e.ToString()))
                : errors.ToString();
        }
        catch (JsonException)
        {
            return fallback;
        }
    }
}
