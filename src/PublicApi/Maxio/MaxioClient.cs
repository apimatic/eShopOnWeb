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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> log)
{
    private const int PageSize = 200;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    internal string ProductFamilyHandle => options.Value.ProductFamilyHandle;

    internal async Task<string> GetSiteCurrencyAsync(CancellationToken cancellationToken) =>
        (await GetAsync<SiteEnvelope>("read site", "site.json", false, cancellationToken))?.Site?.Currency
            ?? throw BillingException.InvalidResponse();

    internal async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken)
    {
        var family = Uri.EscapeDataString(ProductFamilyHandle);
        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var batch = (await GetAsync<ProductEnvelope[]>("list plans",
                $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}", false, cancellationToken))!;
            foreach (var item in batch)
            {
                products.Add(item?.Product ?? throw BillingException.InvalidResponse());
            }

            if (batch.Length < PageSize)
            {
                return products;
            }
        }
    }

    internal async Task<MaxioProduct?> FindProductAsync(string handle, CancellationToken cancellationToken) =>
        (await GetAsync<ProductEnvelope>("read plan", $"products/handle/{Uri.EscapeDataString(handle)}.json",
            true, cancellationToken))?.Product;

    internal async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken) =>
        (await GetAsync<CustomerEnvelope>("find customer", $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            true, cancellationToken))?.Customer;

    internal async Task<MaxioCustomer> CreateCustomerAsync(string reference, string email, CancellationToken cancellationToken)
    {
        var customer = new
        {
            reference,
            email,
            firstName = email.Split('@', 2)[0],
            lastName = "Shopper"
        };
        return (await SendAsync<CustomerEnvelope>("create customer", HttpMethod.Post, "customers.json",
            JsonContent.Create(new { customer }, options: Json), false, cancellationToken))?.Customer
                ?? throw BillingException.InvalidResponse();
    }

    internal async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken) =>
        (await GetAsync<SubscriptionEnvelope>("find subscription",
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", true, cancellationToken))?.Subscription;

    internal async Task<MaxioSubscription> CreateSubscriptionAsync(long customerId, string productHandle, string reference,
        CancellationToken cancellationToken)
    {
        var subscription = new { customerId, productHandle, reference, paymentCollectionMethod = "remittance" };
        // Maxio suppresses duplicate writes with the same token for 60 minutes.
        var body = JsonContent.Create(new { subscription, uniquenessToken = reference }, options: Json);
        return (await SendAsync<SubscriptionEnvelope>("create subscription", HttpMethod.Post, "subscriptions.json",
            body, false, cancellationToken))?.Subscription ?? throw BillingException.InvalidResponse();
    }

    internal async Task<MaxioSubscription[]> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var subscriptions = (await GetAsync<SubscriptionEnvelope[]>("list subscriptions", $"customers/{customerId}/subscriptions.json",
            false, cancellationToken))!;
        return Array.ConvertAll(subscriptions, item => item?.Subscription ?? throw BillingException.InvalidResponse());
    }

    private Task<T?> GetAsync<T>(string operation, string path, bool allowNotFound, CancellationToken cancellationToken) where T : class =>
        SendAsync<T>(operation, HttpMethod.Get, path, null, allowNotFound, cancellationToken);

    private async Task<T?> SendAsync<T>(string operation, HttpMethod method, string path, HttpContent? content,
        bool allowNotFound, CancellationToken cancellationToken) where T : class
    {
        using var request = new HttpRequestMessage { Method = method, Content = content };
        var baseAddress = options.Value.GetBaseAddress().AbsoluteUri;
        request.RequestUri = new Uri(baseAddress.EndsWith('/') ? baseAddress + path : $"{baseAddress}/{path}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.Value.ApiKey}:X")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw BuildResponseError(operation, method, response.StatusCode);
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken) ?? throw BillingException.InvalidResponse();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            log.LogWarning("Maxio operation {Operation} timed out", operation);
            throw new BillingException(StatusCodes.Status504GatewayTimeout, "Billing did not respond in time. Retry the same request.");
        }
        catch (HttpRequestException)
        {
            log.LogWarning("Maxio operation {Operation} failed to connect", operation);
            throw BillingException.Unavailable("Billing is temporarily unavailable.");
        }
        catch (JsonException)
        {
            log.LogWarning("Maxio operation {Operation} returned invalid JSON", operation);
            throw BillingException.InvalidResponse();
        }
    }

    private BillingException BuildResponseError(string operation, HttpMethod method, HttpStatusCode status)
    {
        log.LogWarning("Maxio operation {Operation} returned HTTP {StatusCode}", operation, (int)status);
        if (method == HttpMethod.Post && status == HttpStatusCode.UnprocessableEntity)
        {
            return new BillingException(StatusCodes.Status422UnprocessableEntity, "Billing could not accept the enrollment.", status);
        }

        if (status is HttpStatusCode.Conflict or HttpStatusCode.TooManyRequests || (int)status >= 500)
        {
            return new BillingException(StatusCodes.Status503ServiceUnavailable, "Billing is temporarily unavailable. Retry the same request.", status);
        }

        return BillingException.InvalidResponse();
    }
}
