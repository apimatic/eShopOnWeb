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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Thin client for the Maxio Advanced Billing REST API. Register as a singleton: it caps the number of calls in flight.
/// All members throw <see cref="MaxioApiException"/> on failure.
/// </summary>
public class MaxioApiClient
{
    public const string HTTP_CLIENT_NAME = "Maxio";

    private const int PAGE_SIZE = 200;
    private const int MAX_READ_ATTEMPTS = 3;

    // Maxio allows four concurrent calls per site and queues or rejects the rest.
    private const int MAX_CONCURRENT_CALLS = 4;

    private static readonly TimeSpan _readTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan _writeTimeout = TimeSpan.FromSeconds(45);

    private static readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IOptions<MaxioOptions> _options;
    private readonly ILogger<MaxioApiClient> _logger;
    private readonly SemaphoreSlim _callSlots = new(MAX_CONCURRENT_CALLS);

    public MaxioApiClient(IHttpClientFactory httpClientFactory, IOptions<MaxioOptions> options, ILogger<MaxioApiClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _options = options;
        _logger = logger;
    }

    public async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken) =>
        (await GetAsync<MaxioSiteEnvelope>("site.json", cancellationToken) ?? throw NotFound("site")).Site;

    /// <summary>Lists the family's products that are not archived.</summary>
    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(string productFamilyHandle, CancellationToken cancellationToken)
    {
        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{Uri.EscapeDataString(productFamilyHandle)}/products.json?page={page}&per_page={PAGE_SIZE}";
            var batch = await GetAsync<List<MaxioProductEnvelope>>(path, cancellationToken)
                        ?? throw NotFound($"product family '{productFamilyHandle}'");

            products.AddRange(batch.Select(e => e.Product).Where(p => p.ArchivedAt is null));
            if (batch.Count < PAGE_SIZE)
            {
                return products;
            }
        }
    }

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken) =>
        (await GetAsync<MaxioCustomerEnvelope>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken))?.Customer;

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioNewCustomer customer, CancellationToken cancellationToken) =>
        (await PostAsync<MaxioCustomerEnvelope>("customers.json", new MaxioNewCustomerEnvelope(customer), cancellationToken)).Customer;

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken) =>
        (await GetAsync<List<MaxioSubscriptionEnvelope>>($"customers/{customerId}/subscriptions.json", cancellationToken) ?? new())
        .Select(e => e.Subscription)
        .ToList();

    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken) =>
        (await GetAsync<MaxioSubscriptionEnvelope>($"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken))?.Subscription;

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioNewSubscription subscription, CancellationToken cancellationToken) =>
        (await PostAsync<MaxioSubscriptionEnvelope>("subscriptions.json", new MaxioNewSubscriptionEnvelope(subscription), cancellationToken)).Subscription;

    /// <summary>Returns null on 404. Transient failures are retried, which is safe because reads have no side effects.</summary>
    private async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await SendAsync<T>(HttpMethod.Get, path, null, _readTimeout, cancellationToken);
            }
            catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
            catch (MaxioApiException ex) when (ex.IsTransient && attempt < MAX_READ_ATTEMPTS)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt + Random.Shared.Next(100)), cancellationToken);
            }
        }
    }

    /// <summary>Never retried here: the caller must first find out whether a failed write was applied.</summary>
    private Task<T> PostAsync<T>(string path, object body, CancellationToken cancellationToken) where T : class =>
        SendAsync<T>(HttpMethod.Post, path, body, _writeTimeout, cancellationToken);

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, TimeSpan timeout, CancellationToken cancellationToken) where T : class
    {
        var options = _options.Value;
        using var request = new HttpRequestMessage(method, new Uri(options.GetBaseAddress(), path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey}:X")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: _jsonOptions);
        }

        await _callSlots.WaitAsync(cancellationToken);
        try
        {
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(timeout);

            var client = _httpClientFactory.CreateClient(HTTP_CLIENT_NAME);
            using var response = await client.SendAsync(request, timeoutSource.Token);
            var content = await response.Content.ReadAsStringAsync(timeoutSource.Token);

            if (!response.IsSuccessStatusCode)
            {
                throw new MaxioApiException(response.StatusCode, ReadErrors(content));
            }

            return JsonSerializer.Deserialize<T>(content, _jsonOptions) ?? throw new JsonException("The response body was null.");
        }
        catch (MaxioApiException ex)
        {
            if (ex.StatusCode != HttpStatusCode.NotFound)
            {
                LogFailure(ex);
            }
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException
                                   || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            var failure = new MaxioApiException(null, new[] { ex is OperationCanceledException ? "The request timed out." : ex.Message }, ex);
            LogFailure(failure);
            throw failure;
        }
        finally
        {
            _callSlots.Release();
        }

        // The query string is left out because it can contain a shopper's e-mail address.
        void LogFailure(MaxioApiException ex) =>
            _logger.LogWarning("Maxio {Method} {Path} failed with status {StatusCode}: {Errors}",
                method, path.Split('?')[0], (int?)ex.StatusCode, string.Join("; ", ex.Errors));
    }

    private static MaxioApiException NotFound(string what) =>
        new(HttpStatusCode.NotFound, new[] { $"The {what} does not exist on the configured Maxio site." });

    /// <summary>Error bodies are {"errors": [...]}, {"errors": {"field": ...}}, plain text or empty, depending on the endpoint.</summary>
    private static IReadOnlyList<string> ReadErrors(string content)
    {
        try
        {
            using var document = JsonDocument.Parse(content);
            if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("errors", out var errors))
            {
                return errors.ValueKind switch
                {
                    JsonValueKind.Array => errors.EnumerateArray().Select(e => e.ToString()).ToList(),
                    JsonValueKind.Object => errors.EnumerateObject().Select(p => $"{p.Name}: {p.Value}").ToList(),
                    _ => new[] { errors.ToString() }
                };
            }
        }
        catch (JsonException)
        {
            // Not JSON; fall through to the raw text.
        }

        content = content.Trim();
        return content.Length == 0 ? Array.Empty<string>() : new[] { content.Length > 200 ? content[..200] : content };
    }
}
