using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Thin client for the Maxio Advanced Billing API, following maxio-spec/maxio/openapi.yaml.
/// Failures surface as <see cref="MaxioValidationException"/> (422) or <see cref="BillingUnavailableException"/> (anything else).
/// </summary>
public class MaxioClient
{
    private const int MaxAttempts = 3;
    private const int ProductsPerPage = 200;
    private static readonly TimeSpan _maxRetryDelay = TimeSpan.FromSeconds(5);
    private static readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>Operation: readSite</summary>
    public async Task<MaxioSite> ReadSiteAsync(CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSiteResponse>("readSite", HttpMethod.Get, "site.json", null, cancellationToken);
        return Require("readSite", response?.Site);
    }

    /// <summary>Operation: listProductsForProductFamily. Archived products are excluded by default.</summary>
    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(string productFamilyHandle, CancellationToken cancellationToken)
    {
        const string operation = "listProductsForProductFamily";
        var products = new List<MaxioProduct>();

        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{Uri.EscapeDataString(productFamilyHandle)}/products.json?page={page}&per_page={ProductsPerPage}";
            var batch = Require(operation, await SendAsync<List<MaxioProductResponse>>(operation, HttpMethod.Get, path, null, cancellationToken));
            products.AddRange(batch.Select(item => item.Product));

            if (batch.Count < ProductsPerPage)
            {
                return products;
            }
        }
    }

    /// <summary>Operation: readCustomerByReference. Returns null when there is no such customer.</summary>
    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioCustomerResponse>("readCustomerByReference", HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", null, cancellationToken);
        return response?.Customer;
    }

    /// <summary>Operation: createCustomer</summary>
    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioCustomerResponse>("createCustomer", HttpMethod.Post,
            "customers.json", new MaxioCreateCustomerRequest(customer), cancellationToken);
        return Require("createCustomer", response?.Customer);
    }

    /// <summary>Operation: listCustomerSubscriptions</summary>
    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        const string operation = "listCustomerSubscriptions";
        var response = Require(operation, await SendAsync<List<MaxioSubscriptionResponse>>(operation, HttpMethod.Get,
            $"customers/{customerId}/subscriptions.json", null, cancellationToken));
        return response.Select(item => item.Subscription).OfType<MaxioSubscription>().ToList();
    }

    /// <summary>Operation: findSubscription. Returns null when there is no such subscription.</summary>
    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSubscriptionResponse>("findSubscription", HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", null, cancellationToken);
        return response?.Subscription;
    }

    /// <summary>Operation: readSubscription. Returns null when there is no such subscription.</summary>
    public async Task<MaxioSubscription?> ReadSubscriptionAsync(long id, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSubscriptionResponse>("readSubscription", HttpMethod.Get,
            $"subscriptions/{id}.json", null, cancellationToken);
        return response?.Subscription;
    }

    /// <summary>Operation: createSubscription</summary>
    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscription subscription, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSubscriptionResponse>("createSubscription", HttpMethod.Post,
            "subscriptions.json", new MaxioCreateSubscriptionRequest(subscription), cancellationToken);
        return Require("createSubscription", response?.Subscription);
    }

    /// <summary>
    /// Sends a request and reads the JSON answer; a 404 gives the default value. Transient failures are retried
    /// for reads only: a write that failed midway may have taken effect, which is for the caller to find out.
    /// </summary>
    private async Task<T?> SendAsync<T>(string operation, HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        var problem = _options.FindProblem();
        if (problem is not null)
        {
            throw new BillingUnavailableException($"Maxio is not configured: {problem}");
        }

        for (var attempt = 1; ; attempt++)
        {
            TimeSpan? retryAfter = null;
            string failure;
            Exception? cause = null;
            bool canRetry;

            try
            {
                using var request = new HttpRequestMessage(method, new Uri(_options.GetBaseAddress(), path));
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                    Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:x")));
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                if (body is not null)
                {
                    request.Content = JsonContent.Create(body, body.GetType(), options: _jsonOptions);
                }

                using var response = await _httpClient.SendAsync(request, cancellationToken);

                if (response.IsSuccessStatusCode)
                {
                    return await response.Content.ReadFromJsonAsync<T>(_jsonOptions, cancellationToken);
                }

                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return default;
                }

                if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
                {
                    throw new MaxioValidationException(ReadErrors(await response.Content.ReadAsStringAsync(cancellationToken)));
                }

                failure = $"responded with HTTP {(int)response.StatusCode}";
                retryAfter = response.Headers.RetryAfter?.Delta;
                // A rate-limited request was not processed, so it is safe to repeat whatever the method.
                canRetry = response.StatusCode == HttpStatusCode.TooManyRequests
                    || (method == HttpMethod.Get && (int)response.StatusCode >= 500);
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException
                || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                failure = ex is OperationCanceledException ? "timed out" : $"failed with {ex.GetType().Name}";
                cause = ex;
                // Not after a timeout: the shopper has already waited long enough.
                canRetry = method == HttpMethod.Get && ex is HttpRequestException;
            }

            var delay = retryAfter ?? TimeSpan.FromMilliseconds(300 * Math.Pow(2, attempt - 1) + Random.Shared.Next(200));
            if (!canRetry || attempt == MaxAttempts || delay > _maxRetryDelay)
            {
                throw new BillingUnavailableException($"Maxio {operation} {failure} (attempt {attempt}).", cause);
            }

            _logger.LogWarning("Maxio {Operation} {Failure}; retrying after attempt {Attempt}", operation, failure, attempt);
            await Task.Delay(delay, cancellationToken);
        }
    }

    private static T Require<T>(string operation, T? value) where T : class =>
        value ?? throw new BillingUnavailableException($"Maxio {operation} was not found or returned no content.");

    /// <summary>
    /// The spec describes "errors" as either a list of messages or an object keyed by field
    /// (Error-Array-Response.yaml, Customer-Error.yaml), so collect every message from either shape.
    /// </summary>
    private static IReadOnlyList<string> ReadErrors(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("errors", out var errors))
            {
                var messages = Flatten(errors, null).ToList();
                if (messages.Count > 0)
                {
                    return messages;
                }
            }
        }
        catch (JsonException)
        {
            // Not the documented error model; fall through to the generic message.
        }

        return new[] { "The billing system rejected the request." };
    }

    private static IEnumerable<string> Flatten(JsonElement element, string? field) => element.ValueKind switch
    {
        JsonValueKind.String => new[] { field is null ? element.GetString()! : $"{field}: {element.GetString()}" },
        JsonValueKind.Array => element.EnumerateArray().SelectMany(item => Flatten(item, field)),
        JsonValueKind.Object => element.EnumerateObject().SelectMany(property => Flatten(property.Value, property.Name)),
        _ => Array.Empty<string>()
    };
}
