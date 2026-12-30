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

// Wire models are projections of maxio-spec/maxio/components/schemas.
internal record ProductFamily(string? Handle);
internal record Product(string? Handle, string? Name, long? PriceInCents, int? Interval,
    string? IntervalUnit, DateTimeOffset? ArchivedAt, bool RequireCreditCard, ProductFamily? ProductFamily);
internal record Customer(long Id, string? Reference);
internal record Subscription(long Id, Customer? Customer, Product? Product, long? ProductPriceInCents,
    string? Currency, string? State, DateTimeOffset? NextAssessmentAt);
internal record ProductResponse(Product Product);
internal record CustomerResponse(Customer Customer);
internal record SubscriptionResponse(Subscription Subscription);

public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly HttpClient _http;
    internal string FamilyHandle { get; }

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
    {
        var settings = options.Value;
        var address = settings.GetBaseAddress();
        if (address == null || string.IsNullOrWhiteSpace(settings.ApiKey) ||
            string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
        {
            throw new BillingException(BillingFailure.Unavailable);
        }

        FamilyHandle = settings.ProductFamilyHandle;
        _http = http;
        _http.BaseAddress = address;
        _http.Timeout = TimeSpan.FromSeconds(15);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(settings.ApiKey + ":x")));
    }

    internal async Task<List<Product>> ListProductsAsync(CancellationToken token)
    {
        const int pageSize = 200;
        var products = new List<Product>();
        var family = Uri.EscapeDataString(FamilyHandle);
        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{family}/products.json?page={page}&per_page={pageSize}&include_archived=false";
            var items = await SendAsync<ProductResponse[]>(path, null, token);
            foreach (var item in items)
            {
                products.Add(item?.Product ?? throw new BillingException(BillingFailure.InvalidResponse));
            }

            if (items.Length < pageSize)
            {
                return products;
            }
        }
    }

    internal async Task<Customer?> FindCustomerAsync(string reference, CancellationToken token)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await SendAsync<CustomerResponse?>(path, null, token, onNotFound: () => null);
        return response == null ? null : ValidateCustomer(response.Customer, reference);
    }

    internal async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken token)
    {
        // Identity has no given/family name fields. Maxio requires both.
        var body = new { customer = new { reference, email, first_name = "eShop", last_name = "Shopper" } };
        var response = await SendAsync<CustomerResponse>("customers.json", body, token);
        return ValidateCustomer(response.Customer, reference);
    }

    private static Customer ValidateCustomer(Customer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference
            ? customer : throw new BillingException(BillingFailure.InvalidResponse);

    internal Task<SubscriptionResponse[]> ListSubscriptionsAsync(long customerId, CancellationToken token) =>
        SendAsync<SubscriptionResponse[]>($"customers/{customerId}/subscriptions.json", null, token);

    internal Task<SubscriptionResponse> CreateSubscriptionAsync(long customerId, string handle,
        string reference, CancellationToken token) =>
        SendAsync<SubscriptionResponse>("subscriptions.json",
            new
            {
                subscription = new
                {
                    customer_id = customerId,
                    product_handle = handle,
                    reference,
                    // Automatic collection attempts to charge the initial balance immediately.
                    payment_collection_method = "remittance"
                }
            }, token);

    private async Task<T> SendAsync<T>(string path, object? body, CancellationToken token, Func<T>? onNotFound = null)
        where T : class?
    {
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, path);
        if (body != null)
        {
            request.Content = JsonContent.Create(body, options: Json);
        }

        try
        {
            using var response = await _http.SendAsync(request, token);
            if (onNotFound != null && response.StatusCode == HttpStatusCode.NotFound)
            {
                return onNotFound();
            }

            if (body != null && response.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                // Customer-Error-Response has an object or array, Error-List-Response an array.
                // Messages can contain private customer data. Never forward them to the caller.
                var error = await response.Content.ReadFromJsonAsync<ErrorResponse>(Json, token);
                throw new BillingException(error?.Errors.ValueKind is JsonValueKind.Array or JsonValueKind.Object
                    ? BillingFailure.Rejected : BillingFailure.InvalidResponse);
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new BillingException(response.StatusCode == HttpStatusCode.TooManyRequests ||
                    (int)response.StatusCode >= 500 ? BillingFailure.Unavailable : BillingFailure.InvalidResponse);
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, token)
                ?? throw new BillingException(BillingFailure.InvalidResponse);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new BillingException(BillingFailure.Timeout);
        }
        catch (HttpRequestException)
        {
            throw new BillingException(BillingFailure.Unavailable);
        }
        catch (JsonException)
        {
            throw new BillingException(BillingFailure.InvalidResponse);
        }
    }

    private record ErrorResponse(JsonElement Errors);
}
