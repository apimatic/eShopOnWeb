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
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
{
    private const int PageSize = 200;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    public static void Configure(HttpClient client, MaxioOptions settings)
    {
        var baseUrl = settings.BaseUrl;
        if (baseUrl is null && !string.IsNullOrWhiteSpace(settings.Subdomain) &&
            Uri.CheckHostName(settings.Subdomain) == UriHostNameType.Dns && !settings.Subdomain.Contains('.'))
        {
            baseUrl = $"https://{settings.Subdomain}.chargify.com/";
        }

        if (string.IsNullOrWhiteSpace(settings.ApiKey) || string.IsNullOrWhiteSpace(settings.ProductFamilyHandle) ||
            !Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseAddress) ||
            (baseAddress.Scheme != Uri.UriSchemeHttps && !(baseAddress.IsLoopback && baseAddress.Scheme == Uri.UriSchemeHttp)) ||
            baseAddress.UserInfo.Length != 0 || baseAddress.Query.Length != 0 || baseAddress.Fragment.Length != 0)
        {
            throw new MaxioException(HttpStatusCode.ServiceUnavailable, "Maxio billing is not configured.");
        }

        client.BaseAddress = baseAddress;
        client.Timeout = TimeSpan.FromSeconds(20);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:X")));
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken)
    {
        var family = Uri.EscapeDataString(options.Value.ProductFamilyHandle!);
        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{family}/products.json?include_archived=false&per_page={PageSize}&page={page}";
            var batch = await SendAsync<MaxioProductResponse[]>(HttpMethod.Get, path, cancellationToken);
            foreach (var item in batch)
            {
                products.Add(item?.Product ?? throw MaxioException.InvalidResponse());
            }

            if (batch.Length < PageSize)
            {
                return products;
            }
        }
    }

    public async Task<MaxioSite> ReadSiteAsync(CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSiteResponse>(HttpMethod.Get, "site.json", cancellationToken);
        return response.Site ?? throw MaxioException.InvalidResponse();
    }

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
            var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Get, path, cancellationToken);
            return response.Customer ?? throw MaxioException.InvalidResponse();
        }
        catch (MaxioException ex) when (ex.UpstreamStatus == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(string reference, string firstName, string lastName, string email,
        CancellationToken cancellationToken)
    {
        var body = new { Customer = new { Reference = reference, FirstName = firstName, LastName = lastName, Email = email } };
        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Post, "customers.json", cancellationToken, body);
        return response.Customer ?? throw MaxioException.InvalidResponse();
    }

    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
            var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Get, path, cancellationToken);
            return response.Subscription ?? throw MaxioException.InvalidResponse();
        }
        catch (MaxioException ex) when (ex.UpstreamStatus == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(long customerId, string productHandle,
        string reference, string uniquenessToken, string paymentCollectionMethod, CancellationToken cancellationToken)
    {
        var body = new
        {
            Subscription = new
            {
                CustomerId = customerId,
                ProductHandle = productHandle,
                Reference = reference,
                PaymentCollectionMethod = paymentCollectionMethod
            },
            UniquenessToken = uniquenessToken
        };
        var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Post, "subscriptions.json", cancellationToken, body);
        return response.Subscription ?? throw MaxioException.InvalidResponse();
    }

    public Task<MaxioSubscriptionResponse[]> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken) =>
        SendAsync<MaxioSubscriptionResponse[]>(HttpMethod.Get, $"customers/{customerId}/subscriptions.json", cancellationToken);

    private async Task<T> SendAsync<T>(HttpMethod method, string path, CancellationToken cancellationToken, object? body = null)
        where T : class
    {
        // Keep the base path of overrides with or without a trailing slash.
        var address = new Uri($"{http.BaseAddress!.AbsoluteUri.TrimEnd('/')}/{path}");
        using var request = new HttpRequestMessage(method, address);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: JsonOptions);
        }

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw response.StatusCode switch
                {
                    HttpStatusCode.TooManyRequests => new MaxioException(HttpStatusCode.ServiceUnavailable,
                        "Maxio is temporarily limiting billing requests.", response.StatusCode,
                        response.Headers.RetryAfter ?? new RetryConditionHeaderValue(TimeSpan.FromMinutes(2))),
                    HttpStatusCode.Conflict when method == HttpMethod.Post => new MaxioException(HttpStatusCode.Conflict,
                        "The billing request was already submitted. Retry to check its result.", response.StatusCode),
                    HttpStatusCode.UnprocessableEntity when method == HttpMethod.Post =>
                        new MaxioException(HttpStatusCode.UnprocessableEntity, "Maxio declined the enrollment request.", response.StatusCode),
                    _ => new MaxioException(HttpStatusCode.BadGateway, "Maxio could not complete the billing request.", response.StatusCode)
                };
            }

            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
                ?? throw MaxioException.InvalidResponse();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioException(HttpStatusCode.GatewayTimeout, "Maxio did not respond in time. Retry to check the billing request.");
        }
        catch (HttpRequestException)
        {
            throw new MaxioException(HttpStatusCode.BadGateway, "Maxio could not be reached. Retry to check the billing request.");
        }
        catch (JsonException)
        {
            throw MaxioException.InvalidResponse();
        }
    }
}
