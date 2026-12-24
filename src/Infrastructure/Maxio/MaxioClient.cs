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
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// Hand-written subset of maxio-spec/maxio/openapi.yaml.
public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly HttpClient _http;
    internal string FamilyHandle { get; }

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
    {
        var settings = options.Value;
        FamilyHandle = settings.ProductFamilyHandle;
        _http = http;
        _http.BaseAddress = settings.GetBaseAddress();
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:x")));
    }

    internal async Task<string> GetCurrencyAsync(CancellationToken ct)
    {
        var response = await SendAsync<SiteResponse>("site.json", ct);
        return response?.Site?.Currency ?? throw new BillingException(BillingFailure.InvalidResponse);
    }

    internal async Task<List<Product>> GetProductsAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var products = new List<Product>();
        var family = Uri.EscapeDataString(FamilyHandle);
        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{family}/products.json?page={page}&per_page={pageSize}&include_archived=false";
            var batch = await SendAsync<ProductResponse[]>(path, ct);
            foreach (var item in batch!)
                products.Add(item?.Product ?? throw new BillingException(BillingFailure.InvalidResponse));

            if (batch.Length < pageSize) return products;
        }
    }

    internal async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var response = await SendAsync<CustomerResponse>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", ct, allowMissing: true);
        return response == null ? null : ValidateCustomer(response.Customer, reference);
    }

    internal async Task<Customer> CreateCustomerAsync(CreateCustomer customer, CancellationToken ct)
    {
        var response = await SendAsync<CustomerResponse>("customers.json", ct, new CreateCustomerRequest(customer));
        return ValidateCustomer(response!.Customer, customer.Reference);
    }

    private static Customer ValidateCustomer(Customer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference
            ? customer : throw new BillingException(BillingFailure.InvalidResponse);

    internal async Task<SubscriptionResponse[]> GetSubscriptionsAsync(long customerId, CancellationToken ct) =>
        (await SendAsync<SubscriptionResponse[]>($"customers/{customerId}/subscriptions.json", ct))!;

    internal async Task<Subscription> CreateSubscriptionAsync(CreateSubscription subscription, CancellationToken ct)
    {
        var response = await SendAsync<SubscriptionResponse>("subscriptions.json", ct, new CreateSubscriptionRequest(subscription));
        return response?.Subscription ?? throw new BillingException(BillingFailure.InvalidResponse);
    }

    private async Task<T?> SendAsync<T>(string path, CancellationToken ct, object? body = null, bool allowMissing = false)
        where T : class
    {
        // Preserve a configured base path even when BaseUrl doesn't end in a slash.
        var address = _http.BaseAddress!.AbsoluteUri;
        var url = address + (address.EndsWith('/') ? "" : "/") + path;
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
        if (body != null) request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (response.StatusCode == HttpStatusCode.UnprocessableEntity && body != null)
            {
                var error = await response.Content.ReadFromJsonAsync<ErrorResponse>(Json, ct);
                if (error?.Errors.ValueKind == JsonValueKind.Array ||
                    (body is CreateCustomerRequest && error?.Errors.ValueKind == JsonValueKind.Object))
                    throw new BillingException(BillingFailure.Rejected);
            }
            if (!response.IsSuccessStatusCode)
                throw new BillingException(response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout
                    || (int)response.StatusCode >= 500 ? BillingFailure.Unavailable : BillingFailure.InvalidResponse);

            return await response.Content.ReadFromJsonAsync<T>(Json, ct)
                ?? throw new BillingException(BillingFailure.InvalidResponse);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(BillingFailure.Unavailable, ex);
        }
        catch (HttpRequestException ex)
        {
            throw new BillingException(BillingFailure.Unavailable, ex);
        }
        catch (JsonException ex)
        {
            throw new BillingException(BillingFailure.InvalidResponse, ex);
        }
    }
}
