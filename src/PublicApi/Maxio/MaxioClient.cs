using System;
using System.Collections.Generic;
using System.Globalization;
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

namespace Microsoft.eShopWeb.PublicApi.Maxio;

internal sealed class MaxioClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _http;
    private readonly MaxioOptions _options;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
    {
        _http = http;
        _options = options.Value;
    }

    public async Task<MaxioSite> ReadSiteAsync(CancellationToken cancellationToken)
    {
        const string operation = "readSite";
        var site = (await GetAsync<MaxioSiteEnvelope>(operation, "site.json", cancellationToken)).Site;
        return site != null && !string.IsNullOrWhiteSpace(site.Currency)
            ? site
            : throw MaxioException.InvalidResponse(operation);
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken)
    {
        const string operation = "listProductsForProductFamily";
        const int pageSize = 200;
        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new MaxioException(operation, StatusCodes.Status503ServiceUnavailable);
        }

        var family = Uri.EscapeDataString(_options.ProductFamilyHandle);
        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var path = FormattableString.Invariant(
                $"product_families/handle:{family}/products.json?page={page}&per_page={pageSize}");
            var batch = await GetAsync<MaxioProductEnvelope[]>(operation, path, cancellationToken);
            foreach (var entry in batch)
            {
                var product = entry?.Product;
                if (product == null || string.IsNullOrWhiteSpace(product.Handle) ||
                    string.IsNullOrWhiteSpace(product.Name) || product.Interval <= 0 ||
                    string.IsNullOrWhiteSpace(product.IntervalUnit))
                {
                    throw MaxioException.InvalidResponse(operation);
                }

                products.Add(product);
            }

            if (batch.Length < pageSize)
            {
                return products;
            }
        }
    }

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        const string operation = "readCustomerByReference";
        var result = await FindAsync<MaxioCustomerEnvelope>(operation, "customers/lookup.json", reference, cancellationToken);
        return result == null ? null : ValidateCustomer(result.Customer, reference, operation);
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken)
    {
        const string operation = "createCustomer";
        var result = await PostAsync<MaxioCustomerEnvelope>(operation, "customers.json",
            new MaxioCreateCustomerEnvelope(customer), cancellationToken);
        return ValidateCustomer(result.Customer, customer.Reference, operation);
    }

    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        const string operation = "findSubscription";
        var result = await FindAsync<MaxioSubscriptionEnvelope>(operation, "subscriptions/lookup.json", reference, cancellationToken);
        return result == null ? null : ValidateSubscription(result.Subscription, operation);
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        MaxioCreateSubscription subscription, CancellationToken cancellationToken)
    {
        const string operation = "createSubscription";
        var result = await PostAsync<MaxioSubscriptionEnvelope>(operation, "subscriptions.json",
            new MaxioCreateSubscriptionEnvelope(subscription), cancellationToken);
        return ValidateSubscription(result.Subscription, operation);
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(
        long customerId, CancellationToken cancellationToken)
    {
        const string operation = "listCustomerSubscriptions";
        var id = customerId.ToString(CultureInfo.InvariantCulture);
        var results = await GetAsync<MaxioSubscriptionEnvelope[]>(operation,
            $"customers/{id}/subscriptions.json", cancellationToken);
        var subscriptions = new List<MaxioSubscription>(results.Length);
        foreach (var result in results)
        {
            var subscription = ValidateSubscription(result?.Subscription, operation);
            if (subscription.Customer.Id != customerId)
            {
                throw MaxioException.InvalidResponse(operation);
            }

            subscriptions.Add(subscription);
        }

        return subscriptions;
    }

    private async Task<T> GetAsync<T>(string operation, string path, CancellationToken cancellationToken) where T : class =>
        (await SendAsync<T>(operation, HttpMethod.Get, path, null, false, cancellationToken))!;

    private Task<T?> FindAsync<T>(string operation, string path, string reference, CancellationToken cancellationToken)
        where T : class =>
        SendAsync<T>(operation, HttpMethod.Get, $"{path}?reference={Uri.EscapeDataString(reference)}",
            null, true, cancellationToken);

    private async Task<T> PostAsync<T>(string operation, string path, object body, CancellationToken cancellationToken)
        where T : class =>
        (await SendAsync<T>(operation, HttpMethod.Post, path, body, false, cancellationToken))!;

    private async Task<T?> SendAsync<T>(
        string operation, HttpMethod method, string path, object? body, bool allowNotFound,
        CancellationToken cancellationToken) where T : class
    {
        if (_http.BaseAddress == null || string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw new MaxioException(operation, StatusCodes.Status503ServiceUnavailable);
        }

        // Preserve a configured base path with or without a trailing slash.
        var address = new Uri($"{_http.BaseAddress.AbsoluteUri.TrimEnd('/')}/{path}");
        using var request = new HttpRequestMessage(method, address);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body != null)
        {
            request.Content = JsonContent.Create(body, options: JsonOptions);
        }

        try
        {
            using var response = await _http.SendAsync(request, cancellationToken);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (method == HttpMethod.Post && response.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                // Maxio error messages can contain billing details. Return a stable public error.
                var error = await response.Content.ReadFromJsonAsync<MaxioErrorList>(JsonOptions, cancellationToken);
                if (error?.Errors == null)
                {
                    throw MaxioException.InvalidResponse(operation);
                }

                throw new MaxioException(operation, StatusCodes.Status422UnprocessableEntity, response.StatusCode);
            }

            if (!response.IsSuccessStatusCode)
            {
                var publicStatus = response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500
                    ? StatusCodes.Status503ServiceUnavailable
                    : StatusCodes.Status502BadGateway;
                throw new MaxioException(operation, publicStatus, response.StatusCode);
            }

            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
                ?? throw MaxioException.InvalidResponse(operation);
        }
        catch (JsonException)
        {
            throw MaxioException.InvalidResponse(operation);
        }
        catch (NotSupportedException)
        {
            throw MaxioException.InvalidResponse(operation);
        }
        catch (HttpRequestException)
        {
            throw new MaxioException(operation, StatusCodes.Status503ServiceUnavailable);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioException(operation, StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static MaxioCustomer ValidateCustomer(MaxioCustomer? customer, string reference, string operation) =>
        customer is { Id: > 0 } && customer.Reference == reference
            ? customer
            : throw MaxioException.InvalidResponse(operation);

    private static MaxioSubscription ValidateSubscription(MaxioSubscription? subscription, string operation) =>
        subscription is { Id: > 0, Customer.Id: > 0 } &&
        !string.IsNullOrWhiteSpace(subscription.State) && !string.IsNullOrWhiteSpace(subscription.Currency)
            ? subscription
            : throw MaxioException.InvalidResponse(operation);
}
