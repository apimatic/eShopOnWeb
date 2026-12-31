using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Maxio;

internal sealed class MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    public async Task<MaxioSite> ReadSiteAsync(CancellationToken cancellationToken) =>
        (await SendAsync<MaxioSiteResponse>("readSite", "site.json", cancellationToken))?.Site
        ?? throw MaxioException.Gateway();

    public async Task<MaxioProductResponse[]> ListProductsAsync(CancellationToken cancellationToken)
    {
        var family = Uri.EscapeDataString(options.Value.ProductFamilyHandle!);
        return await SendAsync<MaxioProductResponse[]>("listProductsForProductFamily",
            $"product_families/handle:{family}/products.json", cancellationToken)
            ?? throw MaxioException.Gateway();
    }

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken) =>
        (await SendAsync<MaxioCustomerResponse>("readCustomerByReference",
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken,
            emptyOn: HttpStatusCode.NotFound))?.Customer;

    public async Task<MaxioCustomer?> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken) =>
        (await SendAsync<MaxioCustomerResponse>("createCustomer", "customers.json", cancellationToken,
            new MaxioCreateCustomerRequest(customer), HttpStatusCode.UnprocessableEntity))?.Customer;

    public async Task<MaxioSubscriptionResponse[]> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken) =>
        await SendAsync<MaxioSubscriptionResponse[]>("listCustomerSubscriptions",
            $"customers/{customerId.ToString(CultureInfo.InvariantCulture)}/subscriptions.json", cancellationToken)
        ?? throw MaxioException.Gateway();

    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken) =>
        (await SendAsync<MaxioSubscriptionResponse>("findSubscription",
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken,
            emptyOn: HttpStatusCode.NotFound))?.Subscription;

    public async Task<MaxioSubscription?> CreateSubscriptionAsync(
        MaxioCreateSubscription subscription, CancellationToken cancellationToken) =>
        (await SendAsync<MaxioSubscriptionResponse>("createSubscription", "subscriptions.json", cancellationToken,
            new MaxioCreateSubscriptionRequest(subscription), HttpStatusCode.UnprocessableEntity))?.Subscription;

    private async Task<T?> SendAsync<T>(string operation, string path, CancellationToken cancellationToken,
        object? body = null, HttpStatusCode? emptyOn = null) where T : class
    {
        // Appending to the configured base keeps its path prefix with or without a trailing slash.
        var address = new Uri(http.BaseAddress!.AbsoluteUri.TrimEnd('/') + "/" + path);
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, address);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: Json);
        }

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken) ?? throw MaxioException.Gateway();
            }

            if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                await LogValidationFailureAsync(operation, response.Content, cancellationToken);
            }
            else if (response.StatusCode != emptyOn)
            {
                logger.LogWarning("Maxio operation {Operation} returned HTTP {StatusCode}", operation, (int)response.StatusCode);
            }

            if (response.StatusCode == emptyOn)
            {
                return null;
            }

            throw MaxioException.FromStatus(response.StatusCode);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Maxio operation {Operation} timed out", operation);
            throw MaxioException.Timeout();
        }
        catch (HttpRequestException)
        {
            logger.LogWarning("Maxio operation {Operation} failed to reach the billing provider", operation);
            throw MaxioException.Gateway();
        }
        catch (JsonException)
        {
            logger.LogWarning("Maxio operation {Operation} returned invalid JSON", operation);
            throw MaxioException.Gateway();
        }
    }

    private async Task LogValidationFailureAsync(string operation, HttpContent content, CancellationToken cancellationToken)
    {
        try
        {
            var error = await content.ReadFromJsonAsync<MaxioErrorResponse>(Json, cancellationToken);
            logger.LogInformation("Maxio operation {Operation} returned HTTP 422 with errors of type {ErrorType}",
                operation, error?.Errors.ValueKind);
        }
        catch (JsonException)
        {
            logger.LogWarning("Maxio operation {Operation} returned HTTP 422 with invalid JSON", operation);
        }
    }
}
