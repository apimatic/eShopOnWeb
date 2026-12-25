using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MaxioApiException : Exception
{
    public MaxioApiException(string message, HttpStatusCode? statusCode, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
    }

    public HttpStatusCode? StatusCode { get; }
}

internal interface IMaxioApiClient
{
    Task<IReadOnlyList<MaxioProduct>> ListProductsForFamilyAsync(string familyHandle, CancellationToken cancellationToken);
    Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken);
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken);
    Task<MaxioCustomer> CreateCustomerAsync(ApplicationUser user, string reference, CancellationToken cancellationToken);
    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken);
    Task<MaxioSubscription> CreateSubscriptionAsync(long customerId, string productHandle, string reference, string paymentCollectionMethod, CancellationToken cancellationToken);
}

internal sealed class MaxioApiClient : IMaxioApiClient
{
    private const int ProductsPerPage = 200;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly ILogger<MaxioApiClient> _logger;

    public MaxioApiClient(
        HttpClient httpClient,
        IOptions<MaxioBillingOptions> options,
        ILogger<MaxioApiClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;

        var settings = options.Value;
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            throw new InvalidOperationException("Maxio:ApiKey is required to use subscription billing.");
        }

        _httpClient.BaseAddress = settings.GetApiBaseAddress();
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes(settings.ApiKey + ":x"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsForFamilyAsync(string familyHandle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(familyHandle))
        {
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is required to list subscription plans.");
        }

        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var encodedHandle = Uri.EscapeDataString(familyHandle);
            var path = $"product_families/handle:{encodedHandle}/products.json?page={page}&per_page={ProductsPerPage}&include_archived=false";
            var response = await SendRequiredAsync<List<MaxioProductEnvelope>>(HttpMethod.Get, path, null, cancellationToken);
            foreach (var envelope in response)
            {
                if (envelope.Product is { Handle: not null } product && product.ArchivedAt is null)
                {
                    products.Add(product);
                }
            }

            if (response.Count < ProductsPerPage)
            {
                return products;
            }
        }
    }

    public async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        var response = await SendRequiredAsync<MaxioSiteEnvelope>(HttpMethod.Get, "site.json", null, cancellationToken);
        return response.Site ?? throw new MaxioApiException("Maxio returned an empty site response.", null);
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = "customers/lookup.json?reference=" + Uri.EscapeDataString(reference);
        var response = await SendMaybeAsync<MaxioCustomerEnvelope>(HttpMethod.Get, path, null, cancellationToken, notFoundIsNull: true);
        return response?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(ApplicationUser user, string reference, CancellationToken cancellationToken)
    {
        var request = new MaxioCustomerCreateRequestEnvelope
        {
            Customer = new MaxioCustomerCreateRequest
            {
                // eShopOnWeb has email-only accounts. Maxio requires first and last names
                // on a customer, so use a neutral application label until the storefront
                // captures a billing name.
                FirstName = "eShopOnWeb",
                LastName = "Customer",
                Email = user.Email ?? user.UserName ?? throw new InvalidOperationException("The current eShopOnWeb user has no email address."),
                Reference = reference
            }
        };

        var response = await SendRequiredAsync<MaxioCustomerEnvelope>(HttpMethod.Post, "customers.json", request, cancellationToken);
        return response.Customer ?? throw new MaxioApiException("Maxio returned an empty customer response.", null);
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var response = await SendRequiredAsync<List<MaxioSubscriptionEnvelope>>(
            HttpMethod.Get,
            $"customers/{customerId}/subscriptions.json",
            null,
            cancellationToken);

        var subscriptions = new List<MaxioSubscription>(response.Count);
        foreach (var envelope in response)
        {
            if (envelope.Subscription is not null)
            {
                subscriptions.Add(envelope.Subscription);
            }
        }

        return subscriptions;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(long customerId, string productHandle, string reference, string paymentCollectionMethod, CancellationToken cancellationToken)
    {
        var request = new MaxioSubscriptionRequestEnvelope
        {
            Subscription = new MaxioSubscriptionCreateRequest
            {
                CustomerId = customerId,
                ProductHandle = productHandle,
                Reference = reference,
                PaymentCollectionMethod = paymentCollectionMethod
            }
        };

        var response = await SendRequiredAsync<MaxioSubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json", request, cancellationToken);
        return response.Subscription ?? throw new MaxioApiException("Maxio returned an empty subscription response.", null);
    }

    private async Task<T> SendRequiredAsync<T>(HttpMethod method, string path, object? payload, CancellationToken cancellationToken)
    {
        var result = await SendMaybeAsync<T>(method, path, payload, cancellationToken, notFoundIsNull: false);
        if (result is null)
        {
            throw new MaxioApiException("Maxio returned an empty billing response.", null);
        }

        return result;
    }

    private async Task<T?> SendMaybeAsync<T>(HttpMethod method, string path, object? payload, CancellationToken cancellationToken, bool notFoundIsNull)
    {
        using var request = new HttpRequestMessage(method, path);
        if (payload is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json");
        }

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (HttpRequestException exception)
        {
            _logger.LogWarning(exception, "Maxio request failed before a response was received.");
            throw new MaxioApiException("Maxio could not be reached.", null, exception);
        }
        catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(exception, "Maxio request timed out.");
            throw new MaxioApiException("Maxio request timed out.", null, exception);
        }

        using (response)
        {
            if (notFoundIsNull && response.StatusCode == HttpStatusCode.NotFound)
            {
                return default;
            }

            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
                var errorSummary = GetErrorSummary(errorBody);
                _logger.LogWarning("Maxio returned HTTP {StatusCode} for {Method} {Path}. Provider errors: {ErrorSummary}",
                    (int)response.StatusCode,
                    method,
                    path.Split('?')[0],
                    errorSummary);
                throw new MaxioApiException("Maxio rejected or could not complete the billing request.", response.StatusCode);
            }

            try
            {
                await using var content = await response.Content.ReadAsStreamAsync(cancellationToken);
                var result = await JsonSerializer.DeserializeAsync<T>(content, JsonOptions, cancellationToken);
                if (result is null)
                {
                    throw new MaxioApiException("Maxio returned an empty billing response.", response.StatusCode);
                }

                return result;
            }
            catch (JsonException exception)
            {
                _logger.LogWarning(exception, "Maxio returned a response that did not match the expected schema for {Method} {Path}.", method, path.Split('?')[0]);
                throw new MaxioApiException("Maxio returned an invalid billing response.", response.StatusCode, exception);
            }
        }
    }

    private static string GetErrorSummary(string errorBody)
    {
        try
        {
            using var document = JsonDocument.Parse(errorBody);
            if (!document.RootElement.TryGetProperty("errors", out var errors))
            {
                return "No structured error details were returned.";
            }

            if (errors.ValueKind == JsonValueKind.Array)
            {
                return string.Join("; ", errors.EnumerateArray()
                    .Where(error => error.ValueKind == JsonValueKind.String)
                    .Select(error => error.GetString()));
            }

            if (errors.ValueKind == JsonValueKind.Object)
            {
                return "Invalid fields: " + string.Join(", ", errors.EnumerateObject().Select(property => property.Name));
            }
        }
        catch (JsonException)
        {
            // The Maxio API documents multiple endpoint-specific error formats.
        }

        return "Maxio returned an unrecognized error format.";
    }
}
