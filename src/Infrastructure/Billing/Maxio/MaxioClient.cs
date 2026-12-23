using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <inheritdoc cref="IMaxioClient" />
public sealed class MaxioClient : IMaxioClient
{
    /// <summary>Largest page the spec allows (<c>per_page</c> maximum).</summary>
    public const int MaxPerPage = 200;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        // Optional request fields are left out rather than sent as null, which Maxio could read as "clear this".
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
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

    public async Task<MaxioSite> ReadSiteAsync(CancellationToken cancellationToken = default)
    {
        const string operation = "readSite";
        var response = await SendAsync<MaxioSiteResponse>(operation, HttpMethod.Get, "site.json", null, false, cancellationToken);
        return response?.Site ?? throw new MaxioProtocolException(operation, "the 'site' envelope is missing.");
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsForProductFamilyAsync(string productFamilyHandle, int page, int perPage, CancellationToken cancellationToken = default)
    {
        const string operation = "listProductsForProductFamily";

        // product_family_id: "Either the product family's id or its handle prefixed with `handle:`".
        var path = $"product_families/handle:{Uri.EscapeDataString(productFamilyHandle)}/products.json{PagingQuery(page, perPage)}";
        var response = await SendAsync<List<MaxioProductResponse>>(operation, HttpMethod.Get, path, null, false, cancellationToken);
        if (response is null)
        {
            throw new MaxioProtocolException(operation, "an array of products was expected.");
        }

        return response.Select(item => item?.Product ?? throw new MaxioProtocolException(operation, "the 'product' envelope is missing.")).ToList();
    }

    public async Task<MaxioCustomer?> ReadCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        const string operation = "readCustomerByReference";
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await SendAsync<MaxioCustomerResponse>(operation, HttpMethod.Get, path, null, true, cancellationToken);
        return response is null
            ? null
            : response.Customer ?? throw new MaxioProtocolException(operation, "the 'customer' envelope is missing.");
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken = default)
    {
        const string operation = "createCustomer";
        var body = new MaxioCreateCustomerRequest { Customer = customer };
        var response = await SendAsync<MaxioCustomerResponse>(operation, HttpMethod.Post, "customers.json", body, false, cancellationToken);
        return response?.Customer ?? throw new MaxioProtocolException(operation, "the 'customer' envelope is missing.");
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListSubscriptionsAsync(long customerId, int page, int perPage, CancellationToken cancellationToken = default)
    {
        const string operation = "listSubscriptions";
        var path = $"subscriptions.json{PagingQuery(page, perPage)}&customer_id={customerId.ToString(CultureInfo.InvariantCulture)}";
        var response = await SendAsync<List<MaxioSubscriptionResponse>>(operation, HttpMethod.Get, path, null, false, cancellationToken);
        if (response is null)
        {
            throw new MaxioProtocolException(operation, "an array of subscriptions was expected.");
        }

        return response.Select(item => item?.Subscription ?? throw new MaxioProtocolException(operation, "the 'subscription' envelope is missing.")).ToList();
    }

    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default)
    {
        const string operation = "findSubscription";
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await SendAsync<MaxioSubscriptionResponse>(operation, HttpMethod.Get, path, null, true, cancellationToken);
        return response is null
            ? null
            : response.Subscription ?? throw new MaxioProtocolException(operation, "the 'subscription' envelope is missing.");
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscription subscription, CancellationToken cancellationToken = default)
    {
        const string operation = "createSubscription";
        var body = new MaxioCreateSubscriptionRequest { Subscription = subscription };
        var response = await SendAsync<MaxioSubscriptionResponse>(operation, HttpMethod.Post, "subscriptions.json", body, false, cancellationToken);
        return response?.Subscription ?? throw new MaxioProtocolException(operation, "the 'subscription' envelope is missing.");
    }

    private static string PagingQuery(int page, int perPage) =>
        $"?page={Math.Max(1, page).ToString(CultureInfo.InvariantCulture)}&per_page={Math.Clamp(perPage, 1, MaxPerPage).ToString(CultureInfo.InvariantCulture)}";

    private async Task<TResponse?> SendAsync<TResponse>(string operation, HttpMethod method, string relativePath, object? body, bool notFoundIsEmpty, CancellationToken cancellationToken)
        where TResponse : class
    {
        var settings = ResolveSettings();

        using var request = new HttpRequestMessage(method, new Uri(settings.BaseAddress, relativePath));

        // Spec securitySchemes.BasicAuth: "The `username` is a Maxio Chargify API key. The `password` is `x`."
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (body is not null)
        {
            // Serialised up front (rather than streamed) so the resilience handler can re-send the request.
            request.Content = new StringContent(JsonSerializer.Serialize(body, body.GetType(), SerializerOptions), Encoding.UTF8, "application/json");
        }

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or TimeoutException or OperationCanceledException)
        {
            _logger.LogWarning(exception, "Maxio {Operation} got no response.", operation);
            throw new MaxioUnreachableException(operation, exception);
        }

        using (response)
        {
            var payload = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                try
                {
                    return JsonSerializer.Deserialize<TResponse>(payload, SerializerOptions);
                }
                catch (JsonException exception)
                {
                    throw new MaxioProtocolException(operation, "the body is not the JSON document the specification describes.", exception);
                }
            }

            if (notFoundIsEmpty && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            var errors = MaxioErrorReader.Read(payload);
            _logger.LogWarning("Maxio {Operation} failed with HTTP {StatusCode}: {Errors}", operation, (int)response.StatusCode, errors);
            throw new MaxioApiException(operation, response.StatusCode, errors, MaxioResilienceHandler.ReadRetryAfter(response));
        }
    }

    private MaxioSettings ResolveSettings()
    {
        if (!MaxioSettings.TryCreate(_options.CurrentValue, out var settings, out var problems) || settings is null)
        {
            _logger.LogError("Maxio billing is not configured: {Problems}", problems);
            throw new BillingConfigurationException("Subscription billing is not configured on this server.");
        }

        return settings;
    }
}
