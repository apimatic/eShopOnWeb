using System;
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

// Wire projections of maxio-spec/maxio/components/schemas. Never return provider payloads to shoppers.
internal record ProductResponse(Product Product);
internal record Product(string? Handle, string Name, long? PriceInCents, int Interval, string IntervalUnit,
    DateTimeOffset? ArchivedAt, bool RequireCreditCard, ProductFamily? ProductFamily);
internal record ProductFamily(string Handle);
internal record CustomerResponse(Customer Customer);
internal record Customer(long Id, string Reference);
internal record SubscriptionResponse(MaxioSubscription Subscription);
internal record MaxioSubscription(long Id, string State, long? ProductPriceInCents, string Currency,
    DateTimeOffset? NextAssessmentAt, Product? Product, Customer Customer, string? Reference);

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
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:x"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    internal Task<ProductResponse[]> ProductsAsync(int page, int size, CancellationToken ct) =>
        SendAsync<ProductResponse[]>($"product_families/handle:{Uri.EscapeDataString(FamilyHandle)}/products.json?page={page}&per_page={size}", ct);

    internal async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var result = await SendAsync<CustomerResponse?>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", ct,
            onNotFound: () => null);
        if (result == null) return null;
        return result.Customer ?? throw new BillingException(BillingFailure.InvalidResponse);
    }

    internal Task<CustomerResponse> CreateCustomerAsync(string reference, string email, CancellationToken ct) =>
        // Identity stores no personal name. Use a neutral label for Maxio's required name fields.
        SendAsync<CustomerResponse>("customers.json", ct, new
        {
            customer = new { first_name = "eShop", last_name = "Shopper", email, reference }
        });

    internal Task<SubscriptionResponse[]> SubscriptionsAsync(long customerId, CancellationToken ct) =>
        SendAsync<SubscriptionResponse[]>($"customers/{customerId}/subscriptions.json", ct);

    internal Task<SubscriptionResponse> CreateSubscriptionAsync(long customerId, string handle, string reference, CancellationToken ct) =>
        SendAsync<SubscriptionResponse>("subscriptions.json", ct, new
        {
            subscription = new { customer_id = customerId, product_handle = handle, reference, payment_collection_method = "remittance" }
        });

    private async Task<T> SendAsync<T>(string path, CancellationToken ct, object? body = null, Func<T>? onNotFound = null) where T : class?
    {
        // Keep an override's path prefix even if the configured base has no trailing slash.
        var url = _http.BaseAddress!.AbsoluteUri.TrimEnd('/') + "/" + path;
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
        if (body != null) request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (onNotFound != null && response.StatusCode == HttpStatusCode.NotFound) return onNotFound();
            if (response.StatusCode == HttpStatusCode.UnprocessableEntity && body != null)
            {
                // Customer-Error-Response permits an object or an array; Error-List-Response uses an array.
                var error = await response.Content.ReadFromJsonAsync<JsonElement>(Json, ct);
                if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("errors", out var errors) &&
                    errors.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
                {
                    throw new BillingException(BillingFailure.Rejected);
                }
            }
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout || (int)response.StatusCode >= 500)
                throw new BillingException(BillingFailure.Unavailable);
            if (!response.IsSuccessStatusCode) throw new BillingException(BillingFailure.InvalidResponse);

            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new BillingException(BillingFailure.InvalidResponse);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(BillingFailure.Unavailable);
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
}
