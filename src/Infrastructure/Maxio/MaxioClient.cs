using System;
using System.Net.Http;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// <see cref="IMaxioClient"/> implementation over <see cref="HttpClient"/>, built to
/// the Maxio Advanced Billing OpenAPI specification (<c>maxio-spec/maxio/openapi.yaml</c>):
/// <list type="bullet">
/// <item>Base address: <c>Maxio:BaseUrl</c> verbatim, otherwise the spec's server
/// template <c>https://{site}.chargify.com</c> with <c>{site}</c> = <c>Maxio:Subdomain</c>.</item>
/// <item>Authentication: the spec's <c>BasicAuth</c> scheme — HTTP Basic with the API
/// key as username and the literal <c>x</c> as password.</item>
/// <item>Errors: the spec's error model <c>{ "errors": … }</c> is surfaced through
/// <see cref="MaxioApiException"/>.</item>
/// </list>
/// </summary>
public sealed class MaxioClient : IMaxioClient
{
    /// <summary>Maximum <c>per_page</c> allowed by the spec for list endpoints.</summary>
    private const int MaxPerPage = 200;

    /// <summary>Safety valve for the pagination loop over very large catalogs.</summary>
    private const int MaxPages = 100;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Converters = { new MaxioNullableDateTimeConverter() }
    };

    private readonly HttpClient _http;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _logger = logger;
        var maxioOptions = options.Value;
        maxioOptions.Validate();

        _http = http;
        _http.BaseAddress = new Uri(maxioOptions.ResolveBaseUrl());

        // Spec: BasicAuth — "The username is a Maxio Chargify API key. The password is x."
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{maxioOptions.ApiKey}:x"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    }

    public async Task<MaxioCustomer?> LookupCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var url = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await SendAsync(HttpMethod.Get, url, content: null, cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        var payload = await ReadAsync<MaxioCustomerResponse>(response, cancellationToken);
        return payload?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken = default)
    {
        var body = new MaxioCreateCustomerRequest { Body = customer };
        var response = await SendAsync(HttpMethod.Post, "customers.json", JsonContent(body), cancellationToken);

        await EnsureSuccessAsync(response, cancellationToken);
        var payload = await ReadAsync<MaxioCustomerResponse>(response, cancellationToken);
        return payload?.Customer ?? throw new MaxioApiException(
            (int)response.StatusCode, "Maxio returned an empty customer payload when creating a customer.");
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken = default)
    {
        var products = new List<MaxioProduct>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var url = $"products.json?per_page={MaxPerPage}&page={page}";
            var response = await SendAsync(HttpMethod.Get, url, content: null, cancellationToken);
            await EnsureSuccessAsync(response, cancellationToken);

            var payload = await ReadAsync<List<MaxioProductResponse>>(response, cancellationToken)
                          ?? new List<MaxioProductResponse>();

            foreach (var item in payload)
            {
                if (item?.Product is { } product)
                {
                    products.Add(product);
                }
            }

            if (payload.Count < MaxPerPage)
            {
                break;
            }
        }

        return products;
    }

    public async Task<MaxioSubscription?> LookupSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var url = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await SendAsync(HttpMethod.Get, url, content: null, cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        var payload = await ReadAsync<MaxioSubscriptionResponse>(response, cancellationToken);
        return payload?.Subscription;
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var url = $"customers/{customerId}/subscriptions.json?per_page={MaxPerPage}";
        var response = await SendAsync(HttpMethod.Get, url, content: null, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);

        var payload = await ReadAsync<List<MaxioSubscriptionResponse>>(response, cancellationToken)
                      ?? new List<MaxioSubscriptionResponse>();

        return payload
            .Select(item => item?.Subscription)
            .Where(subscription => subscription is not null)
            .Cast<MaxioSubscription>()
            .ToList();
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscription subscription, CancellationToken cancellationToken = default)
    {
        var body = new MaxioCreateSubscriptionRequest { Body = subscription };
        var response = await SendAsync(HttpMethod.Post, "subscriptions.json", JsonContent(body), cancellationToken);

        await EnsureSuccessAsync(response, cancellationToken);
        var payload = await ReadAsync<MaxioSubscriptionResponse>(response, cancellationToken);
        return payload?.Subscription ?? throw new MaxioApiException(
            (int)response.StatusCode, "Maxio returned an empty subscription payload when creating a subscription.");
    }

    private static StringContent JsonContent<T>(T body) =>
        new(JsonSerializer.Serialize(body, body.GetType(), SerializerOptions), Encoding.UTF8, "application/json");

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, HttpContent? content, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, url);
        if (content is not null)
        {
            request.Content = content;
        }

        _logger.LogDebug("Calling Maxio API {Method} {Url}", method, url);

        try
        {
            return await _http.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new MaxioApiException(0, $"Failed to reach the Maxio API: {ex.Message}");
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioApiException(0, "Timed out calling the Maxio API.");
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        throw new MaxioApiException(
            (int)response.StatusCode,
            $"Maxio API request failed with status code {(int)response.StatusCode}.",
            ExtractErrors(body));
    }

    private static async Task<T?> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonSerializer.DeserializeAsync<T>(stream, SerializerOptions, cancellationToken);
    }

    /// <summary>
    /// Extracts messages from the Maxio error model. The spec defines
    /// <c>{ "errors": [ … ] }</c> (array of strings) and, for customer validation
    /// failures, <c>{ "errors": { "field": "message" } }</c> (object). Both shapes are
    /// handled; anything unparseable falls back to a truncated raw body.
    /// </summary>
    private static IReadOnlyList<string> ExtractErrors(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("errors", out var errors))
            {
                switch (errors.ValueKind)
                {
                    case JsonValueKind.Array:
                        return errors.EnumerateArray()
                            .Select(FlattenErrorValue)
                            .Where(message => !string.IsNullOrWhiteSpace(message))
                            .ToList();

                    case JsonValueKind.Object:
                        return errors.EnumerateObject()
                            .Select(property => $"{property.Name}: {FlattenErrorValue(property.Value)}")
                            .Where(message => !string.IsNullOrWhiteSpace(message))
                            .ToList();

                    case JsonValueKind.String:
                        return new[] { errors.GetString()! };
                }
            }
        }
        catch (JsonException)
        {
            // Fall through to the raw-body fallback below.
        }

        var truncated = body.Length > 500 ? body[..500] : body;
        return new[] { truncated };
    }

    private static string FlattenErrorValue(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString() ?? string.Empty,
        JsonValueKind.Array => string.Join("; ", element.EnumerateArray().Select(FlattenErrorValue)),
        JsonValueKind.Object => string.Join("; ", element.EnumerateObject().Select(p => $"{p.Name}: {FlattenErrorValue(p.Value)}")),
        _ => element.ToString()
    };
}