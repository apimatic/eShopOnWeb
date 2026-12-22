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

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// <see cref="IMaxioBillingClient"/> implementation on top of <see cref="IHttpClientFactory"/>.
/// <para>
/// Authentication is HTTP Basic with the Maxio API key as the username and the literal
/// "X" as the password, per the Billing API authentication docs. The base address comes
/// from <see cref="MaxioOptions.ResolveBaseUri"/> (either the Maxio:BaseUrl override or
/// derived from the subdomain).
/// </para>
/// <para>
/// Note: the Billing API allows at most ~4 concurrent requests per subdomain and advises
/// handling 429 responses by slowing down. This client issues strictly sequential calls
/// and does not retry automatically; callers should surface 429s rather than hammering
/// the API. For exactly-once semantics on retried POSTs across instances, Maxio also
/// supports a top-level <c>uniqueness_token</c> on any POST/PUT (see the Billing API
/// "Duplicate Prevention" docs).
/// </para>
/// </summary>
public class MaxioBillingClient : IMaxioBillingClient
{
    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;

    private static readonly JsonSerializerOptions JsonSerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Converters = { new MaxioDateTimeOffsetConverter() }
    };

    public MaxioBillingClient(HttpClient httpClient, IOptions<MaxioOptions> options)
    {
        _httpClient = httpClient;
        _options = options.Value;

        // Resolve configuration eagerly so that a missing API key or base address surfaces
        // as a clear 503 (MaxioConfigurationException) on first use instead of a
        // confusing upstream 401 or an obscure Uri failure.
        var baseUri = _options.ResolveBaseUri();

        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw new MaxioConfigurationException("Maxio:ApiKey is not configured.");
        }

        if (!baseUri.AbsoluteUri.EndsWith("/", StringComparison.Ordinal))
        {
            baseUri = new Uri(baseUri.AbsoluteUri + "/");
        }

        _httpClient.BaseAddress = baseUri;
        _httpClient.Timeout = TimeSpan.FromSeconds(30);
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:X")));
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MaxioProduct>> ListProductFamilyPlansAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new MaxioConfigurationException("Maxio:ProductFamilyHandle is not configured.");
        }

        // The Billing API accepts either the numeric id or the handle prefixed with "handle:".
        var familyRef = Uri.EscapeDataString($"handle:{_options.ProductFamilyHandle}");

        using var response = await _httpClient.GetAsync(
            $"product_families/{familyRef}/products.json?per_page=200", cancellationToken);

        var body = await ReadSuccessBodyAsync(response, cancellationToken);

        var plans = new List<MaxioProduct>();
        using (var document = JsonDocument.Parse(body))
        {
            if (document.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var element in document.RootElement.EnumerateArray())
                {
                    var productElement = Unwrap(element, "product");
                    if (productElement is { ValueKind: JsonValueKind.Object })
                    {
                        var product = productElement.Deserialize<MaxioProduct>(JsonSerializerOptions);
                        if (product is not null)
                        {
                            plans.Add(product);
                        }
                    }
                }
            }
        }

        // Archived products are not offered for subscription.
        return plans.Where(plan => plan.ArchivedAt is null).ToList();
    }

    /// <inheritdoc />
    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            throw new ArgumentException("A customer reference is required.", nameof(reference));
        }

        using var response = await _httpClient.GetAsync(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        var body = await ReadSuccessBodyAsync(response, cancellationToken);

        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        using var document = JsonDocument.Parse(body);
        var customerElement = Unwrap(document.RootElement, "customer");

        return customerElement is { ValueKind: JsonValueKind.Object }
            ? customerElement.Deserialize<MaxioCustomer>(JsonSerializerOptions)
            : null;
    }

    /// <inheritdoc />
    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerDetails customer, CancellationToken cancellationToken = default)
    {
        using var content = new StringContent(
            JsonSerializer.Serialize(new
            {
                customer = new
                {
                    first_name = customer.FirstName,
                    last_name = customer.LastName,
                    email = customer.Email,
                    reference = customer.Reference
                }
            }, JsonSerializerOptions),
            Encoding.UTF8,
            "application/json");

        using var response = await _httpClient.PostAsync("customers.json", content, cancellationToken);
        var body = await ReadSuccessBodyAsync(response, cancellationToken);

        using var document = JsonDocument.Parse(body);
        var customerElement = Unwrap(document.RootElement, "customer");

        if (customerElement is not { ValueKind: JsonValueKind.Object })
        {
            throw new MaxioApiException((int)response.StatusCode,
                "The Maxio Billing API returned an unexpected response while creating a customer.");
        }

        return customerElement.Deserialize<MaxioCustomer>(JsonSerializerOptions)
            ?? throw new MaxioApiException((int)response.StatusCode,
                "The Maxio Billing API returned an unexpected customer payload while creating a customer.");
    }

    /// <inheritdoc />
    public async Task UpdateCustomerAsync(long customerId, MaxioCustomerDetails customer, CancellationToken cancellationToken = default)
    {
        using var content = new StringContent(
            JsonSerializer.Serialize(new
            {
                customer = new
                {
                    first_name = customer.FirstName,
                    last_name = customer.LastName,
                    email = customer.Email
                }
            }, JsonSerializerOptions),
            Encoding.UTF8,
            "application/json");

        using var response = await _httpClient.PutAsync($"customers/{customerId}.json", content, cancellationToken);
        await ReadSuccessBodyAsync(response, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync($"customers/{customerId}/subscriptions.json", cancellationToken);
        var body = await ReadSuccessBodyAsync(response, cancellationToken);

        var subscriptions = new List<MaxioSubscription>();
        using (var document = JsonDocument.Parse(body))
        {
            if (document.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var element in document.RootElement.EnumerateArray())
                {
                    var subscriptionElement = Unwrap(element, "subscription");
                    if (subscriptionElement is { ValueKind: JsonValueKind.Object })
                    {
                        var subscription = subscriptionElement.Deserialize<MaxioSubscription>(JsonSerializerOptions);
                        if (subscription is not null)
                        {
                            subscriptions.Add(subscription);
                        }
                    }
                }
            }
        }

        return subscriptions;
    }

    /// <inheritdoc />
    public async Task<MaxioSubscription> CreateSubscriptionAsync(string productHandle, long customerId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(productHandle))
        {
            throw new ArgumentException("A product (plan) handle is required.", nameof(productHandle));
        }

        // The subscribe flow does not capture a payment method, so the collection method
        // defaults to "remittance" (invoice-based): per the Billing API, paid-product
        // signups require a payment method unless collection is remittance/invoice-based.
        // Override with Maxio:PaymentCollectionMethod for sites using another architecture.
        var paymentCollectionMethod = _options.ResolvePaymentCollectionMethod();

        using var content = new StringContent(
            JsonSerializer.Serialize(new
            {
                subscription = new
                {
                    product_handle = productHandle,
                    customer_id = customerId,
                    payment_collection_method = paymentCollectionMethod
                }
            }, JsonSerializerOptions),
            Encoding.UTF8,
            "application/json");

        using var response = await _httpClient.PostAsync("subscriptions.json", content, cancellationToken);
        var body = await ReadSuccessBodyAsync(response, cancellationToken);

        using var document = JsonDocument.Parse(body);
        var subscriptionElement = Unwrap(document.RootElement, "subscription");

        if (subscriptionElement is not { ValueKind: JsonValueKind.Object })
        {
            throw new MaxioApiException((int)response.StatusCode,
                "The Maxio Billing API returned an unexpected response while creating a subscription.");
        }

        return subscriptionElement.Deserialize<MaxioSubscription>(JsonSerializerOptions)
            ?? throw new MaxioApiException((int)response.StatusCode,
                "The Maxio Billing API returned an unexpected subscription payload while creating a subscription.");
    }

    /// <summary>
    /// Unwraps a Billing API list/detail element: responses wrap entities in a single
    /// key ("product", "subscription", "customer"); be tolerant of bare entities too.
    /// </summary>
    private static JsonElement Unwrap(JsonElement element, string wrapperKey)
    {
        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(wrapperKey, out var nested) &&
            nested.ValueKind != JsonValueKind.Null)
        {
            return nested;
        }

        return element;
    }

    private static async Task<string> ReadSuccessBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (response.IsSuccessStatusCode)
        {
            return body;
        }

        throw BuildApiException(response, body);
    }

    private static MaxioApiException BuildApiException(HttpResponseMessage response, string body)
    {
        var errors = new List<string>();

        try
        {
            if (!string.IsNullOrWhiteSpace(body))
            {
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.ValueKind == JsonValueKind.Object &&
                    document.RootElement.TryGetProperty("errors", out var errorsElement))
                {
                    switch (errorsElement.ValueKind)
                    {
                        case JsonValueKind.Array:
                            errors.AddRange(errorsElement.EnumerateArray().Select(error => error.ToString()));
                            break;
                        case JsonValueKind.Object:
                            foreach (var property in errorsElement.EnumerateObject())
                            {
                                errors.Add($"{property.Name}: {property.Value}");
                            }

                            break;
                        default:
                            errors.Add(errorsElement.ToString());
                            break;
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Non-JSON error body — fall through to the raw-text handling below.
        }

        if (errors.Count == 0 && !string.IsNullOrWhiteSpace(body))
        {
            errors.Add(body.Length > 500 ? body.Substring(0, 500) : body);
        }

        var requestPath = response.RequestMessage?.RequestUri?.AbsolutePath;
        var message = errors.Count > 0
            ? $"Maxio Billing API request to {requestPath} failed with {(int)response.StatusCode}: {string.Join("; ", errors)}"
            : $"Maxio Billing API request to {requestPath} failed with {(int)response.StatusCode}.";

        return new MaxioApiException((int)response.StatusCode, message, errors);
    }
}