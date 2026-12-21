using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.MaxioBilling.Models;

namespace Microsoft.eShopWeb.MaxioBilling;

/// <summary>
/// HttpClient-based implementation of <see cref="IMaxioBillingClient"/> against the
/// Maxio Advanced Billing API. The base address and Basic-auth header (API key as
/// username, "x" as password) are configured on the typed client at registration time.
/// </summary>
public class MaxioBillingClient : IMaxioBillingClient
{
    private const int PageSize = 200;
    private const int MaxPages = 50;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly HttpClient _http;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioBillingClient> _logger;

    public MaxioBillingClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioBillingClient> logger)
    {
        _http = http;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<MaxioProduct>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        _options.Validate();

        var familySegment = $"handle:{Uri.EscapeDataString(_options.ProductFamilyHandle!)}";
        var products = new List<MaxioProduct>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await GetPagedAsync<MaxioProductEnvelope, MaxioProduct>(
                $"product_families/{familySegment}/products.json?per_page={PageSize}&page={page}",
                envelope => envelope.Product,
                "list plans",
                cancellationToken);

            products.AddRange(batch);

            if (batch.Count < PageSize)
            {
                break;
            }
        }

        products.RemoveAll(p => p.ArchivedAt is not null);
        return products;
    }

    public async Task<MaxioProduct?> GetPlanByHandleAsync(string handle, CancellationToken cancellationToken = default)
    {
        _options.Validate();

        var (_, body) = await SendAsync(
            HttpMethod.Get,
            $"products/handle/{Uri.EscapeDataString(handle)}.json",
            content: null,
            "read plan by handle",
            cancellationToken,
            notFoundIsNull: true);

        if (body is null)
        {
            return null;
        }

        var envelope = Deserialize<MaxioProductEnvelope>(body, "read plan by handle");
        return envelope?.Product;
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        _options.Validate();

        var (_, body) = await SendAsync(
            HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            content: null,
            "find customer",
            cancellationToken,
            notFoundIsNull: true);

        if (body is null)
        {
            return null;
        }

        var envelope = Deserialize<MaxioCustomerEnvelope>(body, "find customer");
        return envelope?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerToCreate customer, CancellationToken cancellationToken = default)
    {
        _options.Validate();

        var payload = new MaxioCreateCustomerRequest { Customer = customer };
        var (_, body) = await SendAsync(
            HttpMethod.Post,
            "customers.json",
            Serialize(payload),
            "create customer",
            cancellationToken);

        var envelope = Deserialize<MaxioCustomerEnvelope>(body, "create customer");
        if (envelope?.Customer is null)
        {
            throw new MaxioApiException(502, new[] { "Maxio returned a successful response without a customer object." }, "create customer");
        }

        return envelope.Customer;
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        _options.Validate();

        var (_, body) = await SendAsync(
            HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}",
            content: null,
            "find subscription",
            cancellationToken,
            notFoundIsNull: true);

        if (body is null)
        {
            return null;
        }

        var envelope = Deserialize<MaxioSubscriptionEnvelope>(body, "find subscription");
        return envelope?.Subscription;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionToCreate subscription, string uniquenessToken, CancellationToken cancellationToken = default)
    {
        _options.Validate();

        var payload = new MaxioCreateSubscriptionRequest
        {
            Subscription = subscription,
            UniquenessToken = uniquenessToken,
        };

        var (_, body) = await SendAsync(
            HttpMethod.Post,
            "subscriptions.json",
            Serialize(payload),
            "create subscription",
            cancellationToken);

        var envelope = Deserialize<MaxioSubscriptionEnvelope>(body, "create subscription");
        if (envelope?.Subscription is null)
        {
            throw new MaxioApiException(502, new[] { "Maxio returned a successful response without a subscription object." }, "create subscription");
        }

        return envelope.Subscription;
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        _options.Validate();

        var subscriptions = new List<MaxioSubscription>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await GetPagedAsync<MaxioSubscriptionEnvelope, MaxioSubscription>(
                $"subscriptions.json?customer_id={customerId}&per_page={PageSize}&page={page}",
                envelope => envelope.Subscription,
                "list customer subscriptions",
                cancellationToken);

            subscriptions.AddRange(batch);

            if (batch.Count < PageSize)
            {
                break;
            }
        }

        return subscriptions;
    }

    private async Task<List<TPayload>> GetPagedAsync<TEnvelope, TPayload>(
        string url,
        Func<TEnvelope, TPayload?> selector,
        string operation,
        CancellationToken cancellationToken)
        where TEnvelope : class
        where TPayload : class
    {
        var (_, body) = await SendAsync(HttpMethod.Get, url, content: null, operation, cancellationToken);
        var envelopes = Deserialize<List<TEnvelope>>(body, operation) ?? new List<TEnvelope>();

        var results = new List<TPayload>();
        foreach (var envelope in envelopes)
        {
            var item = selector(envelope);
            if (item is not null)
            {
                results.Add(item);
            }
        }

        return results;
    }

    /// <summary>
    /// Sends a request and returns the buffered response body. Non-success statuses throw
    /// <see cref="MaxioApiException"/>; when <paramref name="notFoundIsNull"/> is set a 404
    /// yields a null body instead (used by the lookup endpoints).
    /// </summary>
    private async Task<(HttpStatusCode StatusCode, string? Body)> SendAsync(
        HttpMethod method,
        string url,
        string? content,
        string operation,
        CancellationToken cancellationToken,
        bool notFoundIsNull = false)
    {
        using var request = new HttpRequestMessage(method, url);
        if (content is not null)
        {
            request.Content = new StringContent(content, Encoding.UTF8, "application/json");
        }

        using var response = await SendWithTransportErrorsAsync(request, operation, cancellationToken);
        var body = await response.Content.ReadAsStringAsync();

        if (!response.IsSuccessStatusCode)
        {
            if (notFoundIsNull && response.StatusCode == HttpStatusCode.NotFound)
            {
                return (response.StatusCode, null);
            }

            var errors = ParseErrors(body, response.StatusCode);
            _logger.LogWarning(
                "Maxio API call '{Operation}' returned HTTP {StatusCode}: {Errors}",
                operation,
                (int)response.StatusCode,
                string.Join("; ", errors));

            throw new MaxioApiException((int)response.StatusCode, errors, operation);
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            throw new MaxioApiException((int)response.StatusCode, new[] { "Maxio returned an empty response body." }, operation);
        }

        return (response.StatusCode, body);
    }

    private async Task<HttpResponseMessage> SendWithTransportErrorsAsync(HttpRequestMessage request, string operation, CancellationToken cancellationToken)
    {
        try
        {
            return await _http.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "Maxio API call '{Operation}' failed at the transport level.", operation);
            throw new MaxioApiException(502, new[] { $"Could not reach the Maxio API: {ex.Message}" }, operation);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Maxio API call '{Operation}' timed out.", operation);
            throw new MaxioApiException(504, new[] { "The Maxio API request timed out." }, operation);
        }
    }

    private static List<string> ParseErrors(string body, HttpStatusCode statusCode)
    {
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                var envelope = JsonSerializer.Deserialize<MaxioErrorEnvelope>(body, JsonOptions);
                if (envelope?.Errors is { Count: > 0 } errors)
                {
                    return errors;
                }
            }
            catch (JsonException)
            {
                // Non-JSON error body; fall through to the raw snippet.
            }

            var snippet = body.Length > 500 ? body.Substring(0, 500) + "..." : body;
            return new List<string> { snippet };
        }

        return new List<string> { $"Maxio responded with HTTP {(int)statusCode}." };
    }

    private static T? Deserialize<T>(string body, string operation)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(body, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new MaxioApiException(502, new[] { $"Could not parse the Maxio response for '{operation}': {ex.Message}" }, operation);
        }
    }

    private static string Serialize<T>(T payload) =>
        JsonSerializer.Serialize(payload, JsonOptions);
}