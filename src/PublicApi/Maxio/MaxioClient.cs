using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.PublicApi.Maxio.Models;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Thin typed client over the Maxio Advanced Billing REST API.
/// All paths and payload shapes here were verified against Maxio's official
/// developer portal and its published SDK, then exercised against the sandbox.
/// </summary>
public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;

    public MaxioClient(HttpClient httpClient, IOptions<MaxioOptions> options)
    {
        _options = options.Value;
        Validate(_options);

        _httpClient = httpClient;
        var baseUrl = _options.GetApiBaseUrl();
        // Preserve any path prefix in a configured BaseUrl: HttpClient drops the last
        // segment of a base address that has no trailing slash.
        if (!baseUrl.EndsWith('/') && Uri.TryCreate(baseUrl, UriKind.Absolute, out var parsed) &&
            !string.IsNullOrEmpty(parsed.AbsolutePath) && parsed.AbsolutePath != "/")
        {
            baseUrl += "/";
        }

        _httpClient.BaseAddress = new Uri(baseUrl, UriKind.Absolute);
        _httpClient.Timeout = TimeSpan.FromSeconds(30);

        // Advanced Billing uses HTTP Basic auth: API key as the user, "x" as the password.
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.ApiKey}:x"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken ct = default)
    {
        // Handles are stable; numeric ids are not. "handle:" addressing is documented by Maxio.
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle);
        var response = await SendAsync(HttpMethod.Get,
            $"product_families/handle:{family}/products.json?per_page=200", ct: ct);
        var envelopes = await DeserializeAsync<List<MaxioProductEnvelope>>(response, ct);
        return envelopes.Select(e => e.Product).ToList();
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken ct = default)
    {
        HttpResponseMessage response;
        try
        {
            response = await SendAsync(HttpMethod.Get,
                $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", ct: ct);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        var envelope = await DeserializeAsync<MaxioCustomerEnvelope>(response, ct);
        return envelope.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(string reference, string firstName,
        string lastName, string email, CancellationToken ct = default)
    {
        var body = new
        {
            customer = new
            {
                first_name = firstName,
                last_name = lastName,
                email,
                reference
            }
        };
        var response = await SendAsync(HttpMethod.Post, "customers.json", body, ct);
        var envelope = await DeserializeAsync<MaxioCustomerEnvelope>(response, ct);
        return envelope.Customer;
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken ct = default)
    {
        HttpResponseMessage response;
        try
        {
            response = await SendAsync(HttpMethod.Get,
                $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", ct: ct);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        var envelope = await DeserializeAsync<MaxioSubscriptionEnvelope>(response, ct);
        return envelope.Subscription;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(long customerId, string productHandle,
        string reference, CancellationToken ct = default)
    {
        // These plans do not require a payment profile. "remittance" (invoice billing)
        // enrolls the subscriber without card capture or 3-D Secure, which is what
        // Maxio documents for a no-payment-method signup.
        var body = new
        {
            subscription = new
            {
                customer_id = customerId,
                product_handle = productHandle,
                reference,
                payment_collection_method = "remittance"
            }
        };
        var response = await SendAsync(HttpMethod.Post, "subscriptions.json", body, ct);
        var envelope = await DeserializeAsync<MaxioSubscriptionEnvelope>(response, ct);
        return envelope.Subscription;
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListSubscriptionsByCustomerAsync(
        long customerId, CancellationToken ct = default)
    {
        var response = await SendAsync(HttpMethod.Get,
            $"subscriptions.json?customer_id={customerId}&per_page=200", ct: ct);
        var envelopes = await DeserializeAsync<List<MaxioSubscriptionEnvelope>>(response, ct);
        return envelopes.Select(e => e.Subscription).ToList();
    }

    public async Task<MaxioSubscription> ReadSubscriptionAsync(long subscriptionId, CancellationToken ct = default)
    {
        var response = await SendAsync(HttpMethod.Get, $"subscriptions/{subscriptionId}.json", ct: ct);
        var envelope = await DeserializeAsync<MaxioSubscriptionEnvelope>(response, ct);
        return envelope.Subscription;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null,
        CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8,
                "application/json");
        }

        var response = await _httpClient.SendAsync(request, ct);
        await ThrowOnErrorAsync(response, ct);
        return response;
    }

    private static async Task ThrowOnErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var raw = await response.Content.ReadAsStringAsync(ct);
        var errors = ParseErrors(raw);
        var status = response.StatusCode;
        response.Dispose();
        throw new MaxioApiException(status, errors, raw);
    }

    private static IReadOnlyList<string> ParseErrors(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = JsonDocument.Parse(raw);
            if (document.RootElement.TryGetProperty("errors", out var errors) &&
                errors.ValueKind == JsonValueKind.Array)
            {
                return errors.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.String)
                    .Select(e => e.GetString() ?? string.Empty)
                    .ToList();
            }

            if (document.RootElement.TryGetProperty("error", out var error) &&
                error.ValueKind == JsonValueKind.String)
            {
                return new[] { error.GetString() ?? string.Empty };
            }
        }
        catch (JsonException)
        {
            // Keep the raw body available on the exception for diagnosis.
        }

        return new[] { raw };
    }

    private static async Task<T> DeserializeAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        var raw = await response.Content.ReadAsStringAsync(ct);
        return JsonSerializer.Deserialize<T>(raw, JsonOptions)
            ?? throw new InvalidOperationException("Maxio returned an empty or unexpected response body.");
    }

    private static void Validate(MaxioOptions options)
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            missing.Add("Maxio:ApiKey");
        }

        if (string.IsNullOrWhiteSpace(options.BaseUrl) && string.IsNullOrWhiteSpace(options.Subdomain))
        {
            missing.Add("Maxio:Subdomain (or Maxio:BaseUrl)");
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            missing.Add("Maxio:ProductFamilyHandle");
        }

        if (missing.Count > 0)
        {
            throw new MaxioConfigurationException(missing);
        }

        if (!Uri.TryCreate(options.GetApiBaseUrl(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new MaxioConfigurationException(new[] { "Maxio:BaseUrl or Maxio:Subdomain must resolve to an absolute HTTP(S) URL" });
        }
    }
}
