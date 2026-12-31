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

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly HttpClient _http;
    private readonly MaxioOptions _options;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
    {
        _http = http;
        _options = options.Value;
    }

    internal string Family => _options.ProductFamilyHandle;

    internal async Task<IReadOnlyList<Product>> ListProductsAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var path = $"product_families/handle:{Uri.EscapeDataString(Family)}/products.json";
        var products = new List<Product>();
        for (var page = 1; ; page++)
        {
            var items = await SendAsync<ProductResponse[]>($"{path}?page={page}&per_page={pageSize}", ct);
            foreach (var item in items)
                products.Add(item?.Product ?? throw InvalidResponse());

            if (items.Length < pageSize)
                return products;
        }
    }

    internal async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await SendAsync<CustomerResponse>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", ct);
            return ValidateCustomer(response.Customer, reference);
        }
        catch (MaxioException ex) when (ex.Failure == MaxioFailure.NotFound)
        {
            return null;
        }
    }

    internal async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        // The Identity model has no personal names. Maxio requires both fields.
        var request = new CreateCustomerRequest(new CreateCustomer(reference, email, "eShop", "Shopper"));
        var response = await SendAsync<CustomerResponse>("customers.json", ct, request);
        return ValidateCustomer(response.Customer, reference);
    }

    private static Customer ValidateCustomer(Customer customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference ? customer : throw InvalidResponse();

    internal Task<SubscriptionResponse[]> ListSubscriptionsAsync(long customerId, CancellationToken ct) =>
        SendAsync<SubscriptionResponse[]>($"customers/{customerId}/subscriptions.json", ct);

    internal async Task<Subscription> CreateSubscriptionAsync(CreateSubscription subscription, CancellationToken ct)
    {
        var response = await SendAsync<SubscriptionResponse>("subscriptions.json", ct, new CreateSubscriptionRequest(subscription));
        return response.Subscription ?? throw InvalidResponse();
    }

    private async Task<T> SendAsync<T>(string path, CancellationToken ct, object? body = null) where T : class
    {
        // Preserve an override's path prefix with or without a trailing slash.
        var address = _options.GetBaseAddress().AbsoluteUri.TrimEnd('/') + "/" + path;
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, address);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes(_options.ApiKey + ":x"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        if (body != null)
            request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.UnprocessableEntity && body != null)
            {
                var error = await response.Content.ReadFromJsonAsync<ErrorResponse>(Json, ct);
                if (error?.Errors.ValueKind == JsonValueKind.Array ||
                    (body is CreateCustomerRequest && error?.Errors.ValueKind == JsonValueKind.Object))
                    throw new MaxioException(MaxioFailure.Rejected);

                throw InvalidResponse();
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new MaxioException(response.StatusCode switch
                {
                    HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => MaxioFailure.Unavailable,
                    HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => MaxioFailure.Timeout,
                    HttpStatusCode.Conflict => MaxioFailure.Conflict,
                    HttpStatusCode.NotFound => MaxioFailure.NotFound,
                    _ => MaxioFailure.InvalidResponse
                });
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw InvalidResponse();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new MaxioException(MaxioFailure.Timeout);
        }
        catch (HttpRequestException)
        {
            throw new MaxioException(MaxioFailure.Unavailable);
        }
        catch (JsonException)
        {
            throw InvalidResponse();
        }
    }

    internal static MaxioException InvalidResponse() => new(MaxioFailure.InvalidResponse);
}
