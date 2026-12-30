using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed class MaxioClient(HttpClient http, ILogger<MaxioClient> logger)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    internal async Task<MaxioSite> ReadSiteAsync(CancellationToken cancellationToken) =>
        (await SendAsync<MaxioSiteResponse>("readSite", HttpMethod.Get, "site.json", cancellationToken))!.Site
        ?? throw InvalidResponse();

    internal async Task<MaxioProductResponse[]> ListProductsAsync(
        string familyHandle, int page, int pageSize, CancellationToken cancellationToken) =>
        (await SendAsync<MaxioProductResponse[]>("listProductsForProductFamily", HttpMethod.Get,
            $"product_families/handle:{Uri.EscapeDataString(familyHandle)}/products.json?page={page}&per_page={pageSize}",
            cancellationToken))!;

    internal async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioCustomerResponse>("readCustomerByReference", HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken, allowMissing: true);
        return response is null ? null : response.Customer ?? throw InvalidResponse();
    }

    internal async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken) =>
        (await SendAsync<MaxioCustomerResponse>("createCustomer", HttpMethod.Post, "customers.json", cancellationToken,
            JsonContent.Create(new MaxioCreateCustomerRequest(customer), options: Json)))!.Customer ?? throw InvalidResponse();

    internal async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSubscriptionResponse>("findSubscription", HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken, allowMissing: true);
        return response is null ? null : response.Subscription ?? throw InvalidResponse();
    }

    internal async Task<MaxioSubscription> CreateSubscriptionAsync(
        MaxioCreateSubscription subscription, CancellationToken cancellationToken) =>
        (await SendAsync<MaxioSubscriptionResponse>("createSubscription", HttpMethod.Post, "subscriptions.json", cancellationToken,
            JsonContent.Create(new MaxioCreateSubscriptionRequest(subscription), options: Json)))!.Subscription ?? throw InvalidResponse();

    internal async Task<MaxioSubscriptionResponse[]> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken) =>
        (await SendAsync<MaxioSubscriptionResponse[]>("listCustomerSubscriptions", HttpMethod.Get,
            $"customers/{customerId}/subscriptions.json", cancellationToken))!;

    internal static MaxioException InvalidResponse() =>
        new(StatusCodes.Status502BadGateway, "The billing provider returned an unexpected response.");

    private async Task<T?> SendAsync<T>(string operation, HttpMethod method, string path,
        CancellationToken cancellationToken, JsonContent? content = null, bool allowMissing = false) where T : class
    {
        // Treat an override path as a prefix, including when it has no trailing slash.
        using var request = new HttpRequestMessage(method, $"{http.BaseAddress!.AbsoluteUri.TrimEnd('/')}/{path}")
        {
            Content = content
        };

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (method == HttpMethod.Post && response.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                var rejection = await response.Content.ReadFromJsonAsync<MaxioValidationResponse>(Json, cancellationToken);
                if (rejection?.Errors.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object))
                {
                    throw InvalidResponse();
                }

                // Keep provider validation messages (which may include customer data) out of responses and logs.
                throw new MaxioException(StatusCodes.Status422UnprocessableEntity, "The billing provider rejected the enrollment.");
            }

            var expectedStatus = method == HttpMethod.Post ? HttpStatusCode.Created : HttpStatusCode.OK;
            if (response.StatusCode != expectedStatus)
            {
                logger.LogWarning("Maxio operation {Operation} returned HTTP {StatusCode}.", operation, (int)response.StatusCode);
                if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
                {
                    throw new MaxioException(StatusCodes.Status503ServiceUnavailable, "The billing provider is temporarily unavailable.");
                }

                throw InvalidResponse();
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken) ?? throw InvalidResponse();
        }
        catch (JsonException)
        {
            logger.LogWarning("Maxio operation {Operation} returned invalid JSON.", operation);
            throw InvalidResponse();
        }
        catch (HttpRequestException)
        {
            logger.LogWarning("Maxio operation {Operation} could not reach the billing provider.", operation);
            throw new MaxioException(StatusCodes.Status503ServiceUnavailable, "The billing provider is temporarily unavailable.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Maxio operation {Operation} timed out.", operation);
            throw new MaxioException(StatusCodes.Status504GatewayTimeout, "The billing provider timed out.");
        }
    }
}

internal sealed class MaxioException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}
