using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Small HTTP adapter over Maxio Advanced Billing's documented JSON API.
/// </summary>
internal sealed class MaxioBillingClient : IMaxioBillingClient
{
    private const int MaxioPageSize = 200;
    private readonly HttpClient _httpClient;
    private readonly Uri _baseUri;
    private readonly MaxioOptions _options;

    public MaxioBillingClient(HttpClient httpClient, IOptions<MaxioOptions> options, IConfiguration configuration)
    {
        _httpClient = httpClient;
        _options = options.Value;

        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw new InvalidOperationException("Configuration value Maxio:ApiKey is required.");
        }

        if (string.IsNullOrWhiteSpace(_options.Subdomain))
        {
            throw new InvalidOperationException("Configuration value Maxio:Subdomain is required.");
        }

        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new InvalidOperationException("Configuration value Maxio:ProductFamilyHandle is required.");
        }

        var baseUrl = string.IsNullOrWhiteSpace(_options.BaseUrl)
            ? GetDefaultBaseUrl(configuration["MAXIO_ENVIRONMENT"], _options.Subdomain)
            : _options.BaseUrl;

        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var parsedBaseUri) || parsedBaseUri.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(parsedBaseUri.UserInfo) || !string.IsNullOrEmpty(parsedBaseUri.Query) ||
            !string.IsNullOrEmpty(parsedBaseUri.Fragment))
        {
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTPS API base URL without credentials, query, or fragment.");
        }

        _baseUri = parsedBaseUri;

        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:x"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task<IReadOnlyList<SubscriptionPlanResponse>> ListSubscriptionPlansAsync(CancellationToken cancellationToken)
    {
        var familyId = await FindProductFamilyIdAsync(_options.ProductFamilyHandle, cancellationToken);
        using var siteDocument = await GetJsonAsync("site.json", "read site", cancellationToken);
        var site = GetObject(siteDocument.RootElement, "site");
        var currency = GetString(site, "currency") ?? throw new InvalidOperationException("Maxio site response did not contain a currency.");

        var products = await GetArrayPagesAsync(
            $"product_families/{familyId.ToString(CultureInfo.InvariantCulture)}/products.json?include_archived=false",
            "list products for product family",
            cancellationToken);

        return products
            .Select(item => GetObject(item, "product"))
            .Where(product => GetString(product, "archived_at") is null && !string.IsNullOrWhiteSpace(GetString(product, "handle")))
            .Select(product => new SubscriptionPlanResponse(
                GetString(product, "handle")!,
                GetString(product, "name") ?? GetString(product, "handle")!,
                GetString(product, "description"),
                GetInt64(product, "price_in_cents"),
                currency,
                GetInt32(product, "interval"),
                GetString(product, "interval_unit"),
                GetBoolean(product, "require_credit_card") ?? false))
            .OrderBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task<MaxioCustomer> GetOrCreateCustomerAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var reference = user.Id;
        var existing = await FindCustomerByReferenceAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var email = user.Email;
        if (string.IsNullOrWhiteSpace(email))
        {
            throw new InvalidOperationException("The authenticated eShopOnWeb user does not have an email address.");
        }

        var firstName = email.Split('@', 2)[0];
        using var request = new HttpRequestMessage(HttpMethod.Post, BuildUri("customers.json"))
        {
            Content = JsonContent.Create(new
            {
                customer = new
                {
                    first_name = firstName,
                    last_name = "Customer",
                    email,
                    reference
                }
            })
        };

        try
        {
            using var document = await SendJsonAsync(request, "create customer", cancellationToken);
            return ParseCustomer(document.RootElement);
        }
        catch (MaxioApiException exception) when ((int)exception.StatusCode >= 400 && (int)exception.StatusCode < 500)
        {
            // Maxio guarantees that a customer reference is unique. If another request created it
            // between our lookup and POST, retrieve that customer instead of creating another.
            existing = await FindCustomerByReferenceAsync(reference, cancellationToken);
            if (existing is not null)
            {
                return existing;
            }

            throw;
        }
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var uri = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        using var document = await GetOptionalJsonAsync(uri, "lookup customer by reference", cancellationToken);
        return document is null ? null : ParseCustomer(document.RootElement);
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var uri = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        using var document = await GetOptionalJsonAsync(uri, "lookup subscription by reference", cancellationToken);
        return document is null ? null : ParseSubscription(document.RootElement);
    }

    public async Task<MaxioSubscription?> GetSubscriptionAsync(int subscriptionId, CancellationToken cancellationToken)
    {
        using var document = await GetOptionalJsonAsync(
            $"subscriptions/{subscriptionId.ToString(CultureInfo.InvariantCulture)}.json",
            "read subscription",
            cancellationToken);
        return document is null ? null : ParseSubscription(document.RootElement);
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        int customerId,
        string productHandle,
        string reference,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, BuildUri("subscriptions.json"))
        {
            Content = JsonContent.Create(new
            {
                subscription = new
                {
                    product_handle = productHandle,
                    customer_id = customerId,
                    payment_collection_method = "remittance",
                    reference
                }
            })
        };

        using var document = await SendJsonAsync(request, "create subscription", cancellationToken);
        return ParseSubscription(document.RootElement);
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(
        int customerId,
        CancellationToken cancellationToken)
    {
        using var document = await GetJsonAsync(
            $"customers/{customerId.ToString(CultureInfo.InvariantCulture)}/subscriptions.json",
            "list customer subscriptions",
            cancellationToken);

        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("Maxio returned an invalid customer subscriptions response.");
        }

        return document.RootElement.EnumerateArray().Select(ParseSubscription).ToArray();
    }

    private async Task<int> FindProductFamilyIdAsync(string handle, CancellationToken cancellationToken)
    {
        var families = await GetArrayPagesAsync("product_families.json", "list product families", cancellationToken);
        foreach (var item in families)
        {
            var family = GetObject(item, "product_family");
            if (string.Equals(GetString(family, "handle"), handle, StringComparison.Ordinal))
            {
                return GetInt32(family, "id") ?? throw new InvalidOperationException("Maxio product family did not contain an id.");
            }
        }

        throw new MaxioCatalogConfigurationException("Maxio:ProductFamilyHandle did not match a product family on this site.");
    }

    private async Task<IReadOnlyList<JsonElement>> GetArrayPagesAsync(
        string path,
        string operation,
        CancellationToken cancellationToken)
    {
        var results = new List<JsonElement>();
        for (var page = 1; page <= 100; page++)
        {
            var separator = path.Contains('?') ? '&' : '?';
            using var document = await GetJsonAsync(
                $"{path}{separator}page={page.ToString(CultureInfo.InvariantCulture)}&per_page={MaxioPageSize.ToString(CultureInfo.InvariantCulture)}",
                operation,
                cancellationToken);

            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException($"Maxio returned an invalid response while attempting to {operation}.");
            }

            var items = document.RootElement.EnumerateArray().Select(item => item.Clone()).ToArray();
            results.AddRange(items);
            if (items.Length < MaxioPageSize)
            {
                return results;
            }
        }

        throw new InvalidOperationException($"Maxio returned more than {MaxioPageSize * 100} items while attempting to {operation}.");
    }

    private async Task<JsonDocument> GetJsonAsync(string path, string operation, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, BuildUri(path));
        return await SendJsonAsync(request, operation, cancellationToken);
    }

    private async Task<JsonDocument?> GetOptionalJsonAsync(string path, string operation, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, BuildUri(path));
        try
        {
            return await SendJsonAsync(request, operation, cancellationToken);
        }
        catch (MaxioApiException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<JsonDocument> SendJsonAsync(
        HttpRequestMessage request,
        string operation,
        CancellationToken cancellationToken)
    {
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new MaxioApiException(operation, response.StatusCode);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
    }

    private Uri BuildUri(string relativePath)
    {
        var baseAddress = _baseUri.AbsoluteUri.EndsWith("/", StringComparison.Ordinal)
            ? _baseUri.AbsoluteUri
            : _baseUri.AbsoluteUri + "/";
        return new Uri(new Uri(baseAddress, UriKind.Absolute), relativePath);
    }

    private static string GetDefaultBaseUrl(string? environment, string subdomain)
    {
        return environment?.Trim().ToUpperInvariant() switch
        {
            "US" => $"https://{subdomain}.chargify.com/",
            "EU" => $"https://{subdomain}.ebilling.maxio.com/",
            _ => throw new InvalidOperationException("MAXIO_ENVIRONMENT must be US or EU when Maxio:BaseUrl is not set.")
        };
    }

    private static MaxioCustomer ParseCustomer(JsonElement document)
    {
        var customer = GetObject(document, "customer");
        return new MaxioCustomer(
            GetInt32(customer, "id") ?? throw new InvalidOperationException("Maxio customer response did not contain an id."),
            GetString(customer, "reference") ?? throw new InvalidOperationException("Maxio customer response did not contain a reference."));
    }

    private static MaxioSubscription ParseSubscription(JsonElement document)
    {
        var subscription = GetObject(document, "subscription");
        var product = GetOptionalObject(subscription, "product");
        return new MaxioSubscription(
            GetInt32(subscription, "id") ?? throw new InvalidOperationException("Maxio subscription response did not contain an id."),
            product is null ? null : GetString(product.Value, "handle"),
            product is null ? null : GetString(product.Value, "name"),
            GetInt64(subscription, "product_price_in_cents"),
            GetString(subscription, "currency"),
            GetString(subscription, "state") ?? "unknown",
            GetDateTimeOffset(subscription, "next_assessment_at"),
            GetDateTimeOffset(subscription, "current_period_ends_at"),
            GetString(subscription, "reference"));
    }

    private static JsonElement GetObject(JsonElement value, string propertyName)
    {
        var wrapped = GetOptionalProperty(value, propertyName);
        return wrapped is { ValueKind: JsonValueKind.Object } ? wrapped.Value : value;
    }

    private static JsonElement? GetOptionalObject(JsonElement value, string propertyName)
    {
        var property = GetOptionalProperty(value, propertyName);
        return property is { ValueKind: JsonValueKind.Object } ? property : null;
    }

    private static JsonElement? GetOptionalProperty(JsonElement value, string propertyName)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var property in value.EnumerateObject())
        {
            if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                return property.Value;
            }
        }

        return null;
    }

    private static string? GetString(JsonElement value, string propertyName)
    {
        var property = GetOptionalProperty(value, propertyName);
        return property is { ValueKind: JsonValueKind.String } ? property.Value.GetString() : null;
    }

    private static int? GetInt32(JsonElement value, string propertyName)
    {
        var property = GetOptionalProperty(value, propertyName);
        return property is { ValueKind: JsonValueKind.Number } && property.Value.TryGetInt32(out var result) ? result : null;
    }

    private static long? GetInt64(JsonElement value, string propertyName)
    {
        var property = GetOptionalProperty(value, propertyName);
        return property is { ValueKind: JsonValueKind.Number } && property.Value.TryGetInt64(out var result) ? result : null;
    }

    private static bool? GetBoolean(JsonElement value, string propertyName)
    {
        var property = GetOptionalProperty(value, propertyName);
        return property is { ValueKind: JsonValueKind.True or JsonValueKind.False } ? property.Value.GetBoolean() : null;
    }

    private static DateTimeOffset? GetDateTimeOffset(JsonElement value, string propertyName)
    {
        var dateText = GetString(value, propertyName);
        return DateTimeOffset.TryParse(dateText, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : null;
    }
}

public sealed class MaxioCatalogConfigurationException : Exception
{
    public MaxioCatalogConfigurationException(string message) : base(message)
    {
    }
}
