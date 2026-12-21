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

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <inheritdoc />
public sealed class MaxioBillingClient : IMaxioBillingClient
{
    private const int PageSize = 200;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioBillingClient> _logger;
    private readonly string _baseUrl;
    private readonly string _basicAuth;
    private readonly SemaphoreSlim _siteGate = new(1, 1);
    private MaxioSite? _cachedSite;

    public MaxioBillingClient(
        HttpClient httpClient,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioBillingClient> logger)
    {
        _settings = settings.Value;
        _settings.Validate();
        _httpClient = httpClient;
        _logger = logger;
        _baseUrl = _settings.ResolveBaseUrl();
        _basicAuth = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_settings.ApiKey}:X"));
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken)
    {
        var family = Uri.EscapeDataString($"handle:{_settings.ProductFamilyHandle}");
        var products = new List<MaxioProduct>();

        // Maxio paginates list endpoints (200 is the maximum page size). Walk all pages
        // so a larger catalog does not silently truncate the available plans.
        for (var page = 1; ; page++)
        {
            var payload = await SendAsync(
                HttpMethod.Get,
                $"product_families/{family}/products.json?per_page=200&page={page}",
                body: null,
                cancellationToken);

            var batch = Deserialize<List<ProductWrapper>>(payload!);
            products.AddRange(batch.Select(wrapper => wrapper.Product)
                .Where(product => product.ArchivedAt is null && !string.IsNullOrWhiteSpace(product.Handle)));

            if (batch.Count < PageSize)
                break;
        }

        _logger.LogDebug("Maxio returned {ProductCount} plans for the configured product family.", products.Count);
        return products;
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var payload = await SendAsync(
            HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            body: null,
            cancellationToken,
            allowNotFound: true);

        return payload is null ? null : Deserialize<CustomerWrapper>(payload).Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(
        string reference,
        string email,
        string uniquenessToken,
        CancellationToken cancellationToken)
    {
        var body = new CreateCustomerBody
        {
            Customer = new CustomerAttributes
            {
                FirstName = CustomerFirstName(email),
                LastName = "Subscriber",
                Email = email,
                Reference = reference
            },
            UniquenessToken = uniquenessToken
        };

        try
        {
            var payload = await SendAsync(HttpMethod.Post, "customers.json", body, cancellationToken);
            return Deserialize<CustomerWrapper>(payload!).Customer;
        }
        catch (MaxioApiException exception) when (exception.IsConflict)
        {
            // A duplicate-submission response means the original call may have succeeded.
            // Reconcile by reference instead of blindly retrying.
            var existing = await FindCustomerByReferenceAsync(reference, cancellationToken);
            if (existing is not null)
            {
                _logger.LogInformation("Reconciled a duplicate Maxio customer submission by reference.");
                return existing;
            }

            throw;
        }
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var payload = await SendAsync(
            HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}",
            body: null,
            cancellationToken,
            allowNotFound: true);

        return payload is null ? null : Deserialize<SubscriptionWrapper>(payload).Subscription;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        int customerId,
        string productHandle,
        string reference,
        string paymentCollectionMethod,
        string uniquenessToken,
        CancellationToken cancellationToken)
    {
        var body = new CreateSubscriptionBody
        {
            Subscription = new SubscriptionAttributes
            {
                ProductHandle = productHandle,
                CustomerId = customerId,
                Reference = reference,
                PaymentCollectionMethod = paymentCollectionMethod
            },
            UniquenessToken = uniquenessToken
        };

        try
        {
            var payload = await SendAsync(HttpMethod.Post, "subscriptions.json", body, cancellationToken);
            return Deserialize<SubscriptionWrapper>(payload!).Subscription;
        }
        catch (MaxioApiException exception) when (exception.IsConflict)
        {
            var existing = await FindSubscriptionByReferenceAsync(reference, cancellationToken);
            if (existing is not null)
            {
                _logger.LogInformation("Reconciled a duplicate Maxio subscription submission by reference.");
                return existing;
            }

            throw;
        }
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(
        int customerId,
        CancellationToken cancellationToken)
    {
        var subscriptions = new List<MaxioSubscription>();

        for (var page = 1; ; page++)
        {
            var payload = await SendAsync(
                HttpMethod.Get,
                $"customers/{customerId}/subscriptions.json?per_page=200&page={page}",
                body: null,
                cancellationToken);

            var batch = Deserialize<List<SubscriptionWrapper>>(payload!);
            subscriptions.AddRange(batch.Select(wrapper => wrapper.Subscription));

            if (batch.Count < PageSize)
                break;
        }

        return subscriptions;
    }

    public async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        if (_cachedSite is not null)
            return _cachedSite;

        await _siteGate.WaitAsync(cancellationToken);
        try
        {
            if (_cachedSite is null)
            {
                var payload = await SendAsync(HttpMethod.Get, "site.json", body: null, cancellationToken);
                _cachedSite = Deserialize<SiteWrapper>(payload!).Site;
            }

            return _cachedSite;
        }
        finally
        {
            _siteGate.Release();
        }
    }

    private async Task<string?> SendAsync(
        HttpMethod method,
        string path,
        object? body,
        CancellationToken cancellationToken,
        bool allowNotFound = false)
    {
        using var request = new HttpRequestMessage(method, new Uri(_baseUrl + path.TrimStart('/')));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", _basicAuth);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
            request.Content = JsonContent.Create(body, options: JsonOptions);

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var payload = await response.Content.ReadAsStringAsync(cancellationToken);

        if (response.IsSuccessStatusCode)
            return payload;

        if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
            return null;

        _logger.LogWarning(
            "Maxio {Method} {Path} failed with status {StatusCode}.",
            method,
            path.Split('?')[0],
            (int)response.StatusCode);

        throw new MaxioApiException(response.StatusCode, ExtractErrors(payload), path.Split('?')[0]);
    }

    private static T Deserialize<T>(string payload)
    {
        return JsonSerializer.Deserialize<T>(payload, JsonOptions)
            ?? throw new InvalidOperationException("Maxio returned an empty or unexpected response body.");
    }

    private static IReadOnlyList<string> ExtractErrors(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
            return new[] { "No response body." };

        try
        {
            using var document = JsonDocument.Parse(payload);
            if (!document.RootElement.TryGetProperty("errors", out var errors))
                return new[] { Truncate(payload) };

            if (errors.ValueKind == JsonValueKind.Array)
                return errors.EnumerateArray().Select(error => error.GetString() ?? error.ToString()).ToList();

            if (errors.ValueKind == JsonValueKind.Object)
                return errors.EnumerateObject()
                    .Select(property => $"{property.Name}: {property.Value.GetString()}")
                    .ToList();
        }
        catch (JsonException)
        {
            // Fall through to the raw (truncated) payload.
        }

        return new[] { Truncate(payload) };
    }

    private static string Truncate(string value) =>
        value.Length <= 300 ? value : value[..300] + "...";

    private static string CustomerFirstName(string email)
    {
        var localPart = email.Split('@')[0];
        return string.IsNullOrWhiteSpace(localPart) ? "eShopOnWeb" : localPart[..Math.Min(localPart.Length, 30)];
    }
}
