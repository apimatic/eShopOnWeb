using System;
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

internal sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }
}

internal sealed class MaxioException(string operation, HttpStatusCode? status = null, bool rejected = false)
    : Exception("The Maxio operation could not be completed.")
{
    public string Operation { get; } = operation;
    public HttpStatusCode? Status { get; } = status;
    public bool Rejected { get; } = rejected;
}

internal sealed class MaxioClient(IHttpClientFactory clientFactory, IOptions<MaxioOptions> options)
{
    public const string ClientName = "Maxio";
    public const int PageSize = 200; // components/parameters/per-page.yaml
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly MaxioOptions _settings = options.Value;

    public string FamilyHandle => !string.IsNullOrWhiteSpace(_settings.ProductFamilyHandle)
        ? _settings.ProductFamilyHandle : throw new MaxioException("configuration");

    // Preserve any override path prefix; relative Uri resolution would discard its
    // last segment when the configured base does not end in a slash.
    public string BaseUrl
    {
        get
        {
            var value = _settings.BaseUrl;
            if (string.IsNullOrEmpty(value))
            {
                if (string.IsNullOrEmpty(_settings.Subdomain) || _settings.Subdomain.Contains('.') ||
                    Uri.CheckHostName(_settings.Subdomain) != UriHostNameType.Dns)
                {
                    throw new MaxioException("configuration");
                }
                value = $"https://{_settings.Subdomain}.chargify.com";
            }
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || value != value.Trim() ||
                (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) ||
                uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            {
                throw new MaxioException("configuration");
            }
            return value.TrimEnd('/');
        }
    }

    public async Task<Site> ReadSiteAsync(CancellationToken ct) =>
        (await GetAsync<SiteEnvelope>("readSite", "site.json", ct)).Site;

    public Task<ProductEnvelope[]> ListProductsAsync(int page, CancellationToken ct) =>
        GetAsync<ProductEnvelope[]>("listProductsForProductFamily",
            FormattableString.Invariant($"product_families/handle:{Uri.EscapeDataString(FamilyHandle)}/products.json?page={page}&per_page={PageSize}"), ct);

    public async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        const string operation = "readCustomerByReference";
        var result = await SendAsync<CustomerEnvelope>(operation, "customers/lookup.json?reference=" + Uri.EscapeDataString(reference),
            HttpStatusCode.OK, ct, allowNotFound: true);
        return result is null ? null : result.Customer ?? throw new MaxioException(operation);
    }

    public async Task<Customer> CreateCustomerAsync(CreateCustomer customer, CancellationToken ct) =>
        (await SendAsync<CustomerEnvelope>("createCustomer", "customers.json", HttpStatusCode.Created, ct,
            JsonContent.Create(new CreateCustomerRequest(customer), options: Json)))!.Customer;

    public async Task<Subscription?> FindSubscriptionAsync(string reference, CancellationToken ct)
    {
        const string operation = "findSubscription";
        var result = await SendAsync<SubscriptionEnvelope>(operation, "subscriptions/lookup.json?reference=" + Uri.EscapeDataString(reference),
            HttpStatusCode.OK, ct, allowNotFound: true);
        return result is null ? null : result.Subscription ?? throw new MaxioException(operation);
    }

    public Task<SubscriptionEnvelope[]> ListSubscriptionsAsync(int customerId, CancellationToken ct) =>
        GetAsync<SubscriptionEnvelope[]>("listCustomerSubscriptions", FormattableString.Invariant($"customers/{customerId}/subscriptions.json"), ct);

    public async Task<Subscription> CreateSubscriptionAsync(CreateSubscription subscription, CancellationToken ct) =>
        (await SendAsync<SubscriptionEnvelope>("createSubscription", "subscriptions.json", HttpStatusCode.Created, ct,
            JsonContent.Create(new CreateSubscriptionRequest(subscription), options: Json)))!.Subscription;

    private async Task<T> GetAsync<T>(string operation, string path, CancellationToken ct) where T : class =>
        (await SendAsync<T>(operation, path, HttpStatusCode.OK, ct))!;

    private async Task<T?> SendAsync<T>(string operation, string path, HttpStatusCode successStatus, CancellationToken ct,
        HttpContent? content = null, bool allowNotFound = false) where T : class
    {
        using var request = new HttpRequestMessage(content is null ? HttpMethod.Get : HttpMethod.Post, (Uri?)null) { Content = content };
        if (string.IsNullOrWhiteSpace(_settings.ApiKey))
            throw new MaxioException("configuration");

        request.RequestUri = new Uri($"{BaseUrl}/{path}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(_settings.ApiKey + ":x")));
        request.Headers.Accept.ParseAdd("application/json");

        try
        {
            using var client = clientFactory.CreateClient(ClientName);
            // Default completion buffers the body within the client's timeout.
            using var response = await client.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.NotFound && allowNotFound)
                return null;
            if (response.StatusCode == HttpStatusCode.UnprocessableEntity && content is not null)
            {
                // Customer-Error-Response permits an object or a string array;
                // Subscription create uses Error-List-Response (a string array).
                var error = await response.Content.ReadFromJsonAsync<ValidationError>(Json, ct);
                var kind = error?.Errors.ValueKind;
                var rejected = kind == JsonValueKind.Array || (operation == "createCustomer" && kind == JsonValueKind.Object);
                throw new MaxioException(operation, response.StatusCode, rejected);
            }
            if (response.StatusCode != successStatus)
                throw new MaxioException(operation, response.StatusCode);

            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new MaxioException(operation);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or System.IO.IOException ||
                                   (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            // Do not log request/response content (credentials and customer details).
            throw new MaxioException(operation);
        }
    }
}
