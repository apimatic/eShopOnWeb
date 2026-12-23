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
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _http;
    private readonly ILogger<MaxioClient> _logger;
    internal string Family { get; }

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _http = http;
        _logger = logger;
        var settings = options.Value;
        _http.BaseAddress = settings.GetBaseAddress();
        Family = settings.ProductFamilyHandle!;
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:X"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    internal Task<ProductResponse[]> ProductsAsync(int page, int size, CancellationToken ct) =>
        SendAsync<ProductResponse[]>($"product_families/handle:{Uri.EscapeDataString(Family)}/products.json?page={page}&per_page={size}", null, ct);

    internal async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var result = await SendAsync<CustomerResponse?>(path, null, ct, allowMissing: true);
        return result is null ? null : result.Customer ?? throw InvalidResponse();
    }

    internal async Task<Customer> CreateCustomerAsync(string reference, string email, string token, CancellationToken ct)
    {
        var body = new
        {
            // Identity only stores a login and email. Maxio also requires both name fields.
            customer = new { first_name = "eShop", last_name = "Shopper", email, reference },
            uniqueness_token = token
        };
        return (await SendAsync<CustomerResponse>("customers.json", body, ct)).Customer ?? throw InvalidResponse();
    }

    internal Task<SubscriptionResponse[]> SubscriptionsAsync(long customerId, CancellationToken ct) =>
        SendAsync<SubscriptionResponse[]>($"customers/{customerId}/subscriptions.json", null, ct);

    internal async Task<MaxioSubscription> CreateSubscriptionAsync(long customerId, string handle, string token, CancellationToken ct)
    {
        var body = new
        {
            subscription = new
            {
                customer_id = customerId,
                product_handle = handle,
                payment_collection_method = "remittance",
                reference = token
            },
            uniqueness_token = token
        };
        return (await SendAsync<SubscriptionResponse>("subscriptions.json", body, ct)).Subscription ?? throw InvalidResponse();
    }

    private async Task<T> SendAsync<T>(string path, object? body, CancellationToken ct, bool allowMissing = false)
    {
        // Preserve an override's path prefix even when it has no trailing slash.
        var url = _http.BaseAddress!.AbsoluteUri.TrimEnd('/') + "/" + path;
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, url);
        if (body is not null)
            request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound)
                return default!;

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Maxio {Method} {Resource} returned HTTP {Status}", request.Method,
                    path.Split('/')[0], (int)response.StatusCode);
                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.Conflict => BillingFailure.Conflict,
                    HttpStatusCode.UnprocessableEntity => BillingFailure.Rejected,
                    HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError => BillingFailure.Unavailable,
                    _ => BillingFailure.InvalidResponse
                });
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw InvalidResponse();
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
            throw InvalidResponse();
        }
    }

    internal static BillingException InvalidResponse() => new(BillingFailure.InvalidResponse);

    internal record ProductResponse(Product? Product);
    internal record Product(string? Handle, string? Name, long? PriceInCents, int Interval, string? IntervalUnit,
        DateTimeOffset? ArchivedAt, bool RequireCreditCard, ProductFamily? ProductFamily);
    internal record ProductFamily(string? Handle);
    internal record CustomerResponse(Customer? Customer);
    internal record Customer(long Id, string? Reference);
    internal record SubscriptionResponse(MaxioSubscription? Subscription);
    internal record MaxioSubscription(long Id, Customer? Customer, Product? Product, string? State,
        long? ProductPriceInCents, DateTimeOffset? NextAssessmentAt, string? Currency);
}
