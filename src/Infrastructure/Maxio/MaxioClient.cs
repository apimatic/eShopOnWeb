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
/// Thin wrapper over the Maxio Advanced Billing REST API. Failures surface as
/// <see cref="BillingRejectedException"/> (422), <see cref="MaxioOutcomeUnknownException"/> (the
/// request may have taken effect) or <see cref="BillingUnavailableException"/> (anything else).
/// </summary>
internal class MaxioClient
{
    private const int PageSize = 200;

    private static readonly JsonSerializerOptions JsonOptions = new()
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

    public async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken) =>
        (await GetAsync<MaxioSiteEnvelope>("site.json", cancellationToken)).Site;

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(string productFamilyHandle, CancellationToken cancellationToken)
    {
        var products = await ListAsync<MaxioProductEnvelope>(
            $"product_families/handle:{Uri.EscapeDataString(productFamilyHandle)}/products.json?", cancellationToken);
        return products.Select(p => p.Product).ToList();
    }

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken) =>
        (await FindAsync<MaxioCustomerEnvelope>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken))?.Customer;

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioNewCustomer customer, CancellationToken cancellationToken) =>
        (await PostAsync<MaxioCustomerEnvelope>("customers.json", new MaxioCreateCustomerRequest(customer), cancellationToken)).Customer;

    public async Task<IReadOnlyList<MaxioSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var subscriptions = await ListAsync<MaxioSubscriptionEnvelope>($"subscriptions.json?customer_id={customerId}&", cancellationToken);
        return subscriptions.Select(s => s.Subscription).ToList();
    }

    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken) =>
        (await FindAsync<MaxioSubscriptionEnvelope>(
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken))?.Subscription;

    /// <param name="subscription">The subscription to create.</param>
    /// <param name="uniquenessToken">
    /// Resending with the same token cannot create a second subscription: Maxio answers 409 Conflict.
    /// See https://developers.maxio.com/http/getting-started/about-the-api/duplicate-prevention
    /// </param>
    /// <param name="cancellationToken">Cancels waiting for the response.</param>
    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioNewSubscription subscription, string uniquenessToken, CancellationToken cancellationToken) =>
        (await PostAsync<MaxioSubscriptionEnvelope>(
            "subscriptions.json", new MaxioCreateSubscriptionRequest(subscription, uniquenessToken), cancellationToken)).Subscription;

    private async Task<List<T>> ListAsync<T>(string pathAndQuery, CancellationToken cancellationToken)
    {
        var items = new List<T>();
        for (var page = 1; ; page++)
        {
            var batch = await GetAsync<List<T>>($"{pathAndQuery}page={page}&per_page={PageSize}", cancellationToken);
            items.AddRange(batch);
            if (batch.Count < PageSize)
            {
                return items;
            }
        }
    }

    private async Task<T> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        var result = await FindAsync<T>(path, cancellationToken);
        if (result is null)
        {
            _logger.LogError("Maxio has no resource at {Path}; check the Maxio configuration", path);
            throw new BillingUnavailableException();
        }

        return result;
    }

    private Task<T?> FindAsync<T>(string path, CancellationToken cancellationToken) where T : class =>
        SendAsync<T>(HttpMethod.Get, path, null, cancellationToken);

    private async Task<T> PostAsync<T>(string path, object body, CancellationToken cancellationToken) where T : class =>
        await SendAsync<T>(HttpMethod.Post, path, body, cancellationToken) ?? throw new BillingUnavailableException();

    /// <returns>The response body, or null when Maxio answers 404 Not Found.</returns>
    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken cancellationToken) where T : class
    {
        try
        {
            using var request = new HttpRequestMessage(method, path);
            if (body is not null)
            {
                request.Content = JsonContent.Create(body, body.GetType(), options: JsonOptions);
            }

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
                    ?? throw new JsonException("Maxio returned an empty document.");
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var errors = ReadErrors(content);
            _logger.LogWarning("Maxio answered {Method} {Path} with {StatusCode}: {Errors}", method, path, (int)response.StatusCode, errors);

            throw response.StatusCode switch
            {
                HttpStatusCode.UnprocessableEntity => new BillingRejectedException("The billing provider did not accept the request."),
                HttpStatusCode.Conflict or HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError => new MaxioOutcomeUnknownException(),
                _ => new BillingUnavailableException()
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogWarning(ex, "Maxio request {Method} {Path} did not complete", method, path);
            throw new MaxioOutcomeUnknownException(ex);
        }
    }

    private static string ReadErrors(string content)
    {
        try
        {
            var errors = JsonSerializer.Deserialize<MaxioErrorList>(content, JsonOptions)?.Errors;
            return errors is null ? "(no details)" : string.Join("; ", errors);
        }
        catch (JsonException)
        {
            // Some errors are plain text or HTML, and some 422s carry an object instead of a list.
            return content.Length <= 500 ? content : content[..500];
        }
    }
}
