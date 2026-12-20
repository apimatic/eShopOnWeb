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

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Maxio Advanced Billing client. Uses documented endpoints only:
/// /product_families/handle:{handle}/products.json, /customers/lookup.json,
/// /customers.json, /customers/{id}/subscriptions.json, /subscriptions/lookup.json
/// and /subscriptions.json. POSTs carry Maxio's top-level uniqueness_token for
/// server-side duplicate prevention.
/// </summary>
public sealed class MaxioClient : IMaxioClient
{
    private const int PageSize = 200;
    private const int MaxPages = 50;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly ILogger<MaxioClient> _logger;
    private readonly MaxioSettings _settings;

    public MaxioClient(HttpClient httpClient, IOptions<MaxioSettings> options, ILogger<MaxioClient> logger)
    {
        _httpClient = httpClient;
        _settings = options.Value;
        _logger = logger;

        // Maxio uses HTTP Basic auth with the API key as username and 'x' as password.
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_settings.ApiKey}:x"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListFamilyProductsAsync(string familyHandle, CancellationToken cancellationToken)
    {
        var path = $"product_families/handle:{Uri.EscapeDataString(familyHandle)}/products.json";
        var envelopes = await GetAllPagesAsync<MaxioProductEnvelope>(path, cancellationToken);
        return envelopes.Select(e => e.Product).ToList();
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var envelope = await GetOrNullAsync<MaxioCustomerEnvelope>(path, cancellationToken);
        return envelope?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(
        string reference,
        string email,
        string firstName,
        string lastName,
        string uniquenessToken,
        CancellationToken cancellationToken)
    {
        var body = new
        {
            customer = new
            {
                first_name = firstName,
                last_name = lastName,
                email,
                reference
            },
            uniqueness_token = uniquenessToken
        };

        var envelope = await PostAsync<MaxioCustomerEnvelope>("customers.json", body, cancellationToken);
        return envelope.Customer;
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        var path = $"customers/{customerId}/subscriptions.json";
        var envelopes = await GetAllPagesAsync<MaxioSubscriptionEnvelope>(path, cancellationToken);
        return envelopes.Select(e => e.Subscription).ToList();
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var envelope = await GetOrNullAsync<MaxioSubscriptionEnvelope>(path, cancellationToken);
        return envelope?.Subscription;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        int customerId,
        string productHandle,
        string reference,
        string uniquenessToken,
        CancellationToken cancellationToken)
    {
        var body = new
        {
            subscription = new
            {
                customer_id = customerId,
                product_handle = productHandle,
                reference,
                // Invoice (no card capture) — the plans in this family do not require
                // a payment profile, and this integration deliberately collects no card.
                payment_collection_method = "remittance"
            },
            uniqueness_token = uniquenessToken
        };

        var envelope = await PostAsync<MaxioSubscriptionEnvelope>("subscriptions.json", body, cancellationToken);
        return envelope.Subscription;
    }

    private async Task<List<T>> GetAllPagesAsync<T>(string path, CancellationToken cancellationToken)
    {
        var all = new List<T>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var separator = path.Contains('?') ? '&' : '?';
            var pageItems = await GetAsync<List<T>>($"{path}{separator}page={page}&per_page={PageSize}", cancellationToken);
            if (pageItems is null || pageItems.Count == 0)
            {
                break;
            }

            all.AddRange(pageItems);
            if (pageItems.Count < PageSize)
            {
                break;
            }
        }

        return all;
    }

    private async Task<T?> GetOrNullAsync<T>(string path, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return default;
        }

        await EnsureSuccessAsync(response, path, cancellationToken);
        return await ReadJsonAsync<T>(response, path, cancellationToken);
    }

    private async Task<T> GetAsync<T>(string path, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        await EnsureSuccessAsync(response, path, cancellationToken);
        return await ReadJsonAsync<T>(response, path, cancellationToken)
               ?? throw new MaxioApiException((int)response.StatusCode, $"Empty response from Maxio for {path}.", Array.Empty<string>());
    }

    private async Task<T> PostAsync<T>(string path, object body, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(body, JsonOptions);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await _httpClient.PostAsync(path, content, cancellationToken);
        await EnsureSuccessAsync(response, path, cancellationToken);
        return await ReadJsonAsync<T>(response, path, cancellationToken)
               ?? throw new MaxioApiException((int)response.StatusCode, $"Empty response from Maxio for {path}.", Array.Empty<string>());
    }

    private static async Task<T?> ReadJsonAsync<T>(HttpResponseMessage response, string path, CancellationToken cancellationToken)
    {
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        try
        {
            return JsonSerializer.Deserialize<T>(text, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new MaxioApiException(
                (int)response.StatusCode,
                $"Maxio returned invalid JSON for {path}: {ex.Message}",
                Array.Empty<string>());
        }
    }

    private async Task EnsureSuccessAsync(HttpResponseMessage response, string path, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var status = (int)response.StatusCode;
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var errors = MaxioErrorParser.Parse(body);

        _logger.LogWarning("Maxio request {Path} failed with status {Status}: {Errors}", path, status, string.Join("; ", errors));

        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            throw new MaxioDuplicateSubmissionException();
        }

        var detail = errors.Count > 0
            ? string.Join("; ", errors)
            : body.Length == 0 ? "no details returned" : Truncate(body, 300);

        throw new MaxioApiException(status, $"Maxio request {path} failed ({status}): {detail}", errors);
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : string.Concat(value.AsSpan(0, maxLength), "...");
}
