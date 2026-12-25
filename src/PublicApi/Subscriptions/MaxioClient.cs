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
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed partial class MaxioClient
{
    private const int PageSize = 200;
    private readonly HttpClient _http;
    private readonly MaxioOptions _settings;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> settings, ILogger<MaxioClient> logger)
    {
        _http = http;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<MaxioSite> ReadSiteAsync(CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, "site.json", "read site currency", null, cancellationToken);
        var envelope = await ReadAsync<MaxioSiteEnvelope>(response, cancellationToken);
        return envelope.Site?.Currency is { Length: > 0 } ? envelope.Site : throw MaxioException.InvalidResponse();
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken)
    {
        var family = _settings.ProductFamilyHandle;
        if (string.IsNullOrWhiteSpace(family))
        {
            throw MaxioException.Unavailable();
        }

        var path = $"product_families/handle:{Uri.EscapeDataString(family)}/products.json";
        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var url = FormattableString.Invariant($"{path}?page={page}&per_page={PageSize}");
            using var response = await SendAsync(HttpMethod.Get, url, "list plans", null, cancellationToken);
            var items = await ReadAsync<MaxioProductEnvelope[]>(response, cancellationToken);
            foreach (var item in items)
            {
                products.Add(item?.Product ?? throw MaxioException.InvalidResponse());
            }

            if (items.Length < PageSize)
            {
                return products;
            }
        }
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var path = $"customers/{customerId.ToString(CultureInfo.InvariantCulture)}/subscriptions.json";
        using var response = await SendAsync(HttpMethod.Get, path, "list customer subscriptions", null, cancellationToken);
        var items = await ReadAsync<MaxioSubscriptionEnvelope[]>(response, cancellationToken);
        return Array.ConvertAll(items, item => item?.Subscription ?? throw MaxioException.InvalidResponse());
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string operation,
        object? body, CancellationToken cancellationToken, params HttpStatusCode[] expectedErrors)
    {
        var baseAddress = _settings.GetBaseAddress();
        if (baseAddress is null || string.IsNullOrWhiteSpace(_settings.ApiKey) ||
            string.IsNullOrWhiteSpace(_settings.ProductFamilyHandle))
        {
            throw MaxioException.Unavailable();
        }

        // Join to the configured base without letting URI resolution discard a base path.
        var baseUri = baseAddress.AbsoluteUri;
        var separator = baseUri.EndsWith('/') ? "" : "/";
        using var request = new HttpRequestMessage(method, $"{baseUri}{separator}{path}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_settings.ApiKey}:X"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException)
        {
            _logger.LogWarning("Maxio transport failure during {Operation}.", operation);
            throw MaxioException.InvalidResponse();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio timed out during {Operation}.", operation);
            throw new MaxioException(StatusCodes.Status504GatewayTimeout, "The billing provider did not respond in time.");
        }

        if (response.IsSuccessStatusCode || Array.IndexOf(expectedErrors, response.StatusCode) >= 0)
        {
            return response;
        }

        using (response)
        {
            _logger.LogWarning("Maxio returned HTTP {StatusCode} during {Operation}.", (int)response.StatusCode, operation);
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            {
                throw MaxioException.Unavailable();
            }

            throw MaxioException.InvalidResponse();
        }
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(cancellationToken: cancellationToken)
                ?? throw MaxioException.InvalidResponse();
        }
        catch (JsonException)
        {
            throw MaxioException.InvalidResponse();
        }
    }
}
