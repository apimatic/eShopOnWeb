using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class MaxioClient(
    HttpClient httpClient, IOptions<MaxioSettings> options, IHostEnvironment environment, ILogger<MaxioClient> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    public string ProductFamilyHandle => options.Value.ProductFamilyHandle!;

    public async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        var site = (await GetAsync<MaxioSiteResponse>("site.json", cancellationToken)).Site;
        if (site is null || site.Id <= 0 || string.IsNullOrWhiteSpace(site.Currency) ||
            (environment.IsDevelopment() && !site.Test))
        {
            throw new BillingException(StatusCodes.Status503ServiceUnavailable, "Subscription billing site is unavailable.");
        }

        return site;
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken)
    {
        const int pageSize = 200;
        var products = new List<MaxioProduct>();
        var family = Uri.EscapeDataString(ProductFamilyHandle);
        for (var page = 1; ; page++)
        {
            var responses = await GetAsync<MaxioProductResponse[]>(
                FormattableString.Invariant($"product_families/handle:{family}/products.json?page={page}&per_page={pageSize}"),
                cancellationToken);
            products.AddRange(responses.Select(response => response.Product));
            if (responses.Length < pageSize)
            {
                return products;
            }
        }
    }

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioCustomerResponse>(
            HttpMethod.Get, $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            null, allowNotFound: true, cancellationToken);
        return response?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(
        string email, string reference, CancellationToken cancellationToken)
    {
        // ASP.NET Identity stores email and username, but has no first or last name.
        var body = new { Customer = new { FirstName = "eShopOnWeb", LastName = "Shopper", Email = email, Reference = reference } };
        return (await SendAsync<MaxioCustomerResponse>(
            HttpMethod.Post, "customers.json", body, allowNotFound: false, cancellationToken))!.Customer;
    }

    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSubscriptionResponse>(
            HttpMethod.Get, $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}",
            null, allowNotFound: true, cancellationToken);
        return response?.Subscription;
    }

    public async Task<MaxioSubscription[]> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var responses = await GetAsync<MaxioSubscriptionResponse[]>(
            $"customers/{customerId.ToString(CultureInfo.InvariantCulture)}/subscriptions.json", cancellationToken);
        return responses.Select(response => response.Subscription).ToArray();
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        MaxioSite site, string productHandle, long customerId, string reference, CancellationToken cancellationToken)
    {
        var body = new
        {
            Subscription = new
            {
                ProductHandle = productHandle,
                CustomerId = customerId,
                Reference = reference,
                PaymentCollectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice"
            }
        };
        return (await SendAsync<MaxioSubscriptionResponse>(
            HttpMethod.Post, "subscriptions.json", body, allowNotFound: false, cancellationToken))!.Subscription;
    }

    private async Task<T> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class =>
        (await SendAsync<T>(HttpMethod.Get, path, null, allowNotFound: false, cancellationToken))!;

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body, bool allowNotFound,
        CancellationToken cancellationToken) where T : class
    {
        var settings = options.Value;
        var baseAddress = settings.GetBaseAddress();
        // Treat an override's path as a prefix, including when it has no trailing slash.
        var prefix = baseAddress.AbsoluteUri;
        var requestUri = new Uri((prefix.EndsWith('/') ? prefix : prefix + "/") + path);
        using var request = new HttpRequestMessage(method, requestUri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(settings.ApiKey + ":X")));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: JsonOptions);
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
                var status = response.StatusCode;
                logger.LogWarning("Maxio {Method} returned HTTP {StatusCode}.", method, (int)status);
                throw status switch
                {
                    HttpStatusCode.UnprocessableEntity when method == HttpMethod.Post =>
                        new BillingException(StatusCodes.Status422UnprocessableEntity, "The billing provider rejected the enrollment.", status),
                    HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError => Unavailable(),
                    _ => InvalidResponse()
                };
            }

            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken) ?? throw InvalidResponse();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Maxio {Method} timed out.", method);
            throw Unavailable();
        }
        catch (HttpRequestException)
        {
            logger.LogWarning("Maxio {Method} could not reach the billing provider.", method);
            throw Unavailable();
        }
        catch (JsonException)
        {
            logger.LogWarning("Maxio {Method} returned an invalid JSON response.", method);
            throw InvalidResponse();
        }
    }

    private static BillingException Unavailable() =>
        new(StatusCodes.Status503ServiceUnavailable, "The billing provider is temporarily unavailable.");

    private static BillingException InvalidResponse() =>
        new(StatusCodes.Status502BadGateway, "The billing provider returned an unexpected response.");
}
