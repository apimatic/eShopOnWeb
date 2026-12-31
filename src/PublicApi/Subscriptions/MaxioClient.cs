using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioClient
{
    private const int PageSize = 200;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly HttpClient _http;
    private readonly MaxioOptions _settings;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
    {
        _http = http;
        _settings = options.Value;
        _http.Timeout = TimeSpan.FromSeconds(20);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    internal async Task<MaxioSite> ReadSiteAsync(CancellationToken cancellationToken)
    {
        var site = (await GetAsync<MaxioSiteResponse>("site.json", "readSite", cancellationToken)).Site;
        return site is { Id: > 0 } && !string.IsNullOrEmpty(site.Currency) ? site : throw InvalidResponse("readSite");
    }

    internal async Task<List<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken)
    {
        const string operation = "listProductsForProductFamily";
        if (string.IsNullOrWhiteSpace(_settings.ProductFamilyHandle))
        {
            throw ConfigurationError();
        }

        var family = Uri.EscapeDataString(_settings.ProductFamilyHandle);
        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var path = FormattableString.Invariant($"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}");
            var items = await GetAsync<MaxioProductResponse[]>(path, operation, cancellationToken);
            foreach (var item in items)
            {
                if (item?.Product is not { Interval: > 0 } product || string.IsNullOrEmpty(product.Name) ||
                    string.IsNullOrEmpty(product.IntervalUnit))
                {
                    throw InvalidResponse(operation);
                }

                products.Add(product);
            }

            if (items.Length < PageSize)
            {
                return products;
            }
        }
    }

    internal async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        const string operation = "readCustomerByReference";
        var path = QueryHelpers.AddQueryString("customers/lookup.json", "reference", reference);
        using var response = await SendAsync(HttpMethod.Get, path, operation, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        var body = await ReadAsync<MaxioCustomerResponse>(response, HttpStatusCode.OK, operation, cancellationToken);
        return ValidateCustomer(body.Customer, reference, operation);
    }

    internal async Task<MaxioCustomer> CreateCustomerAsync(MaxioNewCustomer customer, CancellationToken cancellationToken)
    {
        const string operation = "createCustomer";
        using var response = await SendAsync(HttpMethod.Post, "customers.json", operation, cancellationToken,
            JsonContent.Create(new MaxioCustomerRequest(customer), options: JsonOptions));
        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // Customer references are unique at Maxio. A concurrent request may have created it.
            return await FindCustomerAsync(customer.Reference, cancellationToken) ?? throw UpstreamError(operation, response.StatusCode);
        }

        var body = await ReadAsync<MaxioCustomerResponse>(response, HttpStatusCode.Created, operation, cancellationToken);
        return ValidateCustomer(body.Customer, customer.Reference, operation);
    }

    internal async Task<List<MaxioSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        const string operation = "listCustomerSubscriptions";
        var path = FormattableString.Invariant($"customers/{customerId}/subscriptions.json");
        var rows = await GetAsync<MaxioSubscriptionResponse[]>(path, operation, cancellationToken);
        var subscriptions = new List<MaxioSubscription>(rows.Length);
        foreach (var row in rows)
        {
            subscriptions.Add(ValidateSubscription(row?.Subscription, customerId, operation));
        }
        return subscriptions;
    }

    internal async Task<MaxioSubscription?> CreateSubscriptionAsync(MaxioNewSubscription subscription)
    {
        const string operation = "createSubscription";
        // Complete the write even if the caller disconnects. HttpClient bounds its duration.
        using var response = await SendAsync(HttpMethod.Post, "subscriptions.json", operation, CancellationToken.None,
            JsonContent.Create(new MaxioSubscriptionRequest(subscription), options: JsonOptions));
        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            var error = await ReadAsync<MaxioErrorList>(response, HttpStatusCode.UnprocessableEntity, operation, CancellationToken.None);
            if (error.Errors is not { Length: > 0 })
            {
                throw InvalidResponse(operation);
            }
            return null;
        }

        var body = await ReadAsync<MaxioSubscriptionResponse>(response, HttpStatusCode.Created, operation, CancellationToken.None);
        var created = ValidateSubscription(body.Subscription, subscription.CustomerId, operation);
        if (created.Reference != subscription.Reference || created.Product?.Handle != subscription.ProductHandle ||
            created.ProductPriceInCents is null)
        {
            throw InvalidResponse(operation);
        }
        return created;
    }

    private async Task<T> GetAsync<T>(string path, string operation, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, path, operation, cancellationToken);
        return await ReadAsync<T>(response, HttpStatusCode.OK, operation, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string operation,
        CancellationToken cancellationToken, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        if (string.IsNullOrWhiteSpace(_settings.ApiKey))
        {
            throw ConfigurationError();
        }

        var address = GetBaseAddress().AbsoluteUri;
        request.RequestUri = new Uri(address.EndsWith('/') ? address + path : $"{address}/{path}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_settings.ApiKey}:x")));
        try
        {
            return await _http.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException)
        {
            throw new BillingException(StatusCodes.Status502BadGateway, "Maxio could not be reached.", operation);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingException(StatusCodes.Status504GatewayTimeout, "Maxio did not respond in time.", operation);
        }
    }

    private Uri GetBaseAddress()
    {
        var address = _settings.BaseUrl;
        if (address is null or "")
        {
            if (string.IsNullOrWhiteSpace(_settings.Subdomain) || _settings.Subdomain.Contains('.') ||
                Uri.CheckHostName(_settings.Subdomain) != UriHostNameType.Dns)
            {
                throw ConfigurationError();
            }
            address = $"https://{_settings.Subdomain}.chargify.com";
        }

        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("https" or "http") || uri.UserInfo.Length > 0 || uri.Host.Length == 0 ||
            uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            throw ConfigurationError();
        }

        return uri;
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, HttpStatusCode expectedStatus,
        string operation, CancellationToken cancellationToken)
    {
        if (response.StatusCode != expectedStatus)
        {
            throw UpstreamError(operation, response.StatusCode);
        }

        try
        {
            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken) ?? throw InvalidResponse(operation);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            throw InvalidResponse(operation);
        }
    }

    private static MaxioCustomer ValidateCustomer(MaxioCustomer? customer, string reference, string operation) =>
        customer is { Id: > 0 } && customer.Reference == reference ? customer : throw InvalidResponse(operation);

    private static MaxioSubscription ValidateSubscription(MaxioSubscription? subscription, long customerId, string operation) =>
        subscription is { Id: > 0 } && subscription.Customer?.Id == customerId &&
        !string.IsNullOrEmpty(subscription.State) && !string.IsNullOrEmpty(subscription.Currency)
            ? subscription : throw InvalidResponse(operation);

    private static BillingException ConfigurationError() =>
        new(StatusCodes.Status503ServiceUnavailable, "Subscription billing is unavailable.");

    private static BillingException InvalidResponse(string operation) =>
        new(StatusCodes.Status502BadGateway, "Maxio returned an unexpected response.", operation);

    private static BillingException UpstreamError(string operation, HttpStatusCode status) =>
        status == HttpStatusCode.TooManyRequests || status == HttpStatusCode.ServiceUnavailable
            ? new(StatusCodes.Status503ServiceUnavailable, "Maxio is temporarily unavailable.", operation, (int)status)
            : new(StatusCodes.Status502BadGateway, "Maxio could not complete the request.", operation, (int)status);
}
