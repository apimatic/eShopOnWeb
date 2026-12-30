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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

// Implements the operations defined in maxio-spec/maxio/openapi.yaml.
public sealed class MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
{
    private const int PageSize = 200;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly MaxioOptions _settings = options.Value;

    internal Uri BaseAddress => _settings.GetBaseAddress() ?? throw MaxioException.Unavailable();

    internal async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_settings.ProductFamilyHandle))
        {
            throw MaxioException.Unavailable();
        }

        var family = Uri.EscapeDataString(_settings.ProductFamilyHandle);
        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var path = FormattableString.Invariant($"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}");
            var result = await SendAsync<MaxioProductResponse[]>(HttpMethod.Get, path, cancellationToken);
            foreach (var item in result!)
            {
                products.Add(item?.Product ?? throw MaxioException.InvalidResponse());
            }

            if (result.Length < PageSize)
            {
                return products;
            }
        }
    }

    internal async Task<MaxioSite> ReadSiteAsync(CancellationToken cancellationToken)
    {
        var result = await SendAsync<MaxioSiteResponse>(HttpMethod.Get, "site.json", cancellationToken);
        return result?.Site is { } site && !string.IsNullOrWhiteSpace(site.Currency)
            ? site
            : throw MaxioException.InvalidResponse();
    }

    internal async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var result = await SendAsync<MaxioCustomerResponse>(HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken, allowNotFound: true);
        return result == null ? null : result.Customer ?? throw MaxioException.InvalidResponse();
    }

    internal async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken)
    {
        var result = await SendAsync<MaxioCustomerResponse>(HttpMethod.Post, "customers.json", cancellationToken,
            JsonContent.Create(new MaxioCreateCustomerRequest(customer), options: Json));
        return result?.Customer ?? throw MaxioException.InvalidResponse();
    }

    internal async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var result = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken, allowNotFound: true);
        return result == null ? null : result.Subscription ?? throw MaxioException.InvalidResponse();
    }

    internal async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscription subscription, CancellationToken cancellationToken)
    {
        var result = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Post, "subscriptions.json", cancellationToken,
            JsonContent.Create(new MaxioCreateSubscriptionRequest(subscription), options: Json));
        return result?.Subscription ?? throw MaxioException.InvalidResponse();
    }

    internal async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var id = customerId.ToString(CultureInfo.InvariantCulture);
        var result = await SendAsync<MaxioSubscriptionResponse[]>(HttpMethod.Get, $"customers/{id}/subscriptions.json", cancellationToken);
        return Array.ConvertAll(result!, item => item?.Subscription ?? throw MaxioException.InvalidResponse());
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, CancellationToken cancellationToken,
        HttpContent? content = null, bool allowNotFound = false) where T : class
    {
        // Preserve an override's path prefix even when the configured address has no trailing slash.
        var baseAddress = BaseAddress.OriginalString;
        var address = baseAddress.EndsWith('/') ? baseAddress + path : $"{baseAddress}/{path}";
        if (string.IsNullOrWhiteSpace(_settings.ApiKey))
        {
            throw MaxioException.Unavailable();
        }

        using var request = new HttpRequestMessage(method, address) { Content = content };
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_settings.ApiKey}:x"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (response.StatusCode == HttpStatusCode.UnprocessableEntity && method == HttpMethod.Post)
            {
                var validation = await response.Content.ReadFromJsonAsync<MaxioValidationError>(Json, cancellationToken);
                if (IsValidationError(validation?.Errors ?? default, path == "customers.json"))
                {
                    throw MaxioException.Rejected();
                }
            }

            var expectedStatus = method == HttpMethod.Post ? HttpStatusCode.Created : HttpStatusCode.OK;
            if (response.StatusCode != expectedStatus)
            {
                logger.LogWarning("Maxio returned HTTP {StatusCode} for a billing request.", (int)response.StatusCode);
                throw response.StatusCode == HttpStatusCode.TooManyRequests
                    ? MaxioException.Unavailable()
                    : MaxioException.InvalidResponse();
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken)
                ?? throw MaxioException.InvalidResponse();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("A Maxio billing request timed out.");
            throw new MaxioException(StatusCodes.Status504GatewayTimeout, "The billing provider did not respond in time.");
        }
        catch (HttpRequestException exception)
        {
            logger.LogWarning("A Maxio billing request failed with {RequestError}.", exception.HttpRequestError);
            throw MaxioException.InvalidResponse();
        }
        catch (JsonException)
        {
            logger.LogWarning("Maxio returned invalid billing JSON.");
            throw MaxioException.InvalidResponse();
        }
    }

    private static bool IsValidationError(JsonElement errors, bool customerRequest)
    {
        if (errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
        {
            foreach (var error in errors.EnumerateArray())
            {
                if (error.ValueKind != JsonValueKind.String) return false;
            }

            return true;
        }

        return customerRequest && errors.ValueKind == JsonValueKind.Object &&
            errors.TryGetProperty("customer", out var customer) && customer.ValueKind == JsonValueKind.String;
    }
}
