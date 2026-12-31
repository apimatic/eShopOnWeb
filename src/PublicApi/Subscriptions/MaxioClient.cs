using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _http;
    private readonly MaxioOptions _options;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
    {
        _http = http;
        _options = options.Value;
        _http.BaseAddress = _options.GetBaseAddress();
    }

    public async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        var result = await SendAsync<MaxioSiteEnvelope>(HttpMethod.Get, "site.json", cancellationToken);
        return result?.Site is { Id: > 0, Currency.Length: > 0 } site
            ? site
            : throw new MaxioException("Read site");
    }

    public async Task<List<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle!);
        const int pageSize = 200;
        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var path = FormattableString.Invariant($"product_families/handle:{family}/products.json?page={page}&per_page={pageSize}");
            var result = await SendAsync<MaxioProductEnvelope[]>(HttpMethod.Get, path, cancellationToken);
            foreach (var entry in result!)
            {
                products.Add(entry?.Product ?? throw new MaxioException("List products"));
            }

            if (result.Length < pageSize)
                return products;
        }
    }

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var result = await SendAsync<MaxioCustomerEnvelope>(HttpMethod.Get, path, cancellationToken, allowNotFound: true);
        return result is null ? null : ValidateCustomer(result.Customer, reference);
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(string reference, string email, CancellationToken cancellationToken)
    {
        // Identity accounts contain an email and username. Maxio requires both name fields.
        var body = new MaxioCreateCustomerEnvelope(new("eShop", "Shopper", email, reference));
        var result = await SendAsync<MaxioCustomerEnvelope>(HttpMethod.Post, "customers.json", cancellationToken, body);
        return ValidateCustomer(result!.Customer, reference);
    }

    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var result = await SendAsync<MaxioSubscriptionEnvelope>(HttpMethod.Get, path, cancellationToken, allowNotFound: true);
        return result is null ? null : ValidateSubscription(result.Subscription);
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        MaxioCreateSubscription subscription, CancellationToken cancellationToken)
    {
        var body = new MaxioCreateSubscriptionEnvelope(subscription);
        var result = await SendAsync<MaxioSubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json", cancellationToken, body);
        return ValidateSubscription(result!.Subscription);
    }

    public async Task<List<MaxioSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var path = FormattableString.Invariant($"customers/{customerId}/subscriptions.json");
        var result = await SendAsync<MaxioSubscriptionEnvelope[]>(HttpMethod.Get, path, cancellationToken);
        var subscriptions = new List<MaxioSubscription>(result!.Length);
        foreach (var entry in result)
        {
            var subscription = ValidateSubscription(entry?.Subscription);
            if (subscription.Customer.Id != customerId)
                throw new MaxioException("List customer subscriptions");

            subscriptions.Add(subscription);
        }

        return subscriptions;
    }

    private async Task<T?> SendAsync<T>(
        HttpMethod method, string path, CancellationToken cancellationToken, object? body = null,
        bool allowNotFound = false, [CallerMemberName] string operation = "")
        where T : class
    {
        EnsureConfigured();
        // Preserve a configured base path even when it does not end with a slash.
        var address = new Uri(_http.BaseAddress!.AbsoluteUri.TrimEnd('/') + "/" + path);
        using var request = new HttpRequestMessage(method, address);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(_options.ApiKey + ":x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
            request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await _http.SendAsync(request, cancellationToken);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
                return null;

            if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                var error = await response.Content.ReadFromJsonAsync<MaxioErrorList>(Json, cancellationToken);
                throw new MaxioException(operation, response.StatusCode, error?.Errors is { Length: > 0 });
            }

            if (!response.IsSuccessStatusCode)
                throw new MaxioException(operation, response.StatusCode);

            return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken)
                ?? throw new MaxioException(operation, response.StatusCode);
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException
            || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new MaxioException(operation);
        }
    }

    private void EnsureConfigured()
    {
        if (_http.BaseAddress is null || string.IsNullOrWhiteSpace(_options.ApiKey)
            || string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
            throw new MaxioException("Configuration validation", isConfigurationError: true);
    }

    private static MaxioCustomer ValidateCustomer(MaxioCustomer? customer, string reference)
    {
        return customer is { Id: > 0 } && customer.Reference == reference
            ? customer
            : throw new MaxioException("Validate customer response");
    }

    private static MaxioSubscription ValidateSubscription(MaxioSubscription? subscription)
    {
        return subscription is { Id: > 0, State.Length: > 0, Customer.Id: > 0 }
            ? subscription
            : throw new MaxioException("Validate subscription response");
    }
}

internal sealed class MaxioException(
    string operation, HttpStatusCode? statusCode = null, bool isValidationError = false, bool isConfigurationError = false)
    : Exception("Maxio Advanced Billing request failed.")
{
    public string Operation { get; } = operation;
    public HttpStatusCode? StatusCode { get; } = statusCode;
    public bool IsValidationError { get; } = isValidationError;
    public bool IsConfigurationError { get; } = isConfigurationError;
}
