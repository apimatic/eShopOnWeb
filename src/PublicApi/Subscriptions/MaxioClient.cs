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

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class MaxioClient(HttpClient client, IOptions<MaxioOptions> options)
{
    private const int PageSize = 200;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    public string ProductFamilyHandle => options.Value.ProductFamilyHandle ?? string.Empty;

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken)
    {
        var products = new List<MaxioProduct>();
        var path = $"product_families/handle:{Uri.EscapeDataString(ProductFamilyHandle)}/products.json";
        for (var page = 1; ; page++)
        {
            var entries = await GetAsync<MaxioProductEnvelope[]>(
                FormattableString.Invariant($"{path}?page={page}&per_page={PageSize}"),
                "list products", cancellationToken);

            foreach (var entry in entries)
            {
                products.Add(entry.Product);
            }

            if (entries.Length < PageSize)
            {
                return products;
            }
        }
    }

    public async Task<MaxioSite> ReadSiteAsync(CancellationToken cancellationToken)
    {
        var response = await GetAsync<MaxioSiteEnvelope>("site.json", "read site", cancellationToken);
        return response.Site;
    }

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioCustomerEnvelope>(HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", "find customer",
            cancellationToken, allowNotFound: true);
        return response?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(string reference, string email,
        string firstName, string lastName, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioCustomerEnvelope>(HttpMethod.Post, "customers.json",
            "create customer", cancellationToken, new
            {
                Customer = new { Reference = reference, Email = email, FirstName = firstName, LastName = lastName },
                UniquenessToken = reference
            });
        return response!.Customer;
    }

    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSubscriptionEnvelope>(HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", "find subscription",
            cancellationToken, allowNotFound: true);
        return response?.Subscription;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(long customerId, string productHandle,
        string reference, string paymentCollectionMethod, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json",
            "create subscription", cancellationToken, new
            {
                Subscription = new
                {
                    CustomerId = customerId,
                    ProductHandle = productHandle,
                    Reference = reference,
                    PaymentCollectionMethod = paymentCollectionMethod
                },
                UniquenessToken = reference
            });
        return response!.Subscription;
    }

    public Task<MaxioSubscriptionEnvelope[]> ListCustomerSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken)
    {
        return GetAsync<MaxioSubscriptionEnvelope[]>(
            FormattableString.Invariant($"customers/{customerId}/subscriptions.json"),
            "list customer subscriptions", cancellationToken);
    }

    private async Task<T> GetAsync<T>(string path, string operation, CancellationToken cancellationToken)
        where T : class
    {
        return (await SendAsync<T>(HttpMethod.Get, path, operation, cancellationToken))!;
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, string operation,
        CancellationToken cancellationToken, object? body = null, bool allowNotFound = false)
        where T : class
    {
        client.BaseAddress ??= options.Value.GetBaseAddress();
        // Preserve configured path prefixes with or without a trailing slash on the override.
        var uri = new Uri($"{client.BaseAddress.AbsoluteUri.TrimEnd('/')}/{path}");
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.Value.ApiKey}:X")));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: JsonOptions);
        }

        try
        {
            using var response = await client.SendAsync(request, cancellationToken);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new MaxioException(operation, response.StatusCode,
                    retryAfter: response.Headers.RetryAfter,
                    writeRejected: method == HttpMethod.Post &&
                        response.StatusCode == HttpStatusCode.UnprocessableEntity);
            }

            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
                ?? throw new MaxioException(operation);
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException ||
            exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new MaxioException(operation);
        }
    }
}
