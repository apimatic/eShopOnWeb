using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;

internal sealed class MaxioClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _http;
    private readonly MaxioOptions _options;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
    {
        _http = http;
        _options = options.Value;
        _http.BaseAddress = _options.GetBaseAddress();
    }

    public async Task<MaxioSite> ReadSiteAsync(CancellationToken cancellationToken)
    {
        const string operation = "readSite";
        var response = await SendAsync<SiteResponse>(operation, HttpMethod.Get, "site.json", cancellationToken);
        return response?.Site is { Id: > 0 } site && !string.IsNullOrWhiteSpace(site.Currency)
            ? site : throw new MaxioException(operation);
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken)
    {
        const string operation = "listProductsForProductFamily";
        const int pageSize = 200;
        var handle = Uri.EscapeDataString(GetProductFamily(operation));
        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var path = FormattableString.Invariant($"product_families/handle:{handle}/products.json?page={page}&per_page={pageSize}");
            var batch = await SendAsync<ProductResponse[]>(operation, HttpMethod.Get, path, cancellationToken);
            if (batch == null || batch.Any(item => item?.Product == null))
            {
                throw new MaxioException(operation);
            }

            products.AddRange(batch.Select(item => item.Product));
            if (batch.Length < pageSize)
            {
                return products;
            }
        }
    }

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        const string operation = "readCustomerByReference";
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await SendAsync<CustomerResponse>(operation, HttpMethod.Get, path, cancellationToken,
            allowNotFound: true);
        return response == null ? null : ReadCustomer(response, reference, operation);
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(NewCustomer customer, CancellationToken cancellationToken)
    {
        const string operation = "createCustomer";
        var body = JsonContent.Create(new CreateCustomerRequest(customer), options: JsonOptions);
        var response = await SendAsync<CustomerResponse>(operation, HttpMethod.Post, "customers.json", cancellationToken, body);
        return ReadCustomer(response, customer.Reference, operation);
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken)
    {
        const string operation = "listCustomerSubscriptions";
        var path = $"customers/{customerId.ToString(CultureInfo.InvariantCulture)}/subscriptions.json";
        var response = await SendAsync<SubscriptionResponse[]>(operation, HttpMethod.Get, path, cancellationToken);
        if (response == null || response.Any(item => item?.Subscription is not { Id: > 0, State.Length: > 0 }))
        {
            throw new MaxioException(operation);
        }

        return response.Select(item => item.Subscription).ToArray();
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(NewSubscription subscription)
    {
        const string operation = "createSubscription";
        var body = JsonContent.Create(new CreateSubscriptionRequest(subscription), options: JsonOptions);
        // After reserving a signup, finish the bounded Maxio request even if the caller disconnects.
        var response = await SendAsync<SubscriptionResponse>(operation, HttpMethod.Post, "subscriptions.json",
            CancellationToken.None, body);
        return response?.Subscription is { Id: > 0, State.Length: > 0 } created && created.Reference == subscription.Reference
            ? created : throw new MaxioException(operation);
    }

    private string GetProductFamily(string operation) => !string.IsNullOrWhiteSpace(_options.ProductFamilyHandle)
        ? _options.ProductFamilyHandle : throw new MaxioException(operation, unavailable: true);

    private static MaxioCustomer ReadCustomer(CustomerResponse? response, string reference, string operation) =>
        response?.Customer is { Id: > 0 } customer && customer.Reference == reference
            ? customer : throw new MaxioException(operation);

    private async Task<T?> SendAsync<T>(string operation, HttpMethod method, string path,
        CancellationToken cancellationToken, HttpContent? body = null, bool allowNotFound = false) where T : class
    {
        using var request = new HttpRequestMessage(method, path) { Content = body };
        if (_http.BaseAddress == null || string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw new MaxioException(operation, unavailable: true);
        }

        var baseUri = _http.BaseAddress.AbsoluteUri;
        var prefix = baseUri.EndsWith('/') ? baseUri : $"{baseUri}/";
        request.RequestUri = new Uri(prefix + path);
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:x"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        try
        {
            using var response = await _http.SendAsync(request, cancellationToken);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            var expectedStatus = method == HttpMethod.Post ? HttpStatusCode.Created : HttpStatusCode.OK;
            if (response.StatusCode != expectedStatus)
            {
                var rejected = method == HttpMethod.Post && response.StatusCode == HttpStatusCode.UnprocessableEntity
                    && await IsValidationErrorAsync(response, cancellationToken);
                throw new MaxioException(operation, response.StatusCode, rejected);
            }

            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
                ?? throw new MaxioException(operation);
        }
        catch (Exception exception) when (exception is JsonException or HttpRequestException
            || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new MaxioException(operation);
        }
    }

    private static async Task<bool> IsValidationErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var error = await response.Content.ReadFromJsonAsync<ErrorListResponse>(JsonOptions, cancellationToken);
        return error is { Errors.Length: > 0, AdditionalProperties: null or { Count: 0 } };
    }
}
