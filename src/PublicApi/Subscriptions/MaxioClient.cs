using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly MaxioOptions _settings = options.Value;

    public async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken) =>
        (await SendAsync<MaxioSiteResponse>("site.json", cancellationToken)).Site;

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken)
    {
        const int pageSize = 200;
        var products = new List<MaxioProduct>();
        var familyHandle = Uri.EscapeDataString(_settings.ProductFamilyHandle ?? "");
        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{familyHandle}/products.json?page={page}&per_page={pageSize}";
            var items = await SendAsync<MaxioProductResponse[]>(path, cancellationToken);
            foreach (var item in items)
            {
                products.Add(item.Product);
            }

            if (items.Length < pageSize)
            {
                return products;
            }
        }
    }

    public async Task<MaxioProduct?> FindProductAsync(string handle, CancellationToken cancellationToken) =>
        (await FindAsync<MaxioProductResponse>($"products/handle/{Uri.EscapeDataString(handle)}.json", cancellationToken))?.Product;

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken) =>
        (await FindAsync<MaxioCustomerResponse>(CustomerLookup(reference), cancellationToken))?.Customer;

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken)
    {
        var result = await CreateAsync<MaxioCustomerResponse>("customers.json", new { customer },
            CustomerLookup(customer.Reference), cancellationToken);
        return result.Value.Customer;
    }

    public async Task<IReadOnlyList<MaxioSubscriptionResponse>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken) =>
        await SendAsync<MaxioSubscriptionResponse[]>($"customers/{customerId}/subscriptions.json", cancellationToken);

    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken) =>
        (await FindAsync<MaxioSubscriptionResponse>(SubscriptionLookup(reference), cancellationToken))?.Subscription;

    public async Task<(MaxioSubscription Subscription, bool Created)> CreateSubscriptionAsync(
        MaxioCreateSubscription subscription, CancellationToken cancellationToken)
    {
        var result = await CreateAsync<MaxioSubscriptionResponse>("subscriptions.json", new { subscription },
            SubscriptionLookup(subscription.Reference), cancellationToken);
        return (result.Value.Subscription, result.Created);
    }

    private static string CustomerLookup(string reference) => $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";

    private static string SubscriptionLookup(string reference) => $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";

    private async Task<T?> FindAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        try
        {
            return await SendAsync<T>(path, cancellationToken);
        }
        catch (MaxioException ex) when (ex.UpstreamStatus == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<(T Value, bool Created)> CreateAsync<T>(string path, object body, string lookupPath,
        CancellationToken cancellationToken) where T : class
    {
        try
        {
            return (await SendAsync<T>(path, cancellationToken, body), true);
        }
        catch (MaxioException ex) when (ex.CanRecoverCreate)
        {
            // Maxio enforces unique references. A competing or unacknowledged write can be recovered by lookup.
            var existing = await FindAsync<T>(lookupPath, cancellationToken);
            if (existing is not null)
            {
                return (existing, false);
            }

            throw;
        }
    }

    private async Task<T> SendAsync<T>(string path, CancellationToken cancellationToken, object? body = null) where T : class
    {
        var baseAddress = GetBaseAddress();
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, new Uri(baseAddress, path));
        var credential = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_settings.ApiKey}:x"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credential);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: JsonOptions);
        }

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new MaxioException(response.StatusCode, subscriptionRejected: path == "subscriptions.json");
            }

            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken) ?? throw new MaxioException();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioException(timedOut: true);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            throw new MaxioException();
        }
    }

    private Uri GetBaseAddress()
    {
        if (string.IsNullOrWhiteSpace(_settings.ApiKey) || string.IsNullOrWhiteSpace(_settings.ProductFamilyHandle))
        {
            throw new MaxioException(unconfigured: true);
        }

        var baseUrl = _settings.BaseUrl;
        if (string.IsNullOrEmpty(baseUrl) && _settings.Subdomain is { } subdomain &&
            Regex.IsMatch(subdomain, @"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?\z"))
        {
            baseUrl = $"https://{subdomain}.chargify.com";
        }

        if (Uri.TryCreate(baseUrl, UriKind.Absolute, out var address) &&
            address.Scheme is "https" or "http" && address.UserInfo.Length == 0 &&
            address.Query.Length == 0 && address.Fragment.Length == 0)
        {
            // Treat a configured base path as a directory, including when the override has no trailing slash.
            return address.AbsoluteUri.EndsWith('/') ? address : new Uri(address.AbsoluteUri + "/");
        }

        throw new MaxioException(unconfigured: true);
    }
}

internal sealed class MaxioException(HttpStatusCode? upstreamStatus = null, bool timedOut = false,
    bool unconfigured = false, bool subscriptionRejected = false) : Exception("Maxio billing request failed.")
{
    public HttpStatusCode? UpstreamStatus { get; } = upstreamStatus;
    public bool TimedOut { get; } = timedOut;
    public bool Unconfigured { get; } = unconfigured;
    public bool SubscriptionRejected { get; } = subscriptionRejected && upstreamStatus == HttpStatusCode.UnprocessableEntity;

    public bool CanRecoverCreate => !Unconfigured && (UpstreamStatus is null or HttpStatusCode.Conflict or
        HttpStatusCode.UnprocessableEntity || (int)UpstreamStatus >= 500);
}
