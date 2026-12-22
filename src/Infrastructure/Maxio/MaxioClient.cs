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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// HTTP client for the Maxio Advanced Billing (Chargify) REST API.
///
/// Authentication is HTTP Basic with the API key as the username and the
/// literal character "x" as the password (the documented Maxio scheme).
/// The base address is <see cref="MaxioOptions.BaseUrl"/> when configured,
/// otherwise it is derived from the site subdomain and environment.
/// </summary>
public class MaxioClient : IMaxioClient
{
    private const int ListPageSize = 200;

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _httpClient;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        var maxioOptions = options?.Value ?? throw new ArgumentNullException(nameof(options));
        if (string.IsNullOrWhiteSpace(maxioOptions.ApiKey))
        {
            throw new InvalidOperationException(
                $"{MaxioOptions.SectionName}:{nameof(MaxioOptions.ApiKey)} is not configured. " +
                "Supply the Maxio API key via user-secrets, environment variables, or configuration.");
        }

        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _httpClient.BaseAddress = maxioOptions.ResolveBaseUrl();

        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{maxioOptions.ApiKey}:x"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task<MaxioProductFamily?> FindProductFamilyByHandleAsync(string handle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(handle))
        {
            throw new ArgumentException("Product family handle must be provided.", nameof(handle));
        }

        var families = await GetListAsync<ProductFamilyEnvelope>($"product_families.json?per_page={ListPageSize}", cancellationToken)
            .ConfigureAwait(false);

        return families
            .Select(f => f.ProductFamily)
            .FirstOrDefault(p => p is { ArchivedAt: null } &&
                                 string.Equals(p.Handle, handle, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListPlansAsync(long productFamilyId, CancellationToken cancellationToken = default)
    {
        var products = await GetListAsync<ProductEnvelope>($"product_families/{productFamilyId}/products.json?per_page={ListPageSize}", cancellationToken)
            .ConfigureAwait(false);

        return products
            .Select(p => p.Product)
            .Where(p => p is { ArchivedAt: null })
            .ToList();
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            throw new ArgumentException("Customer reference must be provided.", nameof(reference));
        }

        var uri = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        try
        {
            using var response = await SendAsync(HttpMethod.Get, uri, content: null, cancellationToken).ConfigureAwait(false);
            var envelope = await response.Content.ReadFromJsonAsync<CustomerEnvelope>(SerializerOptions, cancellationToken).ConfigureAwait(false);
            return envelope?.Customer;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == (int)HttpStatusCode.NotFound)
        {
            // A missing customer is an expected outcome here (the caller decides
            // whether to create one), not an error.
            return null;
        }
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerRequest request, CancellationToken cancellationToken = default)
    {
        if (request is null) throw new ArgumentNullException(nameof(request));
        if (string.IsNullOrWhiteSpace(request.Reference))
        {
            throw new ArgumentException("A customer reference is required.", nameof(request));
        }

        using var response = await SendAsync(
            HttpMethod.Post,
            "customers.json",
            JsonContent.Create(new { customer = request }, options: SerializerOptions),
            cancellationToken).ConfigureAwait(false);

        var envelope = await response.Content.ReadFromJsonAsync<CustomerEnvelope>(SerializerOptions, cancellationToken).ConfigureAwait(false);
        return envelope?.Customer ?? throw new MaxioApiException(
            (int)HttpStatusCode.BadGateway,
            new[] { "Maxio returned an empty customer response." });
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var subscriptions = await GetListAsync<SubscriptionEnvelope>($"customers/{customerId}/subscriptions.json?per_page={ListPageSize}", cancellationToken)
            .ConfigureAwait(false);

        return subscriptions
            .Select(s => s.Subscription)
            .Where(s => s is not null)
            .ToList()!;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionRequest request, CancellationToken cancellationToken = default)
    {
        if (request is null) throw new ArgumentNullException(nameof(request));
        if (request.CustomerId is null && string.IsNullOrWhiteSpace(request.CustomerReference))
        {
            throw new ArgumentException("Either a customer id or a customer reference is required.", nameof(request));
        }
        if (string.IsNullOrWhiteSpace(request.ProductHandle) && request.ProductPricePointId is null)
        {
            throw new ArgumentException("Either a product handle or a product price point id is required.", nameof(request));
        }

        using var response = await SendAsync(
            HttpMethod.Post,
            "subscriptions.json",
            JsonContent.Create(new { subscription = request }, options: SerializerOptions),
            cancellationToken).ConfigureAwait(false);

        var envelope = await response.Content.ReadFromJsonAsync<SubscriptionEnvelope>(SerializerOptions, cancellationToken).ConfigureAwait(false);
        return envelope?.Subscription ?? throw new MaxioApiException(
            (int)HttpStatusCode.BadGateway,
            new[] { "Maxio returned an empty subscription response." });
    }

    private async Task<List<T>> GetListAsync<T>(string uri, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, uri, content: null, cancellationToken).ConfigureAwait(false);
        var list = await response.Content.ReadFromJsonAsync<List<T>>(SerializerOptions, cancellationToken).ConfigureAwait(false);
        return list ?? new List<T>();
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string uri, HttpContent? content, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, uri);
        if (content is not null)
        {
            request.Content = content;
        }

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "Maxio API request {Method} {Uri} failed at the transport level.", method, uri);
            throw new MaxioApiException(
                (int)HttpStatusCode.BadGateway,
                new[] { $"Could not reach the Maxio API: {ex.Message}" });
        }

        if (!response.IsSuccessStatusCode)
        {
            var exception = await ToApiExceptionAsync(response, cancellationToken).ConfigureAwait(false);
            _logger.LogWarning(
                "Maxio API {Method} {Uri} responded with {StatusCode}: {Errors}",
                method, uri, exception.StatusCode, string.Join("; ", exception.Errors));
            response.Dispose();
            throw exception;
        }

        return response;
    }

    private static async Task<MaxioApiException> ToApiExceptionAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var errors = new List<string>();
        try
        {
            var body = await response.Content.ReadFromJsonAsync<MaxioErrorEnvelope>(SerializerOptions, cancellationToken).ConfigureAwait(false);
            if (body?.Errors is { Count: > 0 })
            {
                errors.AddRange(body.Errors);
            }
            else if (!string.IsNullOrWhiteSpace(body?.Error))
            {
                errors.Add(body.Error!);
            }
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or HttpRequestException)
        {
            // Fall through to the generic message below; the status code is what matters.
        }

        if (errors.Count == 0)
        {
            errors.Add($"Maxio API request failed with {(int)response.StatusCode} {response.ReasonPhrase}.".Trim());
        }

        return new MaxioApiException((int)response.StatusCode, errors);
    }
}