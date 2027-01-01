using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Hosting;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioBillingApiClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _httpClient;
    private readonly MaxioBillingOptions _options;
    private readonly IHostEnvironment _environment;

    public MaxioBillingApiClient(
        HttpClient httpClient,
        IOptions<MaxioBillingOptions> options,
        IHostEnvironment environment)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _environment = environment;
        ConfigureClient();
    }

    internal async Task<MaxioCatalog> GetCatalogAsync(CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle!);
        var productsTask = GetProductsForFamilyAsync(family, cancellationToken);
        var siteTask = GetAsync<MaxioSiteResponse>("site.json", cancellationToken);
        await Task.WhenAll(productsTask, siteTask);

        var products = await productsTask;
        var site = await siteTask;
        if (_environment.IsDevelopment() && !site.Site.Test)
        {
            throw new MaxioConfigurationException("Development and test runs must use a Maxio sandbox site.");
        }

        var paymentCollectionMethod = site.Site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
        return new MaxioCatalog(products, site.Site.Currency, paymentCollectionMethod);
    }

    internal async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await GetAsync<MaxioCustomerResponse>(
                $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
            return response.Customer;
        }
        catch (MaxioApiException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    internal async Task<MaxioCustomer> CreateCustomerAsync(
        string firstName,
        string lastName,
        string email,
        string reference,
        CancellationToken cancellationToken)
    {
        var request = new MaxioCustomerCreateRequest
        {
            Customer = new MaxioCustomerAttributes
            {
                FirstName = firstName,
                LastName = lastName,
                Email = email,
                Reference = reference
            }
        };

        var response = await PostAsync<MaxioCustomerResponse>("customers.json", request, cancellationToken);
        return response.Customer;
    }

    internal async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await GetAsync<MaxioSubscriptionResponse>(
                $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
            return response.Subscription;
        }
        catch (MaxioApiException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    internal async Task<MaxioSubscription> CreateSubscriptionAsync(
        string productHandle,
        int customerId,
        string reference,
        string uniquenessToken,
        string paymentCollectionMethod,
        CancellationToken cancellationToken)
    {
        var request = new MaxioSubscriptionCreateRequest
        {
            Subscription = new MaxioSubscriptionAttributes
            {
                ProductHandle = productHandle,
                CustomerId = customerId,
                Reference = reference,
                PaymentCollectionMethod = paymentCollectionMethod
            },
            UniquenessToken = uniquenessToken
        };

        var response = await PostAsync<MaxioSubscriptionResponse>("subscriptions.json", request, cancellationToken);
        return response.Subscription;
    }

    internal async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(
        int customerId,
        CancellationToken cancellationToken)
    {
        var response = await GetAsync<List<MaxioSubscriptionItem>>(
            $"customers/{customerId}/subscriptions.json", cancellationToken);
        return response.Select(item => item.Subscription).ToArray();
    }

    private async Task<IReadOnlyList<MaxioProduct>> GetProductsForFamilyAsync(
        string escapedFamilyHandle,
        CancellationToken cancellationToken)
    {
        const int pageSize = 200;
        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var response = await GetAsync<List<MaxioProductItem>>(
                $"product_families/handle:{escapedFamilyHandle}/products.json?per_page={pageSize}&page={page}&include_archived=true",
                cancellationToken);
            products.AddRange(response.Select(item => item.Product));
            if (response.Count < pageSize)
            {
                return products;
            }
        }
    }

    private void ConfigureClient()
    {
        EnsureConfigured();
        var baseUrl = string.IsNullOrWhiteSpace(_options.BaseUrl)
            ? $"https://{_options.Subdomain}.chargify.com/"
            : _options.BaseUrl;

        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseAddress) ||
            baseAddress.Scheme != Uri.UriSchemeHttps)
        {
            throw new MaxioConfigurationException("Maxio:BaseUrl must be an absolute HTTPS URL.");
        }

        _httpClient.BaseAddress = baseAddress;
        _httpClient.Timeout = TimeSpan.FromSeconds(30);
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.ApiKey}:x"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    }

    private void EnsureConfigured()
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey) ||
            string.IsNullOrWhiteSpace(_options.Subdomain) ||
            string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new MaxioConfigurationException(
                "Configure Maxio:ApiKey, Maxio:Subdomain, and Maxio:ProductFamilyHandle.");
        }
    }

    private async Task<T> GetAsync<T>(string relativeUrl, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync(relativeUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        return await ReadResponseAsync<T>(response, cancellationToken);
    }

    private async Task<T> PostAsync<T>(string relativeUrl, object request, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.PostAsJsonAsync(relativeUrl, request, JsonOptions, cancellationToken);
        return await ReadResponseAsync<T>(response, cancellationToken);
    }

    private static async Task<T> ReadResponseAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            var errorDetails = await ReadErrorDetailsAsync(response, cancellationToken);
            throw new MaxioApiException(response.StatusCode, errorDetails);
        }

        var result = await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken);
        return result ?? throw new JsonException("Maxio returned an empty JSON response.");
    }

    private static async Task<string?> ReadErrorDetailsAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (!document.RootElement.TryGetProperty("errors", out var errors))
            {
                return null;
            }

            IEnumerable<string> messages = errors.ValueKind switch
            {
                JsonValueKind.Array => errors.EnumerateArray()
                    .Where(value => value.ValueKind == JsonValueKind.String)
                    .Select(value => value.GetString()!),
                JsonValueKind.Object => errors.EnumerateObject()
                    .SelectMany(property => property.Value.ValueKind == JsonValueKind.Array
                        ? property.Value.EnumerateArray()
                            .Where(value => value.ValueKind == JsonValueKind.String)
                            .Select(value => $"{property.Name}: {value.GetString()}")
                        : new[] { $"{property.Name}: {property.Value}" }),
                JsonValueKind.String => new[] { errors.GetString()! },
                _ => Array.Empty<string>()
            };

            var detail = string.Join("; ", messages);
            return detail.Length <= 1000 ? detail : detail[..1000];
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
