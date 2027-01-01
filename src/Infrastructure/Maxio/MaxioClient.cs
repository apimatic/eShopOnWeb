using System;
using System.Collections.Generic;
using System.Linq;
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

public sealed class MaxioClient(HttpClient httpClient, IOptions<MaxioOptions> options)
{
    private const int ProductPageSize = 200;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    internal async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken)
    {
        var products = new List<MaxioProduct>();
        var family = Uri.EscapeDataString(options.Value.ProductFamilyHandle ?? "");
        for (var page = 1; ; page++)
        {
            var response = await SendAsync<MaxioProductResponse[]>(HttpMethod.Get,
                $"product_families/handle:{family}/products.json?page={page}&per_page={ProductPageSize}&include_archived=false",
                cancellationToken);
            products.AddRange(response!.Select(item => item.Product));
            if (response.Length < ProductPageSize)
            {
                return products;
            }
        }
    }

    internal async Task<MaxioSite> ReadSiteAsync(CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSiteResponse>(HttpMethod.Get, "site.json", cancellationToken);
        return response!.Site;
    }

    internal async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken, allowNotFound: true);
        return response is null ? null : ValidateCustomer(response.Customer, reference);
    }

    internal async Task<MaxioCustomer> CreateCustomerAsync(string reference, string email, CancellationToken cancellationToken)
    {
        // The Identity profile stores an email but does not collect first and last names.
        var customer = new { FirstName = email.Split('@', 2)[0], LastName = "Shopper", Email = email, Reference = reference };
        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Post, "customers.json", cancellationToken,
            new { Customer = customer });
        return ValidateCustomer(response!.Customer, reference);
    }

    internal async Task<IReadOnlyList<MaxioSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSubscriptionResponse[]>(HttpMethod.Get,
            $"customers/{customerId}/subscriptions.json", cancellationToken);
        return response!.Select(item => item.Subscription).ToArray();
    }

    internal async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken, allowNotFound: true);
        return response?.Subscription;
    }

    internal async Task<MaxioSubscription?> ReadSubscriptionAsync(long id, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Get,
            $"subscriptions/{id}.json", cancellationToken, allowNotFound: true);
        return response?.Subscription;
    }

    internal async Task<MaxioSubscription> CreateSubscriptionAsync(long customerId, string productHandle,
        string reference, string uniquenessToken, string paymentCollectionMethod, CancellationToken cancellationToken)
    {
        var subscription = new { CustomerId = customerId, ProductHandle = productHandle, Reference = reference, PaymentCollectionMethod = paymentCollectionMethod };
        var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Post, "subscriptions.json", cancellationToken,
            new { Subscription = subscription, UniquenessToken = uniquenessToken });
        return response!.Subscription;
    }

    private static MaxioCustomer ValidateCustomer(MaxioCustomer? customer, string reference)
    {
        return customer is { Id: > 0 } && customer.Reference == reference
            ? customer : throw new MaxioApiException("Maxio returned an unexpected customer.");
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, CancellationToken cancellationToken,
        object? data = null, bool allowNotFound = false) where T : class
    {
        var settings = options.Value;
        var baseAddress = httpClient.BaseAddress;
        if (baseAddress is null || string.IsNullOrWhiteSpace(settings.ApiKey) || string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
        {
            throw new MaxioApiException("Subscription billing is unavailable because Maxio is not configured.", HttpStatusCode.ServiceUnavailable);
        }

        // Treat an override path as a directory even if it has no trailing slash.
        var uri = baseAddress.AbsolutePath.EndsWith('/') ? new Uri(baseAddress, path) : new Uri($"{baseAddress.OriginalString}/{path}");
        using var request = new HttpRequestMessage(method, uri);
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes(settings.ApiKey + ":X"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (data is not null)
        {
            request.Content = JsonContent.Create(data, options: JsonOptions);
        }

        try
        {
            using var response = await httpClient.SendAsync(request, cancellationToken);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new MaxioApiException("Maxio rejected the billing request.", response.StatusCode,
                    response.Headers.RetryAfter?.ToString());
            }

            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
                ?? throw new MaxioApiException("Maxio returned an empty billing response.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioApiException("Maxio timed out.", HttpStatusCode.GatewayTimeout);
        }
        catch (HttpRequestException)
        {
            throw new MaxioApiException("Maxio could not be reached.");
        }
        catch (JsonException)
        {
            throw new MaxioApiException("Maxio returned an invalid billing response.");
        }
    }
}
