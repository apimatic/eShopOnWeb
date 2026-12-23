using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Thin typed client over the Maxio Advanced Billing REST API. Failures surface as <see cref="MaxioApiException"/>.
/// </summary>
internal class MaxioClient
{
    private const int PageSize = 200; // Maxio's maximum

    private static readonly JsonSerializerOptions _json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _http;
    private readonly IOptions<MaxioOptions> _options;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _http = http;
        _options = options;
        _logger = logger;
    }

    public async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken) =>
        (await SendAsync<MaxioSiteEnvelope>(HttpMethod.Get, "/site.json", null, null, cancellationToken)).Site
        ?? throw Unusable("/site.json");

    /// <summary>Lists the family's products, or returns null when the site has no such family.</summary>
    public async Task<IReadOnlyList<MaxioProduct>?> ListProductsAsync(string familyHandle, CancellationToken cancellationToken)
    {
        try
        {
            var envelopes = await ListAllAsync<MaxioProductEnvelope>(
                $"/product_families/handle:{Uri.EscapeDataString(familyHandle)}/products.json", cancellationToken);
            return envelopes.Select(e => e.Product).OfType<MaxioProduct>().ToList();
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        const string path = "/customers/lookup.json";
        try
        {
            var envelope = await SendAsync<MaxioCustomerEnvelope>(
                HttpMethod.Get, path, $"reference={Uri.EscapeDataString(reference)}", null, cancellationToken);
            return envelope.Customer ?? throw Unusable(path);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(CreateCustomer customer, CancellationToken cancellationToken)
    {
        const string path = "/customers.json";
        var envelope = await SendAsync<MaxioCustomerEnvelope>(
            HttpMethod.Post, path, null, new CreateCustomerRequest(customer), cancellationToken);
        return envelope.Customer ?? throw Unusable(path);
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var envelopes = await ListAllAsync<MaxioSubscriptionEnvelope>($"/customers/{customerId}/subscriptions.json", cancellationToken);
        return envelopes.Select(e => e.Subscription).OfType<MaxioSubscription>().ToList();
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(CreateSubscription subscription, CancellationToken cancellationToken)
    {
        const string path = "/subscriptions.json";
        var envelope = await SendAsync<MaxioSubscriptionEnvelope>(
            HttpMethod.Post, path, null, new CreateSubscriptionRequest(subscription), cancellationToken);
        return envelope.Subscription ?? throw Unusable(path);
    }

    private async Task<List<T>> ListAllAsync<T>(string path, CancellationToken cancellationToken)
    {
        var items = new List<T>();
        for (var page = 1; ; page++)
        {
            var batch = await SendAsync<List<T>>(HttpMethod.Get, path, $"page={page}&per_page={PageSize}", null, cancellationToken);
            items.AddRange(batch);
            if (batch.Count < PageSize)
            {
                return items;
            }
        }
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, string? query, object? body, CancellationToken cancellationToken)
    {
        var options = _options.Value;
        var uri = options.GetBaseAddress() + path + (query is null ? string.Empty : "?" + query);

        using var request = new HttpRequestMessage(method, uri);
        // HTTP Basic: the API key is the user name and the password is a literal placeholder.
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: _json);
        }

        var stopwatch = Stopwatch.StartNew();
        try
        {
            using var response = await _http.SendAsync(request, cancellationToken);

            // Query strings are never logged: they carry the user's reference.
            _logger.LogDebug("Maxio {Method} {Path} returned {StatusCode} in {ElapsedMs} ms",
                method, path, (int)response.StatusCode, stopwatch.ElapsedMilliseconds);

            if (!response.IsSuccessStatusCode)
            {
                throw await CreateExceptionAsync(method, path, response, cancellationToken);
            }

            return await response.Content.ReadFromJsonAsync<T>(_json, cancellationToken) ?? throw Unusable(path);
        }
        catch (JsonException ex)
        {
            throw Unusable(path, ex);
        }
        catch (HttpRequestException ex)
        {
            throw new MaxioApiException($"Maxio {method} {path} failed: {ex.Message}", null, ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioApiException($"Maxio {method} {path} timed out after {stopwatch.ElapsedMilliseconds} ms", null, ex);
        }
    }

    private static async Task<MaxioApiException> CreateExceptionAsync(
        HttpMethod method, string path, HttpResponseMessage response, CancellationToken cancellationToken)
    {
        const int maxLength = 500;
        var detail = await response.Content.ReadAsStringAsync(cancellationToken);
        if (detail.Length > maxLength)
        {
            detail = detail[..maxLength] + "...";
        }

        var retryAfter = response.Headers.RetryAfter;
        return new MaxioApiException($"Maxio {method} {path} returned {(int)response.StatusCode}: {detail}", response.StatusCode)
        {
            RetryAfter = retryAfter?.Delta ?? (retryAfter?.Date - DateTimeOffset.UtcNow)
        };
    }

    private static MaxioApiException Unusable(string path, Exception? innerException = null) =>
        new($"Maxio {path} returned a success response this integration cannot read", HttpStatusCode.OK, innerException);
}
