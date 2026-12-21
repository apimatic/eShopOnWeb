using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// HTTP transport for the Advanced Billing API. Calls use Basic authentication with the
/// API key as the username and a literal "x" as the password (Maxio's documented scheme).
/// </summary>
public sealed class MaxioClient : IMaxioClient
{
    private const int PageSize = 200;
    private const int MaxResponseBodyChars = 2000;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly IOptions<MaxioOptions> _options;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _httpClient = httpClient;
        _options = options;
        _logger = logger;

        if (string.IsNullOrWhiteSpace(options.Value.ApiKey))
        {
            throw new InvalidOperationException(
                "Maxio:ApiKey is required. Supply it through MAXIO_API_KEY / .NET user-secrets.");
        }

        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes(options.Value.ApiKey + ":x"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListSubscriptionPlansAsync(CancellationToken cancellationToken)
    {
        var familyHandle = Uri.EscapeDataString(_options.Value.ProductFamilyHandle);
        var products = new List<MaxioProduct>();

        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{familyHandle}/products.json?page={page}&per_page={PageSize}";
            var envelope = await SendAsync<List<MaxioProductEnvelope>>(HttpMethod.Get, path, null, false, cancellationToken);
            var pageItems = envelope ?? new List<MaxioProductEnvelope>();
            products.AddRange(pageItems.Where(item => item.Product is not null).Select(item => item.Product!));
            if (pageItems.Count < PageSize)
            {
                break;
            }
        }

        return products;
    }

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var envelope = await SendAsync<MaxioCustomerEnvelope>(
            HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            null,
            allowNotFound: true,
            cancellationToken).ConfigureAwait(false);
        return envelope?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(string reference, string? email, CancellationToken cancellationToken)
    {
        var payload = new
        {
            customer = new
            {
                reference,
                email,
                first_name = FirstNameFromEmail(email) ?? "eShopOnWeb",
                last_name = "Subscriber"
            }
        };

        var envelope = await SendAsync<MaxioCustomerEnvelope>(HttpMethod.Post, "customers.json", payload, false, cancellationToken);
        return envelope?.Customer ?? throw new MaxioApiException(HttpStatusCode.OK, "customers.json", "Missing customer in response.");
    }

    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var envelope = await SendAsync<MaxioSubscriptionEnvelope>(
            HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}",
            null,
            allowNotFound: true,
            cancellationToken).ConfigureAwait(false);
        return envelope?.Subscription;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        int customerId,
        string productHandle,
        string reference,
        CancellationToken cancellationToken)
    {
        // The seeded plans do not require a payment method. Remittance collection
        // creates the subscription without attaching or charging a card; Maxio invoices
        // the customer instead. Automatic collection would require a payment profile.
        var payload = new
        {
            subscription = new
            {
                customer_id = customerId,
                product_handle = productHandle,
                reference,
                payment_collection_method = "remittance"
            }
        };

        var envelope = await SendAsync<MaxioSubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json", payload, false, cancellationToken);
        return envelope?.Subscription ?? throw new MaxioApiException(HttpStatusCode.OK, "subscriptions.json", "Missing subscription in response.");
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        var subscriptions = new List<MaxioSubscription>();

        for (var page = 1; ; page++)
        {
            var path = $"customers/{customerId}/subscriptions.json?page={page}&per_page={PageSize}";
            var envelope = await SendAsync<List<MaxioSubscriptionEnvelope>>(HttpMethod.Get, path, null, false, cancellationToken);
            var pageItems = envelope ?? new List<MaxioSubscriptionEnvelope>();
            subscriptions.AddRange(pageItems.Where(item => item.Subscription is not null).Select(item => item.Subscription!));
            if (pageItems.Count < PageSize)
            {
                break;
            }
        }

        return subscriptions;
    }

    private async Task<T?> SendAsync<T>(
        HttpMethod method,
        string path,
        object? body,
        bool allowNotFound,
        CancellationToken cancellationToken) where T : class
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/json");
        }

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            _logger.LogWarning("Maxio request {Method} {Path} returned {StatusCode}.", method, path, (int)response.StatusCode);
            throw new MaxioApiException(
                response.StatusCode,
                path,
                errorBody.Length <= MaxResponseBodyChars ? errorBody : errorBody[..MaxResponseBodyChars]);
        }

        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json) || json == "null")
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Unable to deserialize Maxio response for {Path}.", path);
            throw new MaxioApiException(response.StatusCode, path, "Response could not be deserialized.");
        }
    }

    private static string? FirstNameFromEmail(string? email)
    {
        var localPart = email?.Split('@').FirstOrDefault();
        return string.IsNullOrWhiteSpace(localPart) ? null : localPart;
    }
}
