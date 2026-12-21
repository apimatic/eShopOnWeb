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

namespace Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;

/// <summary>
/// Hand-written client for the operations of the Maxio Advanced Billing OpenAPI document
/// that this integration needs. Paths, parameters, payloads, basic authentication and
/// error shapes all follow maxio-spec/maxio/openapi.yaml.
/// </summary>
public interface IMaxioClient
{
    Task<IReadOnlyList<MaxioProduct>> ListProductsForFamilyAsync(string familyHandle, CancellationToken cancellationToken);
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken);
    Task<MaxioCustomer> CreateCustomerAsync(string firstName, string lastName, string email, string reference, CancellationToken cancellationToken);
    Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken);
    Task<MaxioSubscription> CreateSubscriptionAsync(string productHandle, int customerId, string reference, CancellationToken cancellationToken);
    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken);
}

public sealed class MaxioClient : IMaxioClient
{
    private const string HttpClientName = "Maxio";
    private const int MaxPageSize = 200; // per_page maximum declared by the spec
    private const int MaxPages = 10;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly MaxioOptions _options;

    public MaxioClient(IHttpClientFactory httpClientFactory, IOptions<MaxioOptions> options)
    {
        _httpClientFactory = httpClientFactory;
        _options = options.Value;
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsForFamilyAsync(string familyHandle, CancellationToken cancellationToken)
    {
        // Spec: /product_families/{product_family_id}/products.json accepts the family id
        // or its handle prefixed with "handle:".
        var path = $"product_families/handle:{Uri.EscapeDataString(familyHandle)}/products.json";
        var products = new List<MaxioProduct>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var response = await GetAsync<List<MaxioProductResponse>>(
                $"{path}?page={page}&per_page={MaxPageSize}", cancellationToken) ?? new List<MaxioProductResponse>();

            products.AddRange(response.Where(item => item.Product is not null).Select(item => item.Product!));
            if (response.Count < MaxPageSize)
            {
                break;
            }
        }

        return products;
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await GetAsync<MaxioCustomerResponse>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            cancellationToken,
            allowNotFound: true);
        return response?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(
        string firstName, string lastName, string email, string reference, CancellationToken cancellationToken)
    {
        var response = await PostAsync<MaxioCustomerResponse>("customers.json", new MaxioCreateCustomerRequest
        {
            Customer = new MaxioCustomerAttributes
            {
                FirstName = firstName,
                LastName = lastName,
                Email = email,
                Reference = reference
            }
        }, cancellationToken);
        return response.Customer ?? throw new InvalidOperationException("Maxio returned an empty customer response.");
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await GetAsync<MaxioSubscriptionResponse>(
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}",
            cancellationToken,
            allowNotFound: true);
        return response?.Subscription;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        string productHandle, int customerId, string reference, CancellationToken cancellationToken)
    {
        var response = await PostAsync<MaxioSubscriptionResponse>("subscriptions.json", new MaxioCreateSubscriptionRequest
        {
            Subscription = new MaxioSubscriptionAttributes
            {
                ProductHandle = productHandle,
                CustomerId = customerId,
                Reference = reference
            }
        }, cancellationToken);
        return response.Subscription ?? throw new InvalidOperationException("Maxio returned an empty subscription response.");
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        var response = await GetAsync<List<MaxioSubscriptionResponse>>(
            $"customers/{customerId}/subscriptions.json", cancellationToken) ?? new List<MaxioSubscriptionResponse>();
        return response.Where(item => item.Subscription is not null).Select(item => item.Subscription!).ToList();
    }

    private Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken, bool allowNotFound = false) where T : class
    {
        return SendAsync<T>(HttpMethod.Get, path, body: null, cancellationToken,
            allowRetry: true, allowNotFound: allowNotFound);
    }

    private async Task<T> PostAsync<T>(string path, object body, CancellationToken cancellationToken) where T : class
    {
        // POSTs are never retried: they are not idempotent and could create duplicate entities.
        var result = await SendAsync<T>(HttpMethod.Post, path, body, cancellationToken,
            allowRetry: false, allowNotFound: false);
        return result ?? throw new InvalidOperationException($"Maxio returned an empty response for POST {path}.");
    }

    private async Task<T?> SendAsync<T>(
        HttpMethod method,
        string path,
        object? body,
        CancellationToken cancellationToken,
        bool allowRetry,
        bool allowNotFound) where T : class
    {
        if (!_options.TryResolveBaseAddress(out var baseAddress, out var configurationError))
        {
            throw new MaxioConfigurationException(configurationError!);
        }

        const int maxAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            using var client = _httpClientFactory.CreateClient(HttpClientName);
            client.BaseAddress = baseAddress;
            client.Timeout = RequestTimeout;

            using var request = new HttpRequestMessage(method, path);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            // Spec security scheme: HTTP Basic, username = API key, password = "x".
            request.Headers.Authorization = new AuthenticationHeaderValue(
                "Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.ApiKey}:x")));
            if (body is not null)
            {
                request.Content = JsonContent.Create(body, options: JsonOptions);
            }

            try
            {
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

                if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }

                if (!response.IsSuccessStatusCode)
                {
                    var errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
                    var apiException = MaxioApiException.FromResponse(response.StatusCode, method, path, errorBody);
                    if (allowRetry && IsTransient(response.StatusCode) && attempt < maxAttempts)
                    {
                        await PauseAsync(attempt, cancellationToken);
                        continue;
                    }

                    throw apiException;
                }

                if (response.StatusCode == HttpStatusCode.NoContent)
                {
                    return null;
                }

                return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken);
            }
            catch (HttpRequestException) when (allowRetry && attempt < maxAttempts)
            {
                await PauseAsync(attempt, cancellationToken);
            }
        }
    }

    private static bool IsTransient(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.TooManyRequests
            or HttpStatusCode.InternalServerError
            or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout;

    private static Task PauseAsync(int attempt, CancellationToken cancellationToken) =>
        Task.Delay(TimeSpan.FromMilliseconds(200 * Math.Pow(2, attempt - 1)), cancellationToken);
}
