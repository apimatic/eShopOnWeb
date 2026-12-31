using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Typed client for the operations of the Maxio Advanced Billing specification that this application uses.
/// Base address and Basic authentication are set up in the DI registration.
/// </summary>
public class MaxioClient
{
    private readonly HttpClient _http;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient http, ILogger<MaxioClient> logger)
    {
        _http = http;
        _logger = logger;
    }

    /// <summary>listProductsForProductFamily</summary>
    public async Task<IReadOnlyList<MaxioProduct>> ListProductsForProductFamilyAsync(string productFamilyHandle,
        int page, int perPage, CancellationToken cancellationToken = default)
    {
        var path = string.Create(CultureInfo.InvariantCulture,
            $"product_families/handle:{Uri.EscapeDataString(productFamilyHandle)}/products.json?page={page}&per_page={perPage}");

        var items = await SendAsync<List<MaxioProductResponse>>(HttpMethod.Get, path, null, cancellationToken);
        return items.Select(i => i.Product).ToList();
    }

    /// <summary>readCustomerByReference. Returns null when there is no such customer.</summary>
    public async Task<MaxioCustomer?> ReadCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Get,
                $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", null, cancellationToken);
            return response.Customer;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>createCustomer</summary>
    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomerRequest request,
        CancellationToken cancellationToken = default)
    {
        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Post, "customers.json",
            JsonContent.Create(request), cancellationToken);
        return response.Customer;
    }

    /// <summary>listCustomerSubscriptions</summary>
    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId,
        CancellationToken cancellationToken = default)
    {
        var path = string.Create(CultureInfo.InvariantCulture, $"customers/{customerId}/subscriptions.json");

        var items = await SendAsync<List<MaxioSubscriptionResponse>>(HttpMethod.Get, path, null, cancellationToken);
        return items.Select(i => i.Subscription).ToList();
    }

    /// <summary>createSubscription</summary>
    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscriptionRequest request,
        CancellationToken cancellationToken = default)
    {
        var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Post, "subscriptions.json",
            JsonContent.Create(request), cancellationToken);
        return response.Subscription;
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, HttpContent? content,
        CancellationToken cancellationToken) where T : class
    {
        // Query strings carry the shopper's reference, so only the path is logged.
        var loggedPath = path.Split('?')[0];

        using var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Accept.ParseAdd("application/json");

        try
        {
            using var response = await _http.SendAsync(request, cancellationToken);
            _logger.LogInformation("Maxio {Method} {Path} returned {StatusCode}", method, loggedPath, (int)response.StatusCode);

            if (!response.IsSuccessStatusCode)
            {
                var errors = ReadErrors(await response.Content.ReadAsStringAsync(cancellationToken));
                throw new MaxioApiException($"Maxio {method} {loggedPath} failed with status {(int)response.StatusCode}.",
                    response.StatusCode, errors);
            }

            return await response.Content.ReadFromJsonAsync<T>(cancellationToken)
                ?? throw new MaxioApiException($"Maxio {method} {loggedPath} returned an empty body.", null);
        }
        catch (HttpRequestException ex)
        {
            throw new MaxioApiException($"Maxio {method} {loggedPath} could not be reached.", null, innerException: ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioApiException($"Maxio {method} {loggedPath} timed out.", null, innerException: ex);
        }
        catch (JsonException ex)
        {
            throw new MaxioApiException($"Maxio {method} {loggedPath} returned an unreadable body.", null, innerException: ex);
        }
    }

    /// <summary>
    /// The specification's error bodies: "errors" is an array of strings (Error-List-Response) or an
    /// object of named messages (Customer-Error-Response).
    /// </summary>
    private static IReadOnlyList<string> ReadErrors(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("errors", out var errors))
            {
                var values = errors.ValueKind switch
                {
                    JsonValueKind.Array => errors.EnumerateArray().ToList(),
                    JsonValueKind.Object => errors.EnumerateObject().Select(p => p.Value).ToList(),
                    _ => new List<JsonElement>()
                };

                return values.Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!).ToList();
            }
        }
        catch (JsonException)
        {
            // Not every error response is JSON.
        }

        return Array.Empty<string>();
    }
}
