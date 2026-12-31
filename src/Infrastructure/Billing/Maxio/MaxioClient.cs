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
/// Thin typed client over the Maxio Advanced Billing REST API. Failures surface as <see cref="MaxioApiException"/>.
/// Reads are retried on transient failures; writes never are, because only the caller knows how to reconcile them.
/// </summary>
internal class MaxioClient
{
    private const int PageSize = 200; // Maxio's maximum
    private const int MaxReadAttempts = 3;

    private static readonly TimeSpan _readTimeout = TimeSpan.FromSeconds(15);
    // Creating a subscription can involve a payment gateway, so it is given longer.
    private static readonly TimeSpan _writeTimeout = TimeSpan.FromSeconds(60);

    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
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

    public async Task<MaxioSite> ReadSiteAsync(CancellationToken cancellationToken) =>
        (await GetAsync<MaxioSiteEnvelope>("read site", "site.json", cancellationToken)).Site;

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(string productFamilyHandle, CancellationToken cancellationToken)
    {
        var path = $"product_families/handle:{Uri.EscapeDataString(productFamilyHandle)}/products.json";
        var items = await GetAllPagesAsync<MaxioProductEnvelope>("list products", path, item => item.Product.Id, cancellationToken);
        return items.Select(item => item.Product).ToList();
    }

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken) =>
        (await FindAsync<MaxioCustomerEnvelope>("find customer",
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken))?.Customer;

    public async Task<MaxioCustomer> CreateCustomerAsync(CreateCustomer customer, string uniquenessToken, CancellationToken cancellationToken) =>
        (await PostAsync<CreateCustomerRequest, MaxioCustomerEnvelope>("create customer", "customers.json",
            new CreateCustomerRequest(customer, uniquenessToken), cancellationToken)).Customer;

    public async Task<IReadOnlyList<MaxioSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var items = await GetAllPagesAsync<MaxioSubscriptionEnvelope>("list customer subscriptions",
            $"customers/{customerId}/subscriptions.json", item => item.Subscription.Id, cancellationToken);
        return items.Select(item => item.Subscription).ToList();
    }

    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken) =>
        (await FindAsync<MaxioSubscriptionEnvelope>("find subscription",
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken))?.Subscription;

    public async Task<MaxioSubscription> CreateSubscriptionAsync(CreateSubscription subscription, string uniquenessToken, CancellationToken cancellationToken) =>
        (await PostAsync<CreateSubscriptionRequest, MaxioSubscriptionEnvelope>("create subscription", "subscriptions.json",
            new CreateSubscriptionRequest(subscription, uniquenessToken), cancellationToken)).Subscription;

    private async Task<List<T>> GetAllPagesAsync<T>(string operation, string path, Func<T, long> getId, CancellationToken cancellationToken)
    {
        var results = new List<T>();
        var seen = new HashSet<long>();

        for (var page = 1; ; page++)
        {
            var items = await GetAsync<List<T>>(operation, $"{path}?page={page}&per_page={PageSize}", cancellationToken);
            var newItems = items.Where(item => seen.Add(getId(item))).ToList();
            results.AddRange(newItems);

            // The second condition stops us looping forever should an endpoint ignore paging.
            if (items.Count < PageSize || newItems.Count == 0)
            {
                return results;
            }
        }
    }

    private async Task<T?> FindAsync<T>(string operation, string path, CancellationToken cancellationToken) where T : class
    {
        try
        {
            return await GetAsync<T>(operation, path, cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<T> GetAsync<T>(string operation, string path, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await SendAsync<T>(operation, HttpMethod.Get, path, content: null, _readTimeout, cancellationToken);
            }
            // 429 is deliberately not retried: Maxio asks for a pause of minutes, longer than a shopper's request can wait.
            catch (MaxioApiException ex) when (ex.IsTransient && attempt < MaxReadAttempts)
            {
                _logger.LogWarning("Attempt {Attempt} of Maxio {Operation} failed, retrying: {Reason}", attempt, operation, ex.Message);
                await Task.Delay(TimeSpan.FromMilliseconds(200 * Math.Pow(3, attempt - 1) + Random.Shared.Next(100)), cancellationToken);
            }
        }
    }

    private Task<TResponse> PostAsync<TRequest, TResponse>(string operation, string path, TRequest body, CancellationToken cancellationToken) =>
        SendAsync<TResponse>(operation, HttpMethod.Post, path, JsonContent.Create(body, options: _json), _writeTimeout, cancellationToken);

    private async Task<T> SendAsync<T>(string operation, HttpMethod method, string path, HttpContent? content, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var options = _options.Value;

        using var request = new HttpRequestMessage(method, $"{options.GetApiBaseAddress().TrimEnd('/')}/{path}") { Content = content };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        // HTTP Basic: the API key is the user name, and the password is the literal "X".
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey}:X")));

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);

        try
        {
            using var response = await _httpClient.SendAsync(request, timeoutSource.Token);

            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync(timeoutSource.Token);
                throw new MaxioApiException(operation, response.StatusCode, ParseErrors(errorBody));
            }

            return await response.Content.ReadFromJsonAsync<T>(_json, timeoutSource.Token)
                ?? throw new JsonException("The response body was null.");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException ||
                                   (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            var reason = ex is OperationCanceledException ? $"timed out after {timeout.TotalSeconds:0}s" : ex.Message;
            throw new MaxioApiException(operation, statusCode: null, new[] { reason }, ex);
        }
    }

    /// <summary>Maxio reports <c>errors</c> as an array of strings, or as an object of field → message(s).</summary>
    private static IReadOnlyList<string> ParseErrors(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("errors", out var errors)
                ? Flatten(errors).ToList()
                : Array.Empty<string>();
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }

        static IEnumerable<string> Flatten(JsonElement element) => element.ValueKind switch
        {
            JsonValueKind.String => new[] { element.GetString()! },
            JsonValueKind.Array => element.EnumerateArray().SelectMany(Flatten),
            JsonValueKind.Object => element.EnumerateObject().SelectMany(property => Flatten(property.Value)),
            _ => Enumerable.Empty<string>()
        };
    }
}
