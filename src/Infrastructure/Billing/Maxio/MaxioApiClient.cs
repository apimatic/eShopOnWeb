using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// HTTP client for the operations of the Maxio Advanced Billing OpenAPI specification used here.
/// Base address and authentication are set up in <see cref="MaxioDependencies"/>.
/// </summary>
public class MaxioApiClient
{
    public const int MaxPageSize = 200;

    private readonly HttpClient _http;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioApiClient> _logger;

    public MaxioApiClient(HttpClient http, IOptions<MaxioSettings> settings, ILogger<MaxioApiClient> logger)
    {
        _http = http;
        _settings = settings.Value;
        _logger = logger;
    }

    /// <summary>readSite</summary>
    public async Task<MaxioSite> ReadSiteAsync(CancellationToken cancellationToken)
    {
        var response = await GetRequiredAsync<MaxioSiteResponse>("site.json", cancellationToken);
        return response.Site ?? throw Unreadable();
    }

    /// <summary>listProductsForProductFamily, addressing the family by handle.</summary>
    public async Task<IReadOnlyList<MaxioProduct>> ListProductsForProductFamilyAsync(string familyHandle, CancellationToken cancellationToken)
    {
        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var items = await GetRequiredAsync<List<MaxioProductResponse>>(
                $"product_families/handle:{Uri.EscapeDataString(familyHandle)}/products.json?page={page}&per_page={MaxPageSize}",
                cancellationToken);
            products.AddRange(items.Select(i => i.Product).OfType<MaxioProduct>());
            if (items.Count < MaxPageSize)
            {
                return products;
            }
        }
    }

    /// <summary>readCustomerByReference; null when there is none.</summary>
    public async Task<MaxioCustomer?> ReadCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", null, notFoundAsNull: true, cancellationToken);
        return response is null ? null : response.Customer ?? throw Unreadable();
    }

    /// <summary>createCustomer</summary>
    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Post, "customers.json",
            new MaxioCreateCustomerRequest(customer), notFoundAsNull: false, cancellationToken);
        return response?.Customer ?? throw Unreadable();
    }

    /// <summary>listCustomerSubscriptions</summary>
    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        var items = await GetRequiredAsync<List<MaxioSubscriptionResponse>>(
            $"customers/{customerId}/subscriptions.json", cancellationToken);
        return items.Select(i => i.Subscription).OfType<MaxioSubscription>().ToList();
    }

    /// <summary>findSubscription; null when there is none.</summary>
    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", null, notFoundAsNull: true, cancellationToken);
        return response is null ? null : response.Subscription ?? throw Unreadable();
    }

    /// <summary>createSubscription</summary>
    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscription subscription, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Post, "subscriptions.json",
            new MaxioCreateSubscriptionRequest(subscription), notFoundAsNull: false, cancellationToken);
        return response?.Subscription ?? throw Unreadable();
    }

    private async Task<T> GetRequiredAsync<T>(string path, CancellationToken cancellationToken) where T : class =>
        await SendAsync<T>(HttpMethod.Get, path, null, notFoundAsNull: false, cancellationToken) ?? throw Unreadable();

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body, bool notFoundAsNull,
        CancellationToken cancellationToken) where T : class
    {
        if (!_settings.IsConfigured)
        {
            throw new BillingNotConfiguredException();
        }

        // Query strings carry user references (e-mail addresses), so only the path is ever logged.
        var operation = $"{method} {path.Split('?')[0]}";

        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType());
        }

        try
        {
            using var response = await _http.SendAsync(request, cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound && notFoundAsNull)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw await ToExceptionAsync(response, operation, cancellationToken);
            }

            return await response.Content.ReadFromJsonAsync<T>(cancellationToken: cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} failed to connect.", operation);
            throw new BillingUnavailableException("Could not reach the billing provider.", ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError("Maxio {Operation} timed out.", operation);
            throw new BillingUnavailableException("The billing provider did not respond in time.", ex);
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} returned an unreadable response.", operation);
            throw Unreadable(ex);
        }
    }

    private async Task<BillingException> ToExceptionAsync(HttpResponseMessage response, string operation,
        CancellationToken cancellationToken)
    {
        var status = (int)response.StatusCode;
        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            var errors = ParseErrors(await response.Content.ReadAsStringAsync(cancellationToken));
            _logger.LogWarning("Maxio {Operation} was rejected: {Errors}", operation, string.Join(" ", errors));
            return new BillingRejectedException(errors);
        }

        _logger.LogError("Maxio {Operation} failed with status {Status}.", operation, status);
        return response.StatusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                new BillingUnavailableException("The billing provider refused the server's credentials."),
            HttpStatusCode.NotFound =>
                new BillingUnavailableException("The billing provider did not find a configured resource."),
            HttpStatusCode.TooManyRequests =>
                new BillingUnavailableException("The billing provider is rate limiting requests. Try again shortly."),
            _ => new BillingUnavailableException($"The billing provider returned an error (HTTP {status}).")
        };
    }

    // The specification describes "errors" as a list of messages (Error-List-Response)
    // or as an object keyed by field (Customer-Error).
    private static IReadOnlyList<string> ParseErrors(string content)
    {
        try
        {
            using var document = JsonDocument.Parse(content);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("errors", out var errors))
            {
                return Array.Empty<string>();
            }

            return errors.ValueKind switch
            {
                JsonValueKind.Array => errors.EnumerateArray().Select(e => e.ToString()).ToList(),
                JsonValueKind.Object => errors.EnumerateObject().Select(p => $"{p.Name}: {p.Value}").ToList(),
                JsonValueKind.String => new[] { errors.GetString()! },
                _ => Array.Empty<string>()
            };
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private static BillingUnavailableException Unreadable(Exception? inner = null) =>
        new("The billing provider returned an unreadable response.", inner);
}
