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

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Hand-written against maxio-spec/maxio/openapi.yaml, which is the contract for every call made here.
/// </summary>
public class MaxioClient : IMaxioClient
{
    // The maximum page size the spec allows.
    private const int PageSize = 200;

    private static readonly JsonSerializerOptions _jsonOptions = new()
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

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsForProductFamilyAsync(CancellationToken cancellationToken)
    {
        var family = Uri.EscapeDataString(GetOptions().ProductFamilyHandle);
        var products = new List<MaxioProduct>();

        for (var page = 1; ; page++)
        {
            var batch = await SendAsync<List<MaxioProductResponse>>(HttpMethod.Get,
                $"product_families/handle:{family}/products.json", $"page={page}&per_page={PageSize}", null, cancellationToken);

            products.AddRange(batch.Select(item => item.Product));
            if (batch.Count < PageSize) return products;
        }
    }

    public async Task<MaxioSite> ReadSiteAsync(CancellationToken cancellationToken) =>
        (await SendAsync<MaxioSiteResponse>(HttpMethod.Get, "site.json", null, null, cancellationToken)).Site;

    public async Task<MaxioCustomer?> ReadCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await FindAsync<MaxioCustomerResponse>("customers/lookup.json", reference, cancellationToken);
        return response?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken) =>
        (await SendAsync<MaxioCustomerResponse>(HttpMethod.Post, "customers.json", null,
            new MaxioCreateCustomerRequest(customer), cancellationToken)).Customer;

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var response = await SendAsync<List<MaxioSubscriptionResponse>>(HttpMethod.Get,
            $"customers/{customerId}/subscriptions.json", null, null, cancellationToken);
        return response.Select(item => item.Subscription).ToList();
    }

    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await FindAsync<MaxioSubscriptionResponse>("subscriptions/lookup.json", reference, cancellationToken);
        return response?.Subscription;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscription subscription, CancellationToken cancellationToken) =>
        (await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Post, "subscriptions.json", null,
            new MaxioCreateSubscriptionRequest(subscription), cancellationToken)).Subscription;

    private async Task<T?> FindAsync<T>(string path, string reference, CancellationToken cancellationToken) where T : class
    {
        try
        {
            return await SendAsync<T>(HttpMethod.Get, path, $"reference={Uri.EscapeDataString(reference)}", null, cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    // The query is kept separate from the path so that references, which contain user names, never reach the logs.
    private async Task<T> SendAsync<T>(HttpMethod method, string path, string? query, object? body, CancellationToken cancellationToken)
        where T : class
    {
        var options = GetOptions();
        var operation = $"{method} {path}";

        using var request = new HttpRequestMessage(method,
            $"{options.GetBaseAddress().TrimEnd('/')}/{path}{(query is null ? "" : "?" + query)}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        // The spec's BasicAuth scheme: the API key is the user name and the password is the literal "x".
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey}:x")));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: _jsonOptions);
        }

        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var content = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                throw CreateFailure(operation, response.StatusCode, content);
            }

            return JsonSerializer.Deserialize<T>(content, _jsonOptions)
                ?? throw new JsonException("The response body was null.");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogError(ex, "Maxio {Operation} did not return a usable response", operation);
            throw new MaxioApiException($"Maxio {operation} did not return a usable response.", null, innerException: ex);
        }
    }

    private MaxioApiException CreateFailure(string operation, HttpStatusCode statusCode, string content)
    {
        var errors = ReadErrors(content);

        // 404 (lookups) and 422 (validation) are answers the caller handles; anything else needs an operator's attention.
        var level = statusCode is HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity ? LogLevel.Information : LogLevel.Error;
        _logger.Log(level, "Maxio {Operation} returned {StatusCode}: {Errors}", operation, (int)statusCode, string.Join(" ", errors));

        return new MaxioApiException($"Maxio {operation} returned {(int)statusCode}.", statusCode, errors);
    }

    /// <summary>
    /// The spec's error models all carry an "errors" property holding a list, a single string, or a map of field to message(s).
    /// </summary>
    private static IReadOnlyList<string> ReadErrors(string content)
    {
        try
        {
            using var document = JsonDocument.Parse(content);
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
            JsonValueKind.Object => element.EnumerateObject().SelectMany(p => Flatten(p.Value).Select(message => $"{p.Name}: {message}")),
            _ => Enumerable.Empty<string>()
        };
    }

    private MaxioOptions GetOptions()
    {
        try
        {
            return _options.Value;
        }
        catch (OptionsValidationException ex)
        {
            _logger.LogError("Maxio is not configured: {Failures}", ex.Message);
            throw new MaxioApiException("Maxio is not configured.", null, innerException: ex);
        }
    }
}
