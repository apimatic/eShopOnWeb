using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Typed HTTP client for the operations of the Maxio Advanced Billing OpenAPI spec that this app uses.
/// Failures surface as <see cref="BillingRejectedException"/> (422) or <see cref="BillingProviderException"/>.
/// </summary>
public class MaxioClient
{
    private const int MaxPageSize = 200;

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient httpClient, ILogger<MaxioClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    /// <summary>Operation: listProductsForProductFamily. Archived products are excluded by default.</summary>
    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(string productFamilyHandle, CancellationToken cancellationToken)
    {
        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var batch = await GetAsync<List<MaxioProductResponse>>(
                $"product_families/handle:{Uri.EscapeDataString(productFamilyHandle)}/products.json?page={page}&per_page={MaxPageSize}",
                cancellationToken);

            products.AddRange(batch.Select(item => item.Product));
            if (batch.Count < MaxPageSize)
            {
                return products;
            }
        }
    }

    /// <summary>Operation: readCustomerByReference. Returns null when no customer has the reference.</summary>
    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}");
        var response = await SendAsync<MaxioCustomerResponse>(request, cancellationToken, nullOnNotFound: true);
        return response?.Customer;
    }

    /// <summary>Operation: createCustomer</summary>
    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken)
    {
        var response = await PostAsync<MaxioCreateCustomerRequest, MaxioCustomerResponse>(
            "customers.json", new MaxioCreateCustomerRequest(customer), cancellationToken);
        return response.Customer;
    }

    /// <summary>Operation: listCustomerSubscriptions</summary>
    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var response = await GetAsync<List<MaxioSubscriptionResponse>>($"customers/{customerId}/subscriptions.json", cancellationToken);
        return response.Select(item => item.Subscription).ToList();
    }

    /// <summary>Operation: createSubscription</summary>
    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscription subscription, CancellationToken cancellationToken)
    {
        var response = await PostAsync<MaxioCreateSubscriptionRequest, MaxioSubscriptionResponse>(
            "subscriptions.json", new MaxioCreateSubscriptionRequest(subscription), cancellationToken);
        return response.Subscription;
    }

    private async Task<TResponse> GetAsync<TResponse>(string uri, CancellationToken cancellationToken) where TResponse : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        return (await SendAsync<TResponse>(request, cancellationToken))!;
    }

    private async Task<TResponse> PostAsync<TRequest, TResponse>(string uri, TRequest body, CancellationToken cancellationToken) where TResponse : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = JsonContent.Create(body, options: _jsonOptions)
        };
        return (await SendAsync<TResponse>(request, cancellationToken))!;
    }

    /// <returns>The deserialized body; null only for a 404 when <paramref name="nullOnNotFound"/> is set.</returns>
    private async Task<TResponse?> SendAsync<TResponse>(HttpRequestMessage request, CancellationToken cancellationToken,
        bool nullOnNotFound = false) where TResponse : class
    {
        // Query strings carry customer references, so only the path is ever logged.
        var operation = $"{request.Method} {request.RequestUri!.OriginalString.Split('?')[0]}";

        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            _logger.LogInformation("Maxio {Operation} responded {StatusCode}", operation, (int)response.StatusCode);

            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<TResponse>(_jsonOptions, cancellationToken)
                    ?? throw new JsonException("The response body was empty.");
            }

            if (response.StatusCode == HttpStatusCode.NotFound && nullOnNotFound)
            {
                return null;
            }

            var errors = ParseErrors(await response.Content.ReadAsStringAsync(cancellationToken));
            if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                _logger.LogWarning("Maxio {Operation} was rejected: {Errors}", operation, string.Join(" ", errors));
                throw new BillingRejectedException(errors);
            }

            _logger.LogError("Maxio {Operation} failed with {StatusCode}: {Errors}", operation, (int)response.StatusCode, string.Join(" ", errors));
            throw Failure(MaxioRetryHandler.IsTransient(response.StatusCode));
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} failed", operation);
            throw Failure(isTransient: true, ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Maxio {Operation} timed out", operation);
            throw Failure(isTransient: true, ex);
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} returned an unexpected body", operation);
            throw Failure(isTransient: false, ex);
        }
    }

    private static BillingProviderException Failure(bool isTransient, Exception? innerException = null) => new(
        isTransient
            ? "The billing provider is temporarily unavailable. It is safe to retry the request."
            : "The billing provider could not process the request.",
        isTransient,
        innerException);

    /// <summary>
    /// Reads the "errors" member, which per the spec is either a list of messages (Error-List-Response) or an
    /// object of messages keyed by field (Customer-Error). Bodies of any other shape yield no messages.
    /// </summary>
    private static IReadOnlyList<string> ParseErrors(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("errors", out var errors))
            {
                return Array.Empty<string>();
            }

            return errors.ValueKind switch
            {
                JsonValueKind.Array => errors.EnumerateArray().Select(error => error.ToString()).ToList(),
                JsonValueKind.Object => errors.EnumerateObject().Select(error => $"{error.Name}: {error.Value}").ToList(),
                JsonValueKind.String => new[] { errors.GetString()! },
                _ => Array.Empty<string>()
            };
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }
}
