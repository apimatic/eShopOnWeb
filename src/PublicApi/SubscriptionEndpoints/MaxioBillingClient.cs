using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MaxioBillingClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _httpClient;
    private readonly string _productFamilyHandle;
    private readonly ILogger<MaxioBillingClient> _logger;

    public MaxioBillingClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioBillingClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
        var settings = options.Value;
        var configuredBaseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl)
            ? $"https://{settings.Subdomain}.chargify.com/"
            : settings.BaseUrl;
        var normalizedBaseUrl = configuredBaseUrl!.EndsWith("/", StringComparison.Ordinal)
            ? configuredBaseUrl
            : configuredBaseUrl + "/";

        _httpClient.BaseAddress = new Uri(normalizedBaseUrl, UriKind.Absolute);
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:X"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        _productFamilyHandle = settings.ProductFamilyHandle;
    }

    internal async Task<IReadOnlyList<MaxioProduct>> GetProductsAsync(CancellationToken cancellationToken)
    {
        var products = new List<MaxioProduct>();
        var familyPath = Uri.EscapeDataString($"handle:{_productFamilyHandle}");
        for (var page = 1; ; page++)
        {
            var result = await SendAsync<List<MaxioProductEnvelope>>(
                HttpMethod.Get,
                $"product_families/{familyPath}/products.json?per_page=200&page={page}",
                null,
                cancellationToken);
            products.AddRange(result.Select(item => item.Product));
            if (result.Count < 200)
            {
                return products;
            }
        }
    }

    internal async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        var result = await SendAsync<MaxioSiteResponse>(HttpMethod.Get, "site.json", null, cancellationToken);
        return result.Site;
    }

    internal async Task<MaxioCustomer?> GetCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var result = await SendOptionalAsync<MaxioCustomerResponse>(HttpMethod.Get, path, null, cancellationToken);
        return result?.Customer;
    }

    internal async Task<MaxioCustomer> EnsureCustomerAsync(
        string reference,
        string email,
        string uniquenessToken,
        CancellationToken cancellationToken)
    {
        var existing = await GetCustomerByReferenceAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var body = new MaxioCreateCustomerRequest
        {
            Customer = new MaxioCreateCustomer
            {
                FirstName = "eShop",
                LastName = "Customer",
                Email = email,
                Reference = reference
            },
            UniquenessToken = uniquenessToken
        };

        try
        {
            var created = await SendAsync<MaxioCustomerResponse>(HttpMethod.Post, "customers.json", body, cancellationToken);
            return created.Customer;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.Conflict || ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            var customer = await GetCustomerByReferenceAsync(reference, cancellationToken);
            if (customer is null)
            {
                throw;
            }

            return customer;
        }
    }

    internal async Task<MaxioSubscription?> GetSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var result = await SendOptionalAsync<MaxioSubscriptionResponse>(HttpMethod.Get, path, null, cancellationToken);
        return result?.Subscription;
    }

    internal async Task<MaxioSubscription> CreateSubscriptionAsync(
        string productHandle,
        string customerReference,
        string subscriptionReference,
        string paymentCollectionMethod,
        string uniquenessToken,
        CancellationToken cancellationToken)
    {
        var body = new MaxioCreateSubscriptionRequest
        {
            Subscription = new MaxioCreateSubscription
            {
                ProductHandle = productHandle,
                CustomerReference = customerReference,
                Reference = subscriptionReference,
                PaymentCollectionMethod = paymentCollectionMethod
            },
            UniquenessToken = uniquenessToken
        };

        try
        {
            var created = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Post, "subscriptions.json", body, cancellationToken);
            return created.Subscription;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.Conflict || ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            var subscription = await GetSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
            if (subscription is null)
            {
                throw;
            }

            return subscription;
        }
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: JsonOptions);
        }

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var validationSummary = response.StatusCode == HttpStatusCode.UnprocessableEntity
                ? await ReadValidationSummaryAsync(response, cancellationToken)
                : null;
            _logger.LogWarning("Maxio Billing API request {Method} {Path} returned status {StatusCode}.",
                method, request.RequestUri?.AbsolutePath, (int)response.StatusCode);
            if (!string.IsNullOrWhiteSpace(validationSummary))
            {
                _logger.LogWarning("Maxio Billing API validation summary: {ValidationSummary}.", validationSummary);
            }
            throw new MaxioApiException(response.StatusCode);
        }

        return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
            ?? throw new InvalidOperationException("Maxio returned an empty response.");
    }

    private async Task<T?> SendOptionalAsync<T>(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: JsonOptions);
        }

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return default;
        }

        if (!response.IsSuccessStatusCode)
        {
            var validationSummary = response.StatusCode == HttpStatusCode.UnprocessableEntity
                ? await ReadValidationSummaryAsync(response, cancellationToken)
                : null;
            _logger.LogWarning("Maxio Billing API request {Method} {Path} returned status {StatusCode}.",
                method, request.RequestUri?.AbsolutePath, (int)response.StatusCode);
            if (!string.IsNullOrWhiteSpace(validationSummary))
            {
                _logger.LogWarning("Maxio Billing API validation summary: {ValidationSummary}.", validationSummary);
            }
            throw new MaxioApiException(response.StatusCode);
        }

        return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
            ?? throw new InvalidOperationException("Maxio returned an empty response.");
    }

    private static async Task<string?> ReadValidationSummaryAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
        try
        {
            using var document = JsonDocument.Parse(responseBody);
            if (!document.RootElement.TryGetProperty("errors", out var errors))
            {
                return null;
            }

            var messages = new List<string>();
            if (errors.ValueKind == JsonValueKind.Array)
            {
                messages.AddRange(errors.EnumerateArray()
                    .Where(error => error.ValueKind == JsonValueKind.String)
                    .Select(error => error.GetString()!));
            }
            else if (errors.ValueKind == JsonValueKind.Object)
            {
                foreach (var field in errors.EnumerateObject())
                {
                    var value = field.Value.ValueKind == JsonValueKind.Array
                        ? string.Join(", ", field.Value.EnumerateArray().Select(item => item.ToString()))
                        : field.Value.ToString();
                    messages.Add($"{field.Name}: {value}");
                }
            }

            var summary = string.Join("; ", messages);
            summary = Regex.Replace(summary, @"[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}", "[redacted-email]", RegexOptions.IgnoreCase);
            summary = Regex.Replace(summary, @"eshop-(?:customer|subscription)-[a-f0-9]+", "[redacted-reference]", RegexOptions.IgnoreCase);
            return summary.Length > 500 ? summary[..500] : summary;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
