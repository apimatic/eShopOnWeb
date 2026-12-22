using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;

/// <summary>
/// Thin typed client for the Maxio Advanced Billing JSON API.
///
/// Contract notes (verified against developers.maxio.com and the sandbox):
/// - Authentication is HTTP Basic with the API key as the username and "X" as the password.
/// - The base address is https://{subdomain}.chargify.com unless Maxio:BaseUrl overrides it.
/// - List endpoints wrap each item under its resource name, e.g. [{"product": {...}}].
/// - Error responses carry an {"errors": [...]} array; 429 means "slow down", 409 means the
///   uniqueness_token was already used, 422 means validation failed.
/// - Maxio throttles by concurrency (max 4 concurrent calls per subdomain), so requests are
///   serialized per client instance and retried with backoff on 429.
/// </summary>
public class MaxioClient
{
    private const int MaxAttempts = 4;
    private static readonly TimeSpan[] RetryDelays =
    {
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
    };

    private readonly HttpClient _http;
    private readonly ILogger<MaxioClient> _logger;
    private readonly SemaphoreSlim _throttle = new(1, 1);

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _logger = logger;
        var maxioOptions = options.Value;
        maxioOptions.Validate();

        http.BaseAddress = new Uri(maxioOptions.ResolveBaseUrl());
        http.Timeout = TimeSpan.FromSeconds(60);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{maxioOptions.ApiKey}:X")));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http = http;
    }

    /// <summary>
    /// GET /customers/lookup.json?reference=... — returns null when no customer has the reference (404).
    /// </summary>
    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"/customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var (statusCode, body) = await SendAsync(HttpMethod.Get, path, body: null, cancellationToken);

        if (statusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        EnsureSuccess(statusCode, body, path);
        return MaxioDeserializer.DeserializeWrappedObject<MaxioCustomer>(body!, "customer")
               ?? throw new MaxioApiException(statusCode, path, new[] { "Unexpected lookup response." }, body);
    }

    /// <summary>
    /// POST /customers.json — creates a customer. The reference must be unique site-wide;
    /// a duplicate reference is rejected by Maxio with 422.
    /// </summary>
    public async Task<MaxioCustomer> CreateCustomerAsync(
        string reference,
        string? email,
        string? firstName,
        string? lastName,
        string uniquenessToken,
        CancellationToken cancellationToken)
    {
        var path = "/customers.json";
        var payload = new
        {
            customer = new
            {
                Reference = reference,
                Email = email,
                FirstName = firstName,
                LastName = lastName,
            },
            UniquenessToken = uniquenessToken,
        };

        var (statusCode, body) = await SendAsync(HttpMethod.Post, path, payload, cancellationToken);
        EnsureSuccess(statusCode, body, path);

        return MaxioDeserializer.DeserializeWrappedObject<MaxioCustomer>(body!, "customer")
               ?? throw new MaxioApiException(statusCode, path, new[] { "Unexpected create-customer response." }, body);
    }

    /// <summary>
    /// GET /product_families/handle:{handle}/products.json — all (non-archived unless requested)
    /// products of the family, paging through results.
    /// </summary>
    public async Task<List<MaxioProduct>> ListFamilyProductsAsync(
        string productFamilyHandle,
        bool includeArchived,
        CancellationToken cancellationToken)
    {
        var products = new List<MaxioProduct>();
        const int perPage = 200;
        var page = 1;

        while (true)
        {
            var path = $"/product_families/handle:{Uri.EscapeDataString(productFamilyHandle)}/products.json" +
                       $"?per_page={perPage}&page={page}";
            if (includeArchived)
            {
                path += "&include_archived=true";
            }

            var (statusCode, body) = await SendAsync(HttpMethod.Get, path, body: null, cancellationToken);
            EnsureSuccess(statusCode, body, path);

            var batch = MaxioDeserializer.DeserializeWrappedArray<MaxioProduct>(body!, "product");
            products.AddRange(batch);

            if (batch.Count < perPage)
            {
                break;
            }

            page++;
        }

        return products;
    }

    /// <summary>
    /// GET /customers/{customerId}/subscriptions.json — all subscriptions of a customer.
    /// </summary>
    public async Task<List<MaxioSubscription>> ListCustomerSubscriptionsAsync(
        long customerId,
        CancellationToken cancellationToken)
    {
        var path = $"/customers/{customerId}/subscriptions.json";
        var (statusCode, body) = await SendAsync(HttpMethod.Get, path, body: null, cancellationToken);
        EnsureSuccess(statusCode, body, path);

        return MaxioDeserializer.DeserializeWrappedArray<MaxioSubscription>(body!, "subscription");
    }

    /// <summary>
    /// POST /subscriptions.json — creates a subscription. Returns the created subscription (201).
    /// Throws MaxioApiException with IsDuplicateSubmission = true when the uniqueness_token was
    /// already used (409).
    /// </summary>
    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        long customerId,
        string productHandle,
        string paymentCollectionMethod,
        string uniquenessToken,
        CancellationToken cancellationToken)
    {
        var path = "/subscriptions.json";
        var payload = new
        {
            subscription = new
            {
                CustomerId = customerId,
                ProductHandle = productHandle,
                PaymentCollectionMethod = paymentCollectionMethod,
            },
            UniquenessToken = uniquenessToken,
        };

        var (statusCode, body) = await SendAsync(HttpMethod.Post, path, payload, cancellationToken);
        EnsureSuccess(statusCode, body, path);

        return MaxioDeserializer.DeserializeWrappedObject<MaxioSubscription>(body!, "subscription")
               ?? throw new MaxioApiException(statusCode, path, new[] { "Unexpected create-subscription response." }, body);
    }

    private async Task<(HttpStatusCode StatusCode, string? Body)> SendAsync(
        HttpMethod method,
        string path,
        object? body,
        CancellationToken cancellationToken)
    {
        string? json = body is null ? null : System.Text.Json.JsonSerializer.Serialize(body, MaxioJson.Options);

        for (var attempt = 1; ; attempt++)
        {
            // Maxio limits concurrency to 4 in-flight calls per subdomain; serialize our own calls.
            await _throttle.WaitAsync(cancellationToken);
            HttpResponseMessage response;
            try
            {
                using var request = new HttpRequestMessage(method, path);
                if (json is not null)
                {
                    request.Content = new StringContent(json, Encoding.UTF8, "application/json");
                }

                _logger.LogDebug("Maxio request {Method} {Path} (attempt {Attempt})", method.Method, path, attempt);
                response = await _http.SendAsync(request, cancellationToken);
            }
            finally
            {
                _throttle.Release();
            }

            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.StatusCode == (HttpStatusCode)429 && attempt < MaxAttempts)
            {
                var delay = GetRetryDelay(response, attempt);
                _logger.LogWarning(
                    "Maxio API throttled request {Method} {Path} (429). Retrying in {Delay}.",
                    method.Method, path, delay);
                await Task.Delay(delay, cancellationToken);
                continue;
            }

            return (response.StatusCode, responseBody);
        }
    }

    private static TimeSpan GetRetryDelay(HttpResponseMessage response, int attempt)
    {
        if (response.Headers.RetryAfter?.Delta is { } delta && delta.TotalSeconds is > 0 and <= 60)
        {
            return delta;
        }

        return RetryDelays[Math.Min(attempt - 1, RetryDelays.Length - 1)];
    }

    private void EnsureSuccess(HttpStatusCode statusCode, string? body, string path)
    {
        if (!((int)statusCode is >= 200 and <= 299))
        {
            var errors = body is not null ? MaxioDeserializer.ParseErrors(body) : new List<string>();
            _logger.LogWarning("Maxio API error {StatusCode} for {Path}: {Errors}", (int)statusCode, path, errors);
            throw new MaxioApiException(statusCode, path, errors, body);
        }
    }
}