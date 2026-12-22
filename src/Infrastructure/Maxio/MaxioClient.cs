using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// HTTP client for the Maxio (Advanced Billing) REST API.
///
/// Authentication: HTTP Basic — the site API key as the username and any single
/// character ("x") as the password, per Maxio's API key documentation.
/// Base address: <see cref="MaxioOptions.BaseUrl"/> when configured, otherwise
/// https://{subdomain}.chargify.com.
/// </summary>
public class MaxioClient : IMaxioClient
{
    public const string HttpClientName = "maxio";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _httpClient;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(IHttpClientFactory httpClientFactory, ILogger<MaxioClient> logger)
    {
        // Creating the named client runs the factory configuration action, which validates
        // the Maxio options and applies the base address + Basic auth header.
        _httpClient = httpClientFactory.CreateClient(HttpClientName);
        _logger = logger;
    }

    public async Task<MaxioProductFamily?> FindProductFamilyByHandleAsync(string handle, CancellationToken cancellationToken = default)
    {
        var wrappers = await GetAsync<List<MaxioProductFamilyWrapper>>("product_families.json", notFoundIsNull: false, cancellationToken);
        return wrappers?.FirstOrDefault(w => string.Equals(w.ProductFamily.Handle, handle, StringComparison.OrdinalIgnoreCase))?.ProductFamily;
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(long productFamilyId, CancellationToken cancellationToken = default)
    {
        var wrappers = await GetAsync<List<MaxioProductWrapper>>($"product_families/{productFamilyId}/products.json", notFoundIsNull: false, cancellationToken);
        return wrappers?.Select(w => w.Product).ToList() ?? new List<MaxioProduct>();
    }

    public async Task<MaxioCustomer?> GetCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        // Maxio returns 404 when no customer matches the reference filter.
        var response = await GetAsync<MaxioCustomerResponse>($"customers.json?reference={Uri.EscapeDataString(reference)}", notFoundIsNull: true, cancellationToken);
        return response?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomerRequest request, CancellationToken cancellationToken = default)
    {
        var body = new { customer = request };
        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Post, "customers.json", body, cancellationToken);
        return response!.Customer;
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        // NOTE: verified behavior — Maxio ignores the reference filter when it matches
        // nothing and returns all subscriptions, so the result set is filtered client-side.
        var wrappers = await GetAsync<List<MaxioSubscriptionWrapper>>($"subscriptions.json?reference={Uri.EscapeDataString(reference)}", notFoundIsNull: false, cancellationToken);
        return wrappers?.FirstOrDefault(w => string.Equals(w.Subscription.Reference, reference, StringComparison.Ordinal))?.Subscription;
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var wrappers = await GetAsync<List<MaxioSubscriptionWrapper>>($"customers/{customerId}/subscriptions.json", notFoundIsNull: false, cancellationToken);
        return wrappers?.Select(w => w.Subscription).ToList() ?? new List<MaxioSubscription>();
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscriptionRequest request, CancellationToken cancellationToken = default)
    {
        var body = new { subscription = request };
        var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Post, "subscriptions.json", body, cancellationToken);
        return response!.Subscription;
    }

    private async Task<T?> GetAsync<T>(string path, bool notFoundIsNull, CancellationToken cancellationToken)
    {
        _logger.LogDebug("Maxio GET {Path}", path);
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        return await SendCoreAsync<T>(request, path, notFoundIsNull, cancellationToken);
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object body, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(body, body.GetType(), JsonOptions);
        _logger.LogDebug("Maxio {Method} {Path}: {Body}", method.Method, path, json);
        using var request = new HttpRequestMessage(method, path)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        return await SendCoreAsync<T>(request, path, notFoundIsNull: false, cancellationToken);
    }

    private async Task<T?> SendCoreAsync<T>(HttpRequestMessage request, string path, bool notFoundIsNull, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new MaxioApiException(0, path, new[] { $"network error calling Maxio: {ex.Message}" });
        }

        using (response)
        {
            var content = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                if (notFoundIsNull && response.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    return default;
                }

                throw new MaxioApiException((int)response.StatusCode, path, ExtractErrors(content));
            }

            if (string.IsNullOrWhiteSpace(content))
            {
                return default;
            }

            return JsonSerializer.Deserialize<T>(content, JsonOptions);
        }
    }

    private static IReadOnlyList<string> ExtractErrors(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = JsonDocument.Parse(content);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("errors", out var errors) &&
                errors.ValueKind == JsonValueKind.Array)
            {
                var messages = new List<string>();
                foreach (var error in errors.EnumerateArray())
                {
                    messages.Add(error.ValueKind == JsonValueKind.String
                        ? error.GetString()!
                        : error.ToString());
                }

                return messages;
            }
        }
        catch (JsonException)
        {
            // fall through to raw content below
        }

        return new List<string> { content };
    }
}

/// <summary>
/// Configures the named Maxio HttpClient (base address + Basic auth) and the client services.
/// </summary>
public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services)
    {
        services.AddHttpClient(MaxioClient.HttpClientName, (serviceProvider, client) =>
        {
            var options = serviceProvider.GetRequiredService<IOptions<MaxioOptions>>().Value;
            options.Validate(); // fails fast at first use, not at startup

            client.BaseAddress = options.ResolveBaseUri();
            // Maxio API keys authenticate via HTTP Basic: key as username, any single character as password.
            var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{options.ApiKey}:x"));
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            client.Timeout = TimeSpan.FromSeconds(30);
        });

        services.AddTransient<IMaxioClient, MaxioClient>();

        return services;
    }
}