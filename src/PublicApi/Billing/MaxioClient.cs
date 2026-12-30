using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed class MaxioClient
{
    private const int PageSize = 200;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _httpClient;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient httpClient, ILogger<MaxioClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    internal async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSiteResponse>(HttpMethod.Get, "site.json", cancellationToken);
        if (response?.Site is not { Id: > 0 } site || string.IsNullOrWhiteSpace(site.Currency))
        {
            throw BillingException.InvalidMaxioResponse();
        }

        return site;
    }

    internal async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(
        string familyHandle, CancellationToken cancellationToken)
    {
        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{Uri.EscapeDataString(familyHandle)}/products.json" +
                       $"?page={page}&per_page={PageSize}";
            var batch = await SendAsync<MaxioProductResponse[]>(HttpMethod.Get, path, cancellationToken,
                allowNotFound: true);
            if (batch is null)
            {
                throw BillingException.ConfigurationError();
            }

            foreach (var response in batch)
            {
                products.Add(response?.Product ?? throw BillingException.InvalidMaxioResponse());
            }

            if (batch.Length < PageSize)
            {
                return products;
            }
        }
    }

    internal async Task<MaxioProduct?> FindProductAsync(string handle, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioProductResponse>(HttpMethod.Get,
            $"products/handle/{Uri.EscapeDataString(handle)}.json", cancellationToken, allowNotFound: true);
        return response is null ? null : response.Product ?? throw BillingException.InvalidMaxioResponse();
    }

    internal async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken,
            allowNotFound: true);
        return response is null ? null : ValidateCustomer(response.Customer, reference);
    }

    internal async Task<MaxioCustomer> CreateCustomerAsync(
        MaxioCreateCustomer customer, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Post, "customers.json", cancellationToken,
            JsonContent.Create(new MaxioCreateCustomerRequest(customer), options: JsonOptions));
        return ValidateCustomer(response?.Customer, customer.Reference);
    }

    internal async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken,
            allowNotFound: true);
        return response is null ? null : ValidateSubscription(response.Subscription);
    }

    internal async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscription subscription)
    {
        // Let Maxio finish the reserved operation even if the shopper disconnects.
        var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Post, "subscriptions.json",
            CancellationToken.None, JsonContent.Create(new MaxioCreateSubscriptionRequest(subscription),
                options: JsonOptions));
        return ValidateSubscription(response?.Subscription);
    }

    internal async Task<IReadOnlyList<MaxioSubscription>> ListSubscriptionsAsync(
        long customerId, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSubscriptionResponse[]>(HttpMethod.Get,
            $"customers/{customerId}/subscriptions.json", cancellationToken);
        var subscriptions = new List<MaxioSubscription>();
        foreach (var item in response ?? throw BillingException.InvalidMaxioResponse())
        {
            var subscription = ValidateSubscription(item?.Subscription);
            if (subscription.Customer?.Id != customerId)
            {
                throw BillingException.InvalidMaxioResponse();
            }

            subscriptions.Add(subscription);
        }

        return subscriptions;
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, CancellationToken cancellationToken,
        HttpContent? content = null, bool allowNotFound = false) where T : class
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound && allowNotFound)
            {
                return null;
            }

            if (response.StatusCode == HttpStatusCode.UnprocessableEntity && method == HttpMethod.Post)
            {
                await LogRejectedRequestAsync(response.Content, cancellationToken);
                throw new BillingException(StatusCodes.Status422UnprocessableEntity,
                    "Maxio rejected the billing request.");
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Maxio {Method} returned HTTP {StatusCode}.", method, (int)response.StatusCode);
                var status = response.StatusCode == HttpStatusCode.TooManyRequests
                    ? StatusCodes.Status503ServiceUnavailable
                    : StatusCodes.Status502BadGateway;
                throw new BillingException(status, "Maxio could not complete the billing request.");
            }

            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
                ?? throw BillingException.InvalidMaxioResponse();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio {Method} timed out.", method);
            throw new BillingException(StatusCodes.Status504GatewayTimeout, "Maxio did not respond in time.");
        }
        catch (HttpRequestException exception)
        {
            _logger.LogWarning("Maxio {Method} failed with transport error {Error}.", method, exception.HttpRequestError);
            throw new BillingException(StatusCodes.Status502BadGateway, "Maxio could not be reached.");
        }
        catch (JsonException)
        {
            _logger.LogWarning("Maxio {Method} returned an invalid JSON response.", method);
            throw BillingException.InvalidMaxioResponse();
        }
    }

    private async Task LogRejectedRequestAsync(HttpContent content, CancellationToken cancellationToken)
    {
        // Upstream validation messages may contain account or payment details.
        var shape = JsonValueKind.Undefined;
        try
        {
            var response = await content.ReadFromJsonAsync<MaxioErrorResponse>(JsonOptions, cancellationToken);
            shape = response?.Errors.ValueKind ?? JsonValueKind.Undefined;
        }
        catch (JsonException)
        {
            // The status still records a rejection if the upstream error body is malformed.
        }

        _logger.LogWarning("Maxio rejected a create request with HTTP 422 and error shape {Shape}.", shape);
    }

    private static MaxioCustomer ValidateCustomer(MaxioCustomer? customer, string reference)
    {
        if (customer is not { Id: > 0 } || customer.Reference != reference)
        {
            throw BillingException.InvalidMaxioResponse();
        }

        return customer;
    }

    private static MaxioSubscription ValidateSubscription(MaxioSubscription? subscription)
    {
        if (subscription is not { Id: > 0 } || string.IsNullOrWhiteSpace(subscription.State))
        {
            throw BillingException.InvalidMaxioResponse();
        }

        return subscription;
    }
}
