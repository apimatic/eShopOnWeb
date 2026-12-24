using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Typed HttpClient for the Maxio Advanced Billing REST API.
/// Authentication is HTTP Basic with the site API key as the user name and
/// "X" as the password, over TLS, as documented by Maxio.
/// </summary>
public sealed class MaxioApiClient : IMaxioClient
{
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    private readonly HttpClient _httpClient;
    private readonly ILogger<MaxioApiClient> _logger;

    public MaxioApiClient(
        HttpClient httpClient,
        IOptions<MaxioOptions> options,
        ILogger<MaxioApiClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;

        var settings = options.Value;
        _httpClient.BaseAddress = settings.ResolveBaseUri();
        _httpClient.Timeout = TimeSpan.FromSeconds(30);

        var credentials = Convert.ToBase64String(
            Encoding.ASCII.GetBytes($"{settings.GetRequiredApiKey()}:{MaxioConstants.ApiKeyPassword}"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("eShopOnWeb-PublicApi/1.0");
    }

    public async Task<IReadOnlyList<MaxioProductFamily>> GetProductFamiliesAsync(CancellationToken cancellationToken = default)
    {
        var envelopes = await GetAsync<List<ProductFamilyEnvelope>>("product_families.json", cancellationToken);
        return envelopes is null
            ? Array.Empty<MaxioProductFamily>()
            : envelopes.Where(e => e.ProductFamily is not null).Select(e => e.ProductFamily!).ToList();
    }

    public async Task<IReadOnlyList<MaxioProduct>> GetProductsForFamilyAsync(int productFamilyId, CancellationToken cancellationToken = default)
    {
        var products = new List<MaxioProduct>();

        for (var page = 1; page <= 100; page++)
        {
            var url = $"product_families/{productFamilyId}/products.json?per_page={MaxioConstants.DefaultPageSize}&page={page}";
            var batch = await GetAsync<List<ProductEnvelope>>(url, cancellationToken);
            if (batch is null || batch.Count == 0)
            {
                break;
            }

            products.AddRange(batch.Where(e => e.Product is not null).Select(e => e.Product!));

            if (batch.Count < MaxioConstants.DefaultPageSize)
            {
                break;
            }
        }

        return products;
    }

    public async Task<MaxioCustomer?> GetCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var url = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var envelope = await GetAsync<CustomerEnvelope>(url, cancellationToken);
        return envelope?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioNewCustomer customer, CancellationToken cancellationToken = default)
    {
        var request = new CreateCustomerRequest { Customer = customer };
        var envelope = await PostAsync<CreateCustomerRequest, CustomerEnvelope>("customers.json", request, cancellationToken);
        return envelope?.Customer
            ?? throw new MaxioApiException(HttpStatusCode.UnprocessableEntity, null,
                new InvalidOperationException("The billing provider returned an empty customer payload."));
    }

    public async Task<MaxioSubscription?> GetSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var url = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var envelope = await GetAsync<SubscriptionEnvelope>(url, cancellationToken);
        return envelope?.Subscription;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioNewSubscription subscription, CancellationToken cancellationToken = default)
    {
        var request = new CreateSubscriptionRequest { Subscription = subscription };
        var envelope = await PostAsync<CreateSubscriptionRequest, SubscriptionEnvelope>("subscriptions.json", request, cancellationToken);
        return envelope?.Subscription
            ?? throw new MaxioApiException(HttpStatusCode.UnprocessableEntity, null,
                new InvalidOperationException("The billing provider returned an empty subscription payload."));
    }

    public async Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default)
    {
        var envelopes = await GetAsync<List<SubscriptionEnvelope>>($"customers/{customerId}/subscriptions.json", cancellationToken);
        return envelopes is null
            ? Array.Empty<MaxioSubscription>()
            : envelopes.Where(e => e.Subscription is not null).Select(e => e.Subscription!).ToList();
    }

    public async Task<MaxioSite?> GetSiteAsync(CancellationToken cancellationToken = default)
    {
        var envelope = await GetAsync<SiteEnvelope>("site.json", cancellationToken);
        return envelope?.Site;
    }

    private Task<T?> GetAsync<T>(string relativeUrl, CancellationToken cancellationToken) where T : class
    {
        var request = new HttpRequestMessage(HttpMethod.Get, relativeUrl);
        return SendAsync<T>(request, cancellationToken);
    }

    private async Task<T?> PostAsync<TRequest, T>(string relativeUrl, TRequest payload, CancellationToken cancellationToken) where T : class
    {
        var json = JsonSerializer.Serialize(payload, JsonOptions);
        var content = new StringContent(json, Encoding.UTF8, "application/json");
        var request = new HttpRequestMessage(HttpMethod.Post, relativeUrl) { Content = content };
        return await SendAsync<T>(request, cancellationToken);
    }

    private async Task<T?> SendAsync<T>(HttpRequestMessage request, CancellationToken cancellationToken) where T : class
    {
        using (request)
        {
            HttpResponseMessage response;
            try
            {
                response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            }
            catch (HttpRequestException ex)
            {
                throw new MaxioApiException(HttpStatusCode.ServiceUnavailable, null, ex);
            }
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new MaxioApiException(HttpStatusCode.GatewayTimeout, null, ex);
            }

            using (response)
            {
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }

                var body = await response.Content.ReadAsStringAsync(cancellationToken);

                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning(
                        "Maxio API {Method} {Path} failed with HTTP {StatusCode}.",
                        request.Method.Method,
                        request.RequestUri?.AbsolutePath,
                        (int)response.StatusCode);
                    _logger.LogDebug("Maxio error response body: {Body}", Truncate(body));
                    throw new MaxioApiException(response.StatusCode, body);
                }

                if (string.IsNullOrWhiteSpace(body))
                {
                    return null;
                }

                try
                {
                    return JsonSerializer.Deserialize<T>(body, JsonOptions);
                }
                catch (JsonException ex)
                {
                    throw new MaxioApiException(response.StatusCode, body, ex);
                }
            }
        }
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        return new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            NumberHandling = JsonNumberHandling.AllowReadingFromString
        };
    }

    private static string Truncate(string value) =>
        value.Length <= 2000 ? value : value[..2000];
}