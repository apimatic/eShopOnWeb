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

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class MaxioApiClient
{
    private const int PageSize = 100;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _httpClient;
    private readonly ILogger<MaxioApiClient> _logger;
    private readonly string _familyHandle;

    public MaxioApiClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioApiClient> logger)
    {
        var settings = options.Value;
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            throw new InvalidOperationException("Maxio:ApiKey is required.");
        }

        if (string.IsNullOrWhiteSpace(settings.Subdomain))
        {
            throw new InvalidOperationException("Maxio:Subdomain is required.");
        }

        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
        {
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is required.");
        }

        var baseAddress = string.IsNullOrWhiteSpace(settings.BaseUrl)
            ? $"https://{settings.Subdomain}.chargify.com/"
            : settings.BaseUrl;

        httpClient.BaseAddress = new Uri(baseAddress, UriKind.Absolute);
        var auth = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{settings.ApiKey}:x"));
        httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", auth);
        _httpClient = httpClient;
        _logger = logger;
        _familyHandle = settings.ProductFamilyHandle;
    }

    public async Task<IReadOnlyList<MaxioProduct>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var results = new List<MaxioProduct>();
        var familyPath = $"product_families/handle:{Uri.EscapeDataString(_familyHandle)}/products.json";

        for (var page = 1; ; page++)
        {
            var products = await GetAsync<MaxioProductEnvelope[]>(
                $"{familyPath}?page={page}&per_page={PageSize}",
                "list products",
                cancellationToken);

            if (products is null || products.Length == 0)
            {
                break;
            }

            results.AddRange(products.Where(item => item.Product.ArchivedAt is null).Select(item => item.Product));
            if (products.Length < PageSize)
            {
                break;
            }
        }

        return results;
    }

    public Task<MaxioCustomerEnvelope?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken) =>
        GetOptionalAsync<MaxioCustomerEnvelope>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            "read customer by reference",
            cancellationToken);

    public async Task<MaxioCustomerEnvelope> CreateCustomerAsync(CreateMaxioCustomerRequest request, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.PostAsJsonAsync("customers.json", request, JsonOptions, cancellationToken);
        return await ReadRequiredAsync<MaxioCustomerEnvelope>(response, "create customer", cancellationToken);
    }

    public Task<MaxioSubscriptionEnvelope?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken) =>
        GetOptionalAsync<MaxioSubscriptionEnvelope>(
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}",
            "find subscription",
            cancellationToken);

    public async Task<MaxioSubscriptionEnvelope> CreateSubscriptionAsync(CreateMaxioSubscriptionRequest request, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.PostAsJsonAsync("subscriptions.json", request, JsonOptions, cancellationToken);
        return await ReadRequiredAsync<MaxioSubscriptionEnvelope>(response, "create subscription", cancellationToken);
    }

    public async Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        var subscriptions = await GetAsync<MaxioSubscriptionEnvelope[]>(
            $"customers/{customerId}/subscriptions.json",
            "list customer subscriptions",
            cancellationToken);

        return subscriptions?.Select(item => item.Subscription).ToArray() ?? Array.Empty<MaxioSubscription>();
    }

    private async Task<T?> GetOptionalAsync<T>(string path, string operation, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync(path, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return default;
        }

        return await ReadRequiredAsync<T>(response, operation, cancellationToken);
    }

    private async Task<T> GetAsync<T>(string path, string operation, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync(path, cancellationToken);
        return await ReadRequiredAsync<T>(response, operation, cancellationToken);
    }

    private async Task<T> ReadRequiredAsync<T>(HttpResponseMessage response, string operation, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
            var errors = ParseErrors(errorBody);
            _logger.LogWarning(
                "Maxio operation {Operation} returned HTTP {StatusCode}: {Errors}",
                operation,
                (int)response.StatusCode,
                string.Join("; ", errors));
            throw new MaxioApiException(
                operation,
                response.StatusCode,
                (int)response.StatusCode >= 500,
                errors);
        }

        try
        {
            var result = await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken);
            if (result is null)
            {
                throw new JsonException("Maxio returned an empty response.");
            }

            return result;
        }
        catch (JsonException exception)
        {
            _logger.LogWarning(exception, "Maxio operation {Operation} returned an invalid response body.", operation);
            throw new MaxioApiException(operation, response.StatusCode, mayHaveSucceeded: true, innerException: exception);
        }
    }

    private static IReadOnlyList<string> ParseErrors(string responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = JsonDocument.Parse(responseBody);
            if (!document.RootElement.TryGetProperty("errors", out var errors))
            {
                return Array.Empty<string>();
            }

            var messages = new List<string>();
            CollectErrors(errors, messages);
            return messages;
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private static void CollectErrors(JsonElement element, ICollection<string> messages)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            var message = element.GetString();
            if (!string.IsNullOrWhiteSpace(message))
            {
                messages.Add(message);
            }

            return;
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in element.EnumerateArray())
            {
                CollectErrors(child, messages);
            }

            return;
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                CollectErrors(property.Value, messages);
            }
        }
    }
}

internal sealed class MaxioApiException : Exception
{
    public MaxioApiException(
        string operation,
        HttpStatusCode statusCode,
        bool mayHaveSucceeded,
        IReadOnlyList<string>? errors = null,
        Exception? innerException = null)
        : base($"Maxio operation '{operation}' failed with HTTP {(int)statusCode}.", innerException)
    {
        StatusCode = statusCode;
        MayHaveSucceeded = mayHaveSucceeded;
        Errors = errors ?? Array.Empty<string>();
    }

    public HttpStatusCode StatusCode { get; }

    public bool MayHaveSucceeded { get; }

    public IReadOnlyList<string> Errors { get; }
}
