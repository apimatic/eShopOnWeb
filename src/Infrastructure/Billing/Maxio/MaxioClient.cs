using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <inheritdoc cref="IMaxioClient"/>
public sealed class MaxioClient : IMaxioClient
{
    /// <summary>Name of the <see cref="HttpClient"/> registration used for Maxio requests.</summary>
    public const string HttpClientName = "Maxio";

    /// <summary>Prefix that turns a product family handle into a <c>product_family_id</c> path value.</summary>
    public const string HandlePrefix = "handle:";

    // securitySchemes.BasicAuth: "The `username` is a Maxio Chargify API key. The `password` is `x`."
    private const string BasicAuthPassword = "x";

    private static readonly JsonSerializerOptions _json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly IOptionsMonitor<MaxioOptions> _options;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient httpClient, IOptionsMonitor<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _httpClient = httpClient;
        _options = options;
        _logger = logger;
    }

    public async Task<IReadOnlyList<MaxioProductResponse>> ListProductsForProductFamilyAsync(string productFamilyId, int page, int perPage, CancellationToken cancellationToken = default)
    {
        var path = string.Create(CultureInfo.InvariantCulture,
            $"product_families/{EscapePathSegment(productFamilyId)}/products.json?page={page}&per_page={perPage}");
        return (await SendAsync<List<MaxioProductResponse>>("listProductsForProductFamily", HttpMethod.Get, path, null, false, cancellationToken))!;
    }

    public async Task<MaxioSiteResponse> ReadSiteAsync(CancellationToken cancellationToken = default)
    {
        return (await SendAsync<MaxioSiteResponse>("readSite", HttpMethod.Get, "site.json", null, false, cancellationToken))!;
    }

    public Task<MaxioCustomerResponse?> ReadCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        return SendAsync<MaxioCustomerResponse>("readCustomerByReference", HttpMethod.Get, path, null, true, cancellationToken);
    }

    public async Task<MaxioCustomerResponse> CreateCustomerAsync(MaxioCreateCustomerRequest request, CancellationToken cancellationToken = default)
    {
        return (await SendAsync<MaxioCustomerResponse>("createCustomer", HttpMethod.Post, "customers.json", request, false, cancellationToken))!;
    }

    public async Task<IReadOnlyList<MaxioSubscriptionResponse>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var path = string.Create(CultureInfo.InvariantCulture, $"customers/{customerId}/subscriptions.json");
        return (await SendAsync<List<MaxioSubscriptionResponse>>("listCustomerSubscriptions", HttpMethod.Get, path, null, false, cancellationToken))!;
    }

    public Task<MaxioSubscriptionResponse?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default)
    {
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        return SendAsync<MaxioSubscriptionResponse>("findSubscription", HttpMethod.Get, path, null, true, cancellationToken);
    }

    public async Task<MaxioSubscriptionResponse> CreateSubscriptionAsync(MaxioCreateSubscriptionRequest request, CancellationToken cancellationToken = default)
    {
        return (await SendAsync<MaxioSubscriptionResponse>("createSubscription", HttpMethod.Post, "subscriptions.json", request, false, cancellationToken))!;
    }

    private async Task<TResponse?> SendAsync<TResponse>(string operationId, HttpMethod method, string pathAndQuery, object? body, bool notFoundIsNull, CancellationToken cancellationToken)
        where TResponse : class
    {
        // Throws OptionsValidationException while the integration is not configured.
        var options = _options.CurrentValue;

        using var request = new HttpRequestMessage(method, BuildUri(options, pathAndQuery));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey}:{BasicAuthPassword}")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body, body.GetType(), _json), Encoding.UTF8, "application/json");
        }

        var stopwatch = Stopwatch.StartNew();
        HttpStatusCode statusCode;
        string responseBody;
        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            statusCode = response.StatusCode;
            responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogWarning(ex, "Maxio {OperationId} failed after {ElapsedMs} ms without a response.", operationId, stopwatch.ElapsedMilliseconds);
            throw new MaxioTransportException(operationId, "no response was received.", ex);
        }

        // The query string can carry shopper identifiers, so only the operation is logged.
        _logger.LogInformation("Maxio {OperationId} responded {StatusCode} in {ElapsedMs} ms.", operationId, (int)statusCode, stopwatch.ElapsedMilliseconds);

        if (notFoundIsNull && statusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if ((int)statusCode is < 200 or > 299)
        {
            throw new MaxioApiException(operationId, statusCode, MaxioErrorParser.Parse(responseBody));
        }

        try
        {
            return JsonSerializer.Deserialize<TResponse>(responseBody, _json)
                ?? throw new MaxioTransportException(operationId, "the response body was empty.");
        }
        catch (JsonException ex)
        {
            throw new MaxioTransportException(operationId, "the response body was not the documented JSON.", ex);
        }
    }

    private static Uri BuildUri(MaxioOptions options, string pathAndQuery)
    {
        // Plain concatenation, so a base address with a path prefix is preserved as configured
        // (Uri-relative resolution would drop the prefix's last segment).
        return new Uri($"{options.ResolveBaseUrl().TrimEnd('/')}/{pathAndQuery}", UriKind.Absolute);
    }

    private static string EscapePathSegment(string value)
    {
        // ':' is a legal path-segment character and is part of the documented `handle:` syntax.
        return Uri.EscapeDataString(value).Replace("%3A", ":", StringComparison.OrdinalIgnoreCase);
    }
}
