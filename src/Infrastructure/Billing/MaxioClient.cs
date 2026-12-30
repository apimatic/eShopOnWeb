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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly HttpClient _http;
    private readonly ILogger<MaxioClient> _logger;
    internal string FamilyHandle { get; }

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        var settings = options.Value;
        if (string.IsNullOrWhiteSpace(settings.ApiKey) || string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
        {
            throw new BillingException(BillingFailure.Unavailable);
        }

        FamilyHandle = settings.ProductFamilyHandle;
        _logger = logger;
        _http = http;
        _http.BaseAddress = settings.GetBaseAddress();
        _http.Timeout = TimeSpan.FromSeconds(15);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:x"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    }

    internal Task<SiteResponse> GetSiteAsync(CancellationToken ct) =>
        SendAsync<SiteResponse>("site.json", ct);

    internal Task<ProductResponse[]> GetProductsAsync(int page, int perPage, CancellationToken ct) =>
        SendAsync<ProductResponse[]>($"product_families/handle:{Uri.EscapeDataString(FamilyHandle)}/products.json" +
            $"?page={page}&per_page={perPage}&include_archived=false", ct);

    internal async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var response = await SendAsync<CustomerResponse?>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            ct, onNotFound: () => null);
        return response == null ? null : ValidateCustomer(response.Customer, reference);
    }

    internal async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        // IdentityUser has no first/last name. Do not guess a legal name from an email address.
        var request = new { customer = new { first_name = "eShop", last_name = "Shopper", email, reference } };
        var response = await SendAsync<CustomerResponse>("customers.json", ct, request);
        return ValidateCustomer(response.Customer, reference);
    }

    private static Customer ValidateCustomer(Customer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference
            ? customer : throw new BillingException(BillingFailure.InvalidResponse);

    internal Task<SubscriptionResponse[]> ListSubscriptionsAsync(long customerId, CancellationToken ct) =>
        SendAsync<SubscriptionResponse[]>($"customers/{customerId}/subscriptions.json", ct);

    internal Task<SubscriptionResponse> CreateSubscriptionAsync(long customerId, string productHandle,
        string reference, string collectionMethod, CancellationToken ct) =>
        SendAsync<SubscriptionResponse>("subscriptions.json", ct, new
        {
            subscription = new
            {
                customer_id = customerId,
                product_handle = productHandle,
                reference,
                payment_collection_method = collectionMethod
            }
        });

    private async Task<T> SendAsync<T>(string path, CancellationToken ct, object? body = null, Func<T>? onNotFound = null)
        where T : class?
    {
        // Preserve a configured base path, including when the override has no trailing slash.
        var address = _http.BaseAddress!.AbsoluteUri;
        var uri = address.EndsWith('/') ? address + path : address + "/" + path;
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, uri);
        if (body != null)
        {
            request.Content = JsonContent.Create(body, options: Json);
        }

        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (onNotFound != null && response.StatusCode == HttpStatusCode.NotFound)
            {
                return onNotFound();
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Maxio {Method} for {ResponseType} returned HTTP {Status}",
                    request.Method, typeof(T).Name, (int)response.StatusCode);

                if (body != null && response.StatusCode == HttpStatusCode.UnprocessableEntity)
                {
                    // Error-List-Response and Customer-Error-Response contain messages that may include PII.
                    var error = await response.Content.ReadFromJsonAsync<ErrorResponse>(Json, ct);
                    if (error?.Errors.ValueKind == JsonValueKind.Array ||
                        (typeof(T) == typeof(CustomerResponse) && error?.Errors.ValueKind == JsonValueKind.Object))
                    {
                        throw new BillingException(BillingFailure.Rejected);
                    }
                }

                throw new BillingException(response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
                    ? BillingFailure.Unavailable : BillingFailure.InvalidResponse);
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct)
                ?? throw new BillingException(BillingFailure.InvalidResponse);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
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
