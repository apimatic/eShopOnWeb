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
/// Thin HTTP client for the Maxio Advanced Billing endpoints used by this application.
/// Every failure surfaces as a <see cref="MaxioApiException"/>.
/// </summary>
internal class MaxioApiClient
{
    private const int PageSize = 200;

    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    // Maxio allows four concurrent calls per site and throttles beyond that, so the cap is process-wide.
    private static readonly SemaphoreSlim _concurrency = new(4);

    // Only reads are retried; repeating a write whose outcome is unknown is the caller's decision.
    private static readonly TimeSpan[] _readRetryDelays = { TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(750) };

    private readonly HttpClient _httpClient;
    private readonly IOptions<MaxioOptions> _options;
    private readonly ILogger<MaxioApiClient> _logger;

    public MaxioApiClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioApiClient> logger)
    {
        _httpClient = httpClient;
        _options = options;
        _logger = logger;
    }

    public async Task<MaxioSite> ReadSiteAsync(CancellationToken cancellationToken) =>
        Required(await GetAsync<MaxioSiteEnvelope>("site.json", cancellationToken)).Site;

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(string productFamilyHandle, CancellationToken cancellationToken)
    {
        var path = $"product_families/handle:{Uri.EscapeDataString(productFamilyHandle)}/products.json";
        var products = await ListAsync<MaxioProductEnvelope>(path, cancellationToken)
            ?? throw new MaxioApiException($"Product family '{productFamilyHandle}' does not exist on the Maxio site.", HttpStatusCode.NotFound);
        return products.Select(p => p.Product).ToList();
    }

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken) =>
        (await GetAsync<MaxioCustomerEnvelope>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken))?.Customer;

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioNewCustomer customer, CancellationToken cancellationToken) =>
        (await PostAsync<MaxioCustomerEnvelope>("customers.json", new MaxioCreateCustomerRequest(customer), cancellationToken)).Customer;

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var subscriptions = await ListAsync<MaxioSubscriptionEnvelope>($"customers/{customerId}/subscriptions.json", cancellationToken);
        return subscriptions?.Select(s => s.Subscription).ToList() ?? new List<MaxioSubscription>();
    }

    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken) =>
        (await GetAsync<MaxioSubscriptionEnvelope>($"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken))?.Subscription;

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioNewSubscription subscription, CancellationToken cancellationToken) =>
        (await PostAsync<MaxioSubscriptionEnvelope>("subscriptions.json", new MaxioCreateSubscriptionRequest(subscription), cancellationToken)).Subscription;

    /// <summary>Reads every page. Returns null if the parent resource does not exist.</summary>
    private async Task<List<T>?> ListAsync<T>(string path, CancellationToken cancellationToken)
    {
        var items = new List<T>();
        for (var page = 1; ; page++)
        {
            var batch = await GetAsync<List<T>>($"{path}?page={page}&per_page={PageSize}", cancellationToken);
            if (batch is null)
            {
                return page == 1 ? null : items;
            }

            items.AddRange(batch);
            if (batch.Count < PageSize)
            {
                return items;
            }
        }
    }

    /// <summary>Returns null on 404.</summary>
    private async Task<T?> GetAsync<T>(string pathAndQuery, CancellationToken cancellationToken) where T : class
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await SendAsync<T>(HttpMethod.Get, pathAndQuery, null, cancellationToken);
            }
            catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
            catch (MaxioApiException ex) when (ex.IsOutcomeUnknown && ex.InnerException is not OperationCanceledException && attempt < _readRetryDelays.Length)
            {
                await Task.Delay(_readRetryDelays[attempt], cancellationToken);
            }
        }
    }

    private Task<T> PostAsync<T>(string path, object body, CancellationToken cancellationToken) where T : class =>
        SendAsync<T>(HttpMethod.Post, path, body, cancellationToken);

    private async Task<T> SendAsync<T>(HttpMethod method, string pathAndQuery, object? body, CancellationToken cancellationToken) where T : class
    {
        var options = _options.Value;

        // Query strings carry customer references (usernames), so only the path is ever logged.
        var path = pathAndQuery.Split('?')[0];

        using var request = new HttpRequestMessage(method, new Uri(options.GetBaseAddress()!, pathAndQuery));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey}:x")));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: _json);
        }

        await _concurrency.WaitAsync(cancellationToken);
        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            _logger.LogInformation("Maxio {Method} {Path} responded {StatusCode}", method, path, (int)response.StatusCode);

            if (!response.IsSuccessStatusCode)
            {
                var errors = ParseErrors(await response.Content.ReadAsStringAsync(cancellationToken));
                throw new MaxioApiException(
                    $"Maxio {method} {path} failed with status {(int)response.StatusCode}. {string.Join(" ", errors)}".TrimEnd(),
                    response.StatusCode, errors, response.Headers.RetryAfter?.Delta);
            }

            return Required(await response.Content.ReadFromJsonAsync<T>(_json, cancellationToken));
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new MaxioApiException($"Maxio {method} {path} did not return a usable response: {ex.Message}", innerException: ex);
        }
        finally
        {
            _concurrency.Release();
        }
    }

    private static T Required<T>(T? value) where T : class =>
        value ?? throw new MaxioApiException("Maxio returned no content where a resource was expected.");

    /// <summary>
    /// Maxio reports errors as {"errors": [...]} or {"errors": {"field": ...}}, and sometimes as plain text.
    /// </summary>
    private static IReadOnlyList<string> ParseErrors(string content)
    {
        try
        {
            using var document = JsonDocument.Parse(content);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("errors", out var errors)
                ? Flatten(errors).ToList()
                : Array.Empty<string>();
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private static IEnumerable<string> Flatten(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => new[] { element.GetString()! },
        JsonValueKind.Array => element.EnumerateArray().SelectMany(Flatten),
        JsonValueKind.Object => element.EnumerateObject().SelectMany(p => Flatten(p.Value).Select(e => $"{p.Name}: {e}")),
        _ => Enumerable.Empty<string>()
    };
}
