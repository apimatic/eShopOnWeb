using System;
using System.Collections.Generic;
using System.Globalization;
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

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class MaxioClient
{
    private const int PageSize = 200;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private readonly HttpClient _http;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _http = http;
        _options = options.Value;
        _logger = logger;
        _http.BaseAddress = _options.GetBaseAddress();
    }

    public string SiteAddress => _http.BaseAddress!.GetLeftPart(UriPartial.Path).TrimEnd('/');

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var products = new List<MaxioProduct>();
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle!);
        for (var page = 1; ; page++)
        {
            var path = FormattableString.Invariant($"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}");
            var batch = (await GetAsync<MaxioProductResponse[]>(
                path, "listProductsForProductFamily", cancellationToken))!;
            foreach (var item in batch)
            {
                products.Add(Require(item?.Product));
            }

            if (batch.Length < PageSize)
            {
                return products;
            }
        }
    }

    public async Task<MaxioSite> ReadSiteAsync(CancellationToken cancellationToken)
        => Require((await GetAsync<MaxioSiteResponse>("site.json", "readSite", cancellationToken))?.Site);

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var result = await GetAsync<MaxioCustomerResponse>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", "readCustomerByReference",
            cancellationToken, allowMissing: true);
        return result is null ? null : Require(result.Customer);
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken)
        => Require((await SendAsync<MaxioCustomerResponse>(
            HttpMethod.Post, "customers.json", "createCustomer", new MaxioCreateCustomerRequest(customer),
            allowMissing: false, cancellationToken))?.Customer);

    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var result = await GetAsync<MaxioSubscriptionResponse>(
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", "findSubscription",
            cancellationToken, allowMissing: true);
        return result is null ? null : Require(result.Subscription);
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var path = $"customers/{customerId.ToString(CultureInfo.InvariantCulture)}/subscriptions.json";
        var result = (await GetAsync<MaxioSubscriptionResponse[]>(path, "listCustomerSubscriptions", cancellationToken))!;
        return Array.ConvertAll(result, item => Require(item?.Subscription));
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscription subscription, CancellationToken cancellationToken)
        => Require((await SendAsync<MaxioSubscriptionResponse>(
            HttpMethod.Post, "subscriptions.json", "createSubscription", new MaxioCreateSubscriptionRequest(subscription),
            allowMissing: false, cancellationToken))?.Subscription);

    private Task<T?> GetAsync<T>(string path, string operation, CancellationToken cancellationToken, bool allowMissing = false)
        where T : class
        => SendAsync<T>(HttpMethod.Get, path, operation, null, allowMissing, cancellationToken);

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, string operation, object? body,
        bool allowMissing, CancellationToken cancellationToken) where T : class
    {
        EnsureConfigured();
        var baseAddress = _http.BaseAddress!.OriginalString;
        var separator = baseAddress.EndsWith('/') ? "" : "/";
        using var request = new HttpRequestMessage(method, new Uri(baseAddress + separator + path));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes(_options.ApiKey + ":x"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: Json);
        }

        try
        {
            using var response = await _http.SendAsync(request, cancellationToken);
            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Maxio operation {Operation} returned {StatusCode}", operation, (int)response.StatusCode);
                if (method == HttpMethod.Post && response.StatusCode == HttpStatusCode.UnprocessableEntity)
                {
                    var error = await response.Content.ReadFromJsonAsync<MaxioValidationError>(Json, cancellationToken);
                    if (error?.Errors.ValueKind is not JsonValueKind.Array
                        && (operation != "createCustomer" || error?.Errors.ValueKind is not JsonValueKind.Object))
                    {
                        throw new MaxioFailure();
                    }
                }

                throw new MaxioFailure(response.StatusCode);
            }

            return Require(await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken));
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException
            || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio operation {Operation} failed with {FailureType}", operation, ex.GetType().Name);
            throw new MaxioFailure();
        }
    }

    private void EnsureConfigured()
    {
        if (_http.BaseAddress is null || string.IsNullOrWhiteSpace(_options.ApiKey)
            || string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new MaxioFailure(configurationMissing: true);
        }
    }

    private static T Require<T>(T? value) where T : class => value ?? throw new MaxioFailure();
}
