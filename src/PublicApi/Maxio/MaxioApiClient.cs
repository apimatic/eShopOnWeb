using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Thin typed client over the Maxio Advanced Billing HTTP API.
/// All calls use HTTP Basic authentication with the API key as the username.
/// </summary>
internal sealed class MaxioApiClient
{
    private const int PageSize = 200;
    private const int MaxPages = 100;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioSettings _settings;
    private readonly string _baseUrl;

    public MaxioApiClient(HttpClient httpClient, IOptions<MaxioSettings> settings)
    {
        _settings = settings.Value;
        _settings.Validate();
        _httpClient = httpClient;
        _baseUrl = _settings.ResolveBaseUrl().TrimEnd('/');

        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_settings.ApiKey}:x"));
        _httpClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", credentials);
        _httpClient.DefaultRequestHeaders.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task<MaxioProductFamily?> GetProductFamilyByHandleAsync(string handle, CancellationToken ct)
    {
        var envelope = await SendAsync<MaxioProductFamilyEnvelope>(
            HttpMethod.Get,
            $"product_families/lookup.json?handle={Uri.EscapeDataString(handle)}",
            body: null,
            ct,
            notFoundReturnsDefault: true);

        return envelope?.ProductFamily;
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsByFamilyAsync(int productFamilyId, CancellationToken ct)
    {
        var envelopes = await ListPagedAsync<MaxioProductEnvelope>(
            $"products.json?product_family_id={productFamilyId.ToString(CultureInfo.InvariantCulture)}",
            ct);

        return envelopes.Where(e => e.Product is not null).Select(e => e.Product!).ToList();
    }

    public async Task<MaxioCustomer?> LookupCustomerByReferenceAsync(string reference, CancellationToken ct)
    {
        var envelope = await SendAsync<MaxioCustomerEnvelope>(
            HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            body: null,
            ct,
            notFoundReturnsDefault: true);

        return envelope?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(CreateMaxioCustomerRequest request, CancellationToken ct)
    {
        var envelope = await SendRequiredAsync<MaxioCustomerEnvelope>(HttpMethod.Post, "customers.json", request, ct).ConfigureAwait(false);
        return envelope.Customer ?? throw new MaxioApiException(
            HttpStatusCode.InternalServerError,
            new[] { "Maxio did not return the created customer." });
    }

    public async Task<MaxioSubscription?> LookupSubscriptionByReferenceAsync(string reference, CancellationToken ct)
    {
        var envelope = await SendAsync<MaxioSubscriptionEnvelope>(
            HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}",
            body: null,
            ct,
            notFoundReturnsDefault: true);

        return envelope?.Subscription;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(CreateMaxioSubscriptionRequest request, CancellationToken ct)
    {
        var envelope = await SendRequiredAsync<MaxioSubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json", request, ct).ConfigureAwait(false);
        return envelope.Subscription ?? throw new MaxioApiException(
            HttpStatusCode.InternalServerError,
            new[] { "Maxio did not return the created subscription." });
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListSubscriptionsByCustomerAsync(int customerId, CancellationToken ct)
    {
        var envelopes = await ListPagedAsync<MaxioSubscriptionEnvelope>(
            $"subscriptions.json?customer_id={customerId.ToString(CultureInfo.InvariantCulture)}",
            ct);

        return envelopes.Where(e => e.Subscription is not null).Select(e => e.Subscription!).ToList();
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken ct, bool notFoundReturnsDefault = false)
    {
        using var request = new HttpRequestMessage(method, new Uri($"{_baseUrl}/{path}", UriKind.Absolute));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: JsonOptions);
        }

        using var response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);

        if (notFoundReturnsDefault && response.StatusCode == HttpStatusCode.NotFound)
        {
            return default;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw await CreateExceptionAsync(response, ct).ConfigureAwait(false);
        }

        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json))
        {
            return default;
        }

        return JsonSerializer.Deserialize<T>(json, JsonOptions);
    }

    private async Task<T> SendRequiredAsync<T>(HttpMethod method, string path, object body, CancellationToken ct)
    {
        var result = await SendAsync<T>(method, path, body, ct).ConfigureAwait(false);
        return result ?? throw new MaxioApiException(HttpStatusCode.InternalServerError, new[] { "Maxio returned an empty response." });
    }

    private async Task<List<T>> ListPagedAsync<T>(string path, CancellationToken ct)
    {
        var all = new List<T>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var separator = path.Contains('?') ? '&' : '?';
            var batch = await SendAsync<List<T>>(
                HttpMethod.Get,
                $"{path}{separator}page={page.ToString(CultureInfo.InvariantCulture)}&per_page={PageSize.ToString(CultureInfo.InvariantCulture)}",
                body: null,
                ct).ConfigureAwait(false) ?? new List<T>();

            all.AddRange(batch);
            if (batch.Count < PageSize)
            {
                break;
            }
        }

        return all;
    }

    private static async Task<MaxioApiException> CreateExceptionAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        IReadOnlyList<string> errors = Array.Empty<string>();

        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                var envelope = JsonSerializer.Deserialize<MaxioErrorEnvelope>(json, JsonOptions);
                if (envelope?.Errors is { Count: > 0 })
                {
                    errors = envelope.Errors;
                }
            }
            catch (JsonException)
            {
                // Fall back to the status code below when Maxio returns a non-JSON error.
            }
        }

        if (errors.Count == 0)
        {
            errors = new[] { $"Maxio request failed with status {(int)response.StatusCode} ({response.ReasonPhrase})." };
        }

        return new MaxioApiException(response.StatusCode, errors);
    }
}
