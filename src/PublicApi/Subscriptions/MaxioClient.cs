using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioClient
{
    private const int ProductsPerPage = 200;
    private const int MaxProductPages = 1000;
    private readonly HttpClient _httpClient;
    private readonly Uri _baseUri;
    private readonly AuthenticationHeaderValue _authorization;
    private readonly string _familyHandle;

    public MaxioClient(HttpClient httpClient, IOptions<MaxioOptions> options)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        var settings = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        if (settings == null)
        {
            throw new ArgumentException("Maxio options are required.", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(settings.ApiKey) || settings.ApiKey.Contains(':') ||
            ContainsControlCharacters(settings.ApiKey))
        {
            throw new ArgumentException("A valid Maxio API key is required.", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
        {
            throw new ArgumentException("A Maxio product family handle is required.", nameof(options));
        }

        _familyHandle = settings.ProductFamilyHandle;
        _baseUri = GetBaseUri(settings);
        _authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(settings.ApiKey + ":x")));
    }

    public async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        var (response, status) = await SendAsync<MaxioSiteResponse>(HttpMethod.Get, "site.json", null, cancellationToken);
        return response.Site ?? throw InvalidResponse(status);
    }

    public async Task<IReadOnlyList<MaxioProduct>> GetProductsAsync(CancellationToken cancellationToken, bool includeArchived = false)
    {
        var products = new List<MaxioProduct>();
        var family = Uri.EscapeDataString(_familyHandle);
        // Request one page beyond the limit to distinguish an exact limit from truncation.
        for (var page = 1; ; page++)
        {
            var path = "product_families/handle:" + family + "/products.json?page=" +
                page.ToString(CultureInfo.InvariantCulture) + "&per_page=" + ProductsPerPage.ToString(CultureInfo.InvariantCulture) +
                (includeArchived ? "&include_archived=true" : "");
            var (items, status) = await SendAsync<MaxioProductResponse[]>(HttpMethod.Get, path, null, cancellationToken);
            if (items.Length == 0)
            {
                return products;
            }
            if (page > MaxProductPages)
            {
                throw new HttpRequestException("Maxio product pagination exceeded the supported limit.", null, status);
            }

            foreach (var item in items)
            {
                var product = item?.Product;
                if (product == null || product.Id <= 0 || string.IsNullOrWhiteSpace(product.Name))
                {
                    throw InvalidResponse(status);
                }
                products.Add(product);
            }
        }
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(string reference, string email, CancellationToken cancellationToken)
    {
        RequireValue(reference, nameof(reference));
        RequireValue(email, nameof(email));
        var body = new MaxioCreateCustomerRequest
        {
            Customer = new MaxioCreateCustomer { Reference = reference, Email = email }
        };
        var (response, status) = await SendAsync<MaxioCustomerResponse>(HttpMethod.Post, "customers.json", body, cancellationToken);
        if (response.Customer == null || response.Customer.Id <= 0)
        {
            throw InvalidResponse(status);
        }
        return response.Customer;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(long customerId, string productHandle, string reference, string paymentCollectionMethod, CancellationToken cancellationToken)
    {
        RequireId(customerId, nameof(customerId));
        RequireValue(productHandle, nameof(productHandle));
        RequireValue(reference, nameof(reference));
        if (paymentCollectionMethod != "automatic" && paymentCollectionMethod != "remittance" &&
            paymentCollectionMethod != "prepaid" && paymentCollectionMethod != "invoice")
        {
            throw new ArgumentException("A valid payment collection method is required.", nameof(paymentCollectionMethod));
        }
        var body = new MaxioCreateSubscriptionRequest
        {
            Subscription = new MaxioCreateSubscription
            {
                CustomerId = customerId,
                ProductHandle = productHandle,
                Reference = reference,
                PaymentCollectionMethod = paymentCollectionMethod
            }
        };
        var (response, status) = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Post, "subscriptions.json", body, cancellationToken);
        return ValidateSubscription(response.Subscription, status);
    }

    public async Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        RequireId(customerId, nameof(customerId));
        var path = "customers/" + customerId.ToString(CultureInfo.InvariantCulture) + "/subscriptions.json";
        var (items, status) = await SendAsync<MaxioSubscriptionResponse[]>(HttpMethod.Get, path, null, cancellationToken);
        var subscriptions = new List<MaxioSubscription>(items.Length);
        foreach (var item in items)
        {
            subscriptions.Add(ValidateSubscription(item?.Subscription, status));
        }
        return subscriptions;
    }

    public async Task<MaxioSubscription> GetSubscriptionAsync(long id, CancellationToken cancellationToken)
    {
        RequireId(id, nameof(id));
        var path = "subscriptions/" + id.ToString(CultureInfo.InvariantCulture) + ".json";
        var (response, status) = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Get, path, null, cancellationToken);
        return ValidateSubscription(response.Subscription, status);
    }

    private async Task<(T Value, HttpStatusCode Status)> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken cancellationToken) where T : class
    {
        using var request = new HttpRequestMessage(method, new Uri(_baseUri, path));
        request.Headers.Authorization = _authorization;
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body != null)
        {
            request.Content = JsonContent.Create(body);
        }

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (HttpRequestException exception)
        {
            // Do not propagate transport details, request URIs, or credentials.
            throw new HttpRequestException("The Maxio request failed.", null, exception.StatusCode);
        }

        using (response)
        {
            var status = response.StatusCode;
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException("Maxio returned an unsuccessful response.", null, status);
            }

            T? value;
            try
            {
                using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                value = await JsonSerializer.DeserializeAsync<T>(stream, cancellationToken: cancellationToken);
            }
            catch (Exception ex) when (ex is JsonException || ex is IOException || ex is HttpRequestException || ex is NotSupportedException)
            {
                throw InvalidResponse(status);
            }

            return (value ?? throw InvalidResponse(status), status);
        }
    }

    private static MaxioSubscription ValidateSubscription(MaxioSubscription? subscription, HttpStatusCode status)
    {
        if (subscription == null || subscription.Id <= 0)
        {
            throw InvalidResponse(status);
        }
        return subscription;
    }

    private static HttpRequestException InvalidResponse(HttpStatusCode status) =>
        new("Maxio returned an invalid response.", null, status);

    private static void RequireValue(string value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("A non-empty value is required.", name);
        }
    }

    private static void RequireId(long id, string name)
    {
        if (id <= 0)
        {
            throw new ArgumentOutOfRangeException(name, "A positive ID is required.");
        }
    }

    private static Uri GetBaseUri(MaxioOptions settings)
    {
        string baseUrl;
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            baseUrl = settings.BaseUrl;
        }
        else
        {
            var site = settings.Subdomain;
            if (string.IsNullOrEmpty(site) || site.Length > 63 || site[0] == '-' || site[site.Length - 1] == '-')
            {
                throw new ArgumentException("A valid Maxio site is required.", nameof(settings));
            }
            foreach (var character in site)
            {
                if (!((character >= 'a' && character <= 'z') || (character >= 'A' && character <= 'Z') ||
                      (character >= '0' && character <= '9') || character == '-'))
                {
                    throw new ArgumentException("A valid Maxio site is required.", nameof(settings));
                }
            }
            baseUrl = "https://" + site + ".chargify.com";
        }

        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new ArgumentException("A valid Maxio base URL is required.", nameof(settings));
        }
        return new Uri(baseUrl.EndsWith("/", StringComparison.Ordinal) ? baseUrl : baseUrl + "/", UriKind.Absolute);
    }

    private static bool ContainsControlCharacters(string value)
    {
        foreach (var character in value)
        {
            if (char.IsControl(character))
            {
                return true;
            }
        }
        return false;
    }
}
