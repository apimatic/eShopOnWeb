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

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio;

public class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly HttpClient _http;
    private readonly ILogger<MaxioClient> _logger;
    internal string Family { get; }

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _http = http;
        _logger = logger;
        var settings = options.Value;
        http.BaseAddress = settings.GetBaseAddress();
        Family = settings.ProductFamilyHandle!;
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:x")));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        http.Timeout = TimeSpan.FromSeconds(15);
    }

    internal const int PageSize = 200;

    internal async Task<ProductResponse[]> ProductsAsync(int page, CancellationToken ct) =>
        (await SendAsync<ProductResponse[]>(
            $"product_families/handle:{Uri.EscapeDataString(Family)}/products.json?page={page}&per_page={PageSize}&include_archived=false", ct))!;

    internal async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var response = await SendAsync<CustomerResponse>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", ct, allowMissing: true);
        return response == null ? null : ValidateCustomer(response.Customer, reference);
    }

    internal async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        // Identity has an email but no first/last name. Use a neutral display name, not invented personal data.
        var customer = new CreateCustomer("eShop", "Shopper", email, reference);
        var response = await SendAsync<CustomerResponse>("customers.json", ct, new { customer });
        return ValidateCustomer(response!.Customer, reference);
    }

    private static Customer ValidateCustomer(Customer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference
            ? customer : throw new BillingException(BillingFailure.InvalidResponse);

    internal async Task<SubscriptionResponse[]> SubscriptionsAsync(long customerId, CancellationToken ct) =>
        (await SendAsync<SubscriptionResponse[]>($"customers/{customerId}/subscriptions.json", ct))!;

    internal async Task<Subscription> CreateSubscriptionAsync(CreateSubscription subscription, CancellationToken ct)
    {
        var response = await SendAsync<SubscriptionResponse>("subscriptions.json", ct, new { subscription });
        return response!.Subscription ?? throw new BillingException(BillingFailure.InvalidResponse);
    }

    private async Task<T?> SendAsync<T>(string path, CancellationToken ct, object? body = null,
        bool allowMissing = false) where T : class
    {
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, path);
        if (body != null) request.Content = JsonContent.Create(body, options: Json);
        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
            {
                // Avoid logging URLs, credentials, customer details and upstream error text.
                _logger.LogWarning("Maxio {Operation} returned HTTP {Status}", typeof(T).Name, (int)response.StatusCode);
                if (response.StatusCode == HttpStatusCode.UnprocessableEntity && body != null)
                {
                    var error = await response.Content.ReadFromJsonAsync<ErrorResponse>(Json, ct);
                    if (error?.Errors.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
                        throw new BillingException(BillingFailure.Rejected);
                }
                throw new BillingException(response.StatusCode == HttpStatusCode.TooManyRequests ||
                    (int)response.StatusCode >= 500 ? BillingFailure.Unavailable : BillingFailure.InvalidResponse);
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct)
                ?? throw new BillingException(BillingFailure.InvalidResponse);
        }
        catch (JsonException)
        {
            throw new BillingException(BillingFailure.InvalidResponse);
        }
        catch (HttpRequestException)
        {
            throw new BillingException(BillingFailure.Unavailable);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(BillingFailure.Timeout);
        }
    }
}
