using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioClient(HttpClient http, ILogger<MaxioClient> logger)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    internal async Task<T> GetAsync<T>(string path, CancellationToken ct) where T : class =>
        await SendAsync<T>(path, null, ct) ?? throw new BillingException(BillingFailure.InvalidResponse);

    internal async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var result = await SendAsync<CustomerResponse>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", null, ct, allowMissing: true);
        if (result == null) return null;
        return ValidateCustomer(result, reference);
    }

    internal async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        // Identity stores email but no given/family names. Maxio requires both fields.
        var body = new { customer = new { reference, email, firstName = email.Split('@')[0], lastName = "Shopper" } };
        try
        {
            var result = await SendAsync<CustomerResponse>("customers.json", body, ct);
            return ValidateCustomer(result, reference);
        }
        catch (BillingException ex) when (ex.Failure is BillingFailure.Rejected or BillingFailure.Pending)
        {
            // A concurrent request may have claimed the unique customer reference.
            var customer = await FindCustomerAsync(reference, ct);
            if (customer == null) throw;
            return customer;
        }
    }

    private static Customer ValidateCustomer(CustomerResponse? response, string reference)
    {
        if (response?.Customer is not { Id: > 0 } customer || customer.Reference != reference)
            throw new BillingException(BillingFailure.InvalidResponse);
        return customer;
    }

    internal async Task<MaxioSubscription> CreateSubscriptionAsync(long customerId, string productHandle,
        string token, bool relationshipInvoicing, CancellationToken ct)
    {
        var body = new
        {
            subscription = new
            {
                customerId,
                productHandle,
                paymentCollectionMethod = relationshipInvoicing ? "remittance" : "invoice"
            },
            uniquenessToken = token
        };
        var response = await SendAsync<SubscriptionResponse>("subscriptions.json", body, ct);
        return response?.Subscription ?? throw new BillingException(BillingFailure.InvalidResponse);
    }

    private async Task<T?> SendAsync<T>(string path, object? body, CancellationToken ct, bool allowMissing = false)
        where T : class
    {
        // Keep any path prefix on the configured base, even without a trailing slash.
        var url = http.BaseAddress!.AbsoluteUri.TrimEnd('/') + "/" + path;
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
        if (body != null) request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await http.SendAsync(request, ct);
            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Maxio {Method} for {Resource} returned {StatusCode}",
                    request.Method, typeof(T).Name, (int)response.StatusCode);
                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.Conflict when body != null => BillingFailure.Pending,
                    HttpStatusCode.UnprocessableEntity when body != null => BillingFailure.Rejected,
                    HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout => BillingFailure.Unavailable,
                    >= HttpStatusCode.InternalServerError => BillingFailure.Unavailable,
                    _ => BillingFailure.InvalidResponse
                });
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct)
                ?? throw new BillingException(BillingFailure.InvalidResponse);
        }
        catch (JsonException)
        {
            logger.LogWarning("Maxio returned malformed data for {Resource}", typeof(T).Name);
            throw new BillingException(BillingFailure.InvalidResponse);
        }
        catch (HttpRequestException)
        {
            logger.LogWarning("Maxio request for {Resource} failed", typeof(T).Name);
            throw new BillingException(BillingFailure.Unavailable);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Maxio request for {Resource} timed out", typeof(T).Name);
            throw new BillingException(BillingFailure.Unavailable);
        }
    }
}
