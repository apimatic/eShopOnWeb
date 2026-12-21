using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioClient : IMaxioClient
{
    private const int MaxPageSize = 200; // per_page maximum declared by the spec
    private const int MaxPages = 20;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _http;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _http = http;
        _options = options.Value;
        _logger = logger;

        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw new InvalidOperationException("Maxio:ApiKey is not configured.");
        }

        // The spec's security scheme is HTTP Basic: username = API key, password = "x".
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.ApiKey}:x"));
        _http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", credentials);
        _http.DefaultRequestHeaders.Accept.Clear();
        _http.DefaultRequestHeaders.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
        _http.BaseAddress ??= BuildBaseAddress(_options);
    }

    private static Uri BuildBaseAddress(MaxioOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            // Optional verbatim override; only a trailing slash is added so relative
            // .json paths resolve beneath any path component in the override.
            if (!Uri.TryCreate(options.BaseUrl.Trim(), UriKind.Absolute, out var configured))
            {
                throw new InvalidOperationException("Maxio:BaseUrl must be an absolute URL when set.");
            }

            var builder = new UriBuilder(configured);
            if (!builder.Path.EndsWith("/", StringComparison.Ordinal))
            {
                builder.Path += "/";
            }
            return builder.Uri;
        }

        if (string.IsNullOrWhiteSpace(options.Subdomain))
        {
            throw new InvalidOperationException("Maxio:Subdomain is not configured and Maxio:BaseUrl was not supplied.");
        }

        // Spec server: https://{site}.chargify.com (x-server-configuration, US/production).
        return new Uri($"https://{options.Subdomain}.chargify.com/", UriKind.Absolute);
    }

    public async Task<MaxioProductFamily?> GetProductFamilyByHandleAsync(string handle, CancellationToken cancellationToken)
    {
        // The spec's product-family read endpoint documents the "handle:<handle>"
        // path form (openapi.yaml:6157-6160), even though its path schema says integer.
        var response = await SendAsync<MaxioProductFamilyEnvelope>(
            HttpMethod.Get,
            $"product_families/handle:{Uri.EscapeDataString(handle)}.json",
            body: null,
            allowNotFound: true,
            cancellationToken);

        return response?.ProductFamily;
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsInFamilyAsync(string familyIdOrHandle, CancellationToken cancellationToken)
    {
        var products = new List<MaxioProduct>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var path = $"product_families/{Uri.EscapeDataString(familyIdOrHandle)}/products.json?page={page}&per_page={MaxPageSize}";
            var batch = await SendAsync<List<MaxioProductEnvelope>>(HttpMethod.Get, path, null, false, cancellationToken);
            if (batch is null || batch.Count == 0) break;

            products.AddRange(batch.Where(p => p.Product is not null).Select(p => p.Product!));
            if (batch.Count < MaxPageSize) break;
        }

        return products;
    }

    public async Task<MaxioCustomer?> LookupCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioCustomerEnvelope>(
            HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            null,
            allowNotFound: true,
            cancellationToken);

        return response?.Customer;
    }

    public Task<MaxioCustomer> CreateCustomerAsync(string reference, string email, string firstName, string lastName, CancellationToken cancellationToken)
    {
        var request = new MaxioCreateCustomerRequest
        {
            Customer = new MaxioCreateCustomer
            {
                Reference = reference,
                Email = email,
                FirstName = firstName,
                LastName = lastName
            }
        };

        return SendRequiredAsync<MaxioCustomerEnvelope, MaxioCustomer>(
            HttpMethod.Post, "customers.json", request, e => e.Customer, cancellationToken);
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListSubscriptionsForCustomerAsync(int customerId, CancellationToken cancellationToken)
    {
        // Spec: GET /customers/{customer_id}/subscriptions.json
        var subscriptions = await SendAsync<List<MaxioSubscriptionEnvelope>>(
            HttpMethod.Get,
            $"customers/{customerId}/subscriptions.json",
            null,
            allowNotFound: false,
            cancellationToken);

        return subscriptions is null
            ? Array.Empty<MaxioSubscription>()
            : subscriptions.Where(s => s.Subscription is not null).Select(s => s.Subscription!).ToList();
    }

    public async Task<MaxioSubscription?> GetSubscriptionAsync(int subscriptionId, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSubscriptionEnvelope>(
            HttpMethod.Get,
            $"subscriptions/{subscriptionId}.json",
            null,
            allowNotFound: true,
            cancellationToken);

        return response?.Subscription;
    }

    public async Task<MaxioSubscription?> LookupSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSubscriptionEnvelope>(
            HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}",
            null,
            allowNotFound: true,
            cancellationToken);

        return response?.Subscription;
    }

    public Task<MaxioSubscription> CreateSubscriptionAsync(int productId, int customerId, string reference, CancellationToken cancellationToken)
    {
        var request = new MaxioCreateSubscriptionRequest
        {
            Subscription = new MaxioCreateSubscription
            {
                ProductId = productId,
                CustomerId = customerId,
                Reference = reference
            }
        };

        return SendRequiredAsync<MaxioSubscriptionEnvelope, MaxioSubscription>(
            HttpMethod.Post, "subscriptions.json", request, e => e.Subscription, cancellationToken);
    }

    private async Task<TResult> SendRequiredAsync<TEnvelope, TResult>(
        HttpMethod method, string path, object body, Func<TEnvelope, TResult?> selector, CancellationToken cancellationToken)
        where TEnvelope : class
        where TResult : class
    {
        var envelope = await SendAsync<TEnvelope>(method, path, body, false, cancellationToken);
        if (envelope is null || selector(envelope) is not { } result)
        {
            throw new MaxioApiException(HttpStatusCode.BadGateway, path, $"Maxio returned an empty response for {path}.", string.Empty);
        }
        return result;
    }

    private async Task<TResponse?> SendAsync<TResponse>(
        HttpMethod method, string path, object? body, bool allowNotFound, CancellationToken cancellationToken)
        where TResponse : class
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/json");
        }

        using var response = await _http.SendAsync(request, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return null;

            var message = ExtractErrorMessage(content);
            _logger.LogWarning("Maxio {Method} {Path} returned {StatusCode}: {Error}", method, path, (int)response.StatusCode, message);
            throw new MaxioApiException(response.StatusCode, path, message, content);
        }

        if (string.IsNullOrWhiteSpace(content)) return null;

        try
        {
            return JsonSerializer.Deserialize<TResponse>(content, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new MaxioApiException(HttpStatusCode.BadGateway, path, $"Maxio returned a response that did not match the OpenAPI contract: {ex.Message}", content);
        }
    }

    private static string ExtractErrorMessage(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return "Maxio returned an empty error response.";

        try
        {
            using var document = JsonDocument.Parse(content);
            if (document.RootElement.TryGetProperty("errors", out var errors))
            {
                if (errors.ValueKind == JsonValueKind.Array)
                {
                    var messages = errors.EnumerateArray()
                        .Where(e => e.ValueKind == JsonValueKind.String)
                        .Select(e => e.GetString() ?? string.Empty)
                        .Where(m => m.Length > 0);
                    var joined = string.Join("; ", messages);
                    if (joined.Length > 0) return joined;
                }
                else if (errors.ValueKind == JsonValueKind.Object)
                {
                    var messages = errors.EnumerateObject().SelectMany(property =>
                        property.Value.ValueKind == JsonValueKind.Array
                            ? property.Value.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => $"{property.Name}: {e.GetString()}")
                            : new[] { $"{property.Name}: {property.Value}" });
                    var joined = string.Join("; ", messages);
                    if (joined.Length > 0) return joined;
                }
            }
        }
        catch (JsonException)
        {
            // Fall through to the raw body below.
        }

        return content.Length <= 500 ? content : content[..500] + "...";
    }
}
