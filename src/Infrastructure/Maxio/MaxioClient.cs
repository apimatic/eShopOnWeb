using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// HTTP implementation of <see cref="IMaxioClient"/>. Authentication is HTTP
/// Basic with the API key as username and "x" as password, as defined by the
/// Maxio OpenAPI document's BasicAuth security scheme.
/// </summary>
public sealed class MaxioClient : IMaxioClient
{
    private const int PageSize = 200;

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;

        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw new BillingConfigurationException("Maxio:ApiKey is not configured.");
        }

        _httpClient.BaseAddress = ResolveBaseAddress(_options);
        _httpClient.Timeout = TimeSpan.FromSeconds(30);
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:x")));
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsForFamilyAsync(string productFamilyHandle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(productFamilyHandle))
        {
            throw new BillingConfigurationException("Maxio:ProductFamilyHandle is not configured.");
        }

        var products = new List<MaxioProduct>();
        var escapedHandle = Uri.EscapeDataString(productFamilyHandle);

        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{escapedHandle}/products.json?per_page={PageSize}&page={page}&include_archived=false";
            var envelopes = await GetAsync<List<ProductEnvelope>>(path, cancellationToken).ConfigureAwait(false);
            var batch = envelopes.Select(e => e.Product).Where(p => p is not null).Select(p => p!).ToList();
            products.AddRange(batch);

            if (batch.Count < PageSize)
            {
                break;
            }
        }

        return products;
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var envelope = await GetOrNullAsync<CustomerEnvelope>(path, cancellationToken).ConfigureAwait(false);
        return envelope?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioNewCustomer customer, CancellationToken cancellationToken = default)
    {
        var envelope = await SendAsync<CustomerEnvelope>(
            HttpMethod.Post,
            "customers.json",
            new CreateCustomerEnvelope { Customer = customer },
            allowNotFound: false,
            cancellationToken).ConfigureAwait(false);

        return envelope?.Customer ?? throw new MaxioApiException(HttpStatusCode.OK, new[] { "Maxio returned an empty customer response." }, null);
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var path = $"customers/{customerId}/subscriptions.json";
        var envelopes = await GetAsync<List<SubscriptionEnvelope>>(path, cancellationToken).ConfigureAwait(false);
        return envelopes.Select(e => e.Subscription).Where(s => s is not null).Select(s => s!).ToList();
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var envelope = await GetOrNullAsync<SubscriptionEnvelope>(path, cancellationToken).ConfigureAwait(false);
        return envelope?.Subscription;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioNewSubscription subscription, CancellationToken cancellationToken = default)
    {
        var envelope = await SendAsync<SubscriptionEnvelope>(
            HttpMethod.Post,
            "subscriptions.json",
            new CreateSubscriptionEnvelope { Subscription = subscription },
            allowNotFound: false,
            cancellationToken).ConfigureAwait(false);

        return envelope?.Subscription ?? throw new MaxioApiException(HttpStatusCode.Created, new[] { "Maxio returned an empty subscription response." }, null);
    }

    private Task<T> GetAsync<T>(string path, CancellationToken cancellationToken)
    {
        return SendAsync<T>(HttpMethod.Get, path, body: null, allowNotFound: false, cancellationToken)!;
    }

    private Task<T?> GetOrNullAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        return SendAsync<T>(HttpMethod.Get, path, body: null, allowNotFound: true, cancellationToken);
    }

    private async Task<T?> SendAsync<T>(
        HttpMethod method,
        string path,
        object? body,
        bool allowNotFound,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            var json = JsonSerializer.Serialize(body, body.GetType(), MaxioJson.Options);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new BillingUnavailableException("The Maxio billing service could not be reached.", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingUnavailableException("The Maxio billing service timed out.", ex);
        }

        using (response)
        {
            var content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
            {
                return default;
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Maxio request {Method} {Path} failed with {StatusCode}: {Errors}",
                    method,
                    path,
                    (int)response.StatusCode,
                    string.Join(" | ", MaxioErrorParser.Parse(content)));

                throw MaxioApiException.FromResponse(response.StatusCode, content);
            }

            if (string.IsNullOrWhiteSpace(content))
            {
                return default;
            }

            try
            {
                return JsonSerializer.Deserialize<T>(content, MaxioJson.Options);
            }
            catch (JsonException ex)
            {
                _logger.LogError(ex, "Maxio returned an unreadable payload for {Method} {Path}.", method, path);
                throw new MaxioApiException(
                    response.StatusCode,
                    new[] { "The billing service returned a response that could not be read." },
                    content);
            }
        }
    }

    private static Uri ResolveBaseAddress(MaxioOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            if (!Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var configured))
            {
                throw new BillingConfigurationException("Maxio:BaseUrl must be an absolute URI.");
            }

            // Keep the configured base address verbatim; only ensure relative
            // request paths append to it instead of replacing its last segment.
            return configured.AbsoluteUri.EndsWith("/", StringComparison.Ordinal)
                ? configured
                : new Uri(configured.AbsoluteUri + "/");
        }

        if (string.IsNullOrWhiteSpace(options.Subdomain))
        {
            throw new BillingConfigurationException("Maxio:Subdomain is not configured and Maxio:BaseUrl was not provided.");
        }

        return new Uri($"https://{options.Subdomain}.chargify.com/");
    }
}
