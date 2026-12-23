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
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioClient
{
    private const int PageSize = 100;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly HttpClient _http;
    private readonly MaxioOptions _options;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
    {
        _http = http;
        _options = options.Value;
    }

    internal async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken)
    {
        var handle = Uri.EscapeDataString(_options.ProductFamilyHandle ?? string.Empty);
        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{handle}/products.json?page={page}&per_page={PageSize}";
            var results = await SendAsync<MaxioProductResponse[]>(HttpMethod.Get, path, null, cancellationToken);
            foreach (var result in results)
            {
                products.Add(result?.Product ?? throw MaxioException.InvalidResponse());
            }

            if (results.Length < PageSize)
            {
                return products;
            }
        }
    }

    internal async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await FindAsync<MaxioCustomerResponse>(path, cancellationToken);
        return response is null ? null : ValidateCustomer(response.Customer, reference);
    }

    internal async Task<MaxioCustomer> CreateCustomerAsync(string reference, string email, CancellationToken cancellationToken)
    {
        // Identity stores an email address but has no first or last name fields.
        var body = new { Customer = new { FirstName = "eShopOnWeb", LastName = "Shopper", Email = email, Reference = reference } };
        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Post, "customers.json", body, cancellationToken);
        return ValidateCustomer(response.Customer, reference);
    }

    internal async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await FindAsync<MaxioSubscriptionResponse>(path, cancellationToken);
        return response is null ? null : ValidateSubscription(response.Subscription, reference);
    }

    internal async Task<MaxioSubscription> CreateSubscriptionAsync(long customerId, string productHandle, string reference,
        CancellationToken cancellationToken)
    {
        var body = new
        {
            Subscription = new
            {
                CustomerId = customerId,
                ProductHandle = productHandle,
                Reference = reference,
                PaymentCollectionMethod = "remittance"
            }
        };
        var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Post, "subscriptions.json", body, cancellationToken);
        return ValidateSubscription(response.Subscription, reference);
    }

    internal Task<MaxioSubscriptionResponse[]> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken) =>
        SendAsync<MaxioSubscriptionResponse[]>(HttpMethod.Get, $"customers/{customerId}/subscriptions.json", null, cancellationToken);

    private static MaxioCustomer ValidateCustomer(MaxioCustomer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference ? customer : throw MaxioException.InvalidResponse();

    private static MaxioSubscription ValidateSubscription(MaxioSubscription? subscription, string reference) =>
        subscription is { Id: > 0 } && subscription.Reference == reference ? subscription : throw MaxioException.InvalidResponse();

    private async Task<T?> FindAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        try
        {
            return await SendAsync<T>(HttpMethod.Get, path, null, cancellationToken);
        }
        catch (MaxioException ex) when (ex.UpstreamStatus == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken cancellationToken) where T : class
    {
        // Preserve an override's path prefix, whether or not it ends in a slash.
        var baseAddress = _options.GetBaseAddress().AbsoluteUri.TrimEnd('/');
        using var request = new HttpRequestMessage(method, $"{baseAddress}/{path}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.ApiKey}:x"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: JsonOptions);
        }

        try
        {
            using var response = await _http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var status = response.StatusCode == HttpStatusCode.TooManyRequests
                    ? StatusCodes.Status503ServiceUnavailable
                    : StatusCodes.Status502BadGateway;
                throw new MaxioException(status, "The billing provider could not complete the request.", response.StatusCode);
            }

            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
                ?? throw MaxioException.InvalidResponse();
        }
        catch (HttpRequestException)
        {
            throw new MaxioException(StatusCodes.Status503ServiceUnavailable, "The billing provider is unavailable.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioException(StatusCodes.Status504GatewayTimeout, "The billing provider did not respond in time.");
        }
        catch (JsonException)
        {
            throw MaxioException.InvalidResponse();
        }
    }
}
