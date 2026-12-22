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

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// <see cref="IMaxioClient"/> implementation backed by the Maxio Advanced Billing REST API.
/// <para>
/// The API is hosted at https://{subdomain}.chargify.com (US region sites) and authenticates
/// requests with HTTP Basic auth: the site API key as the username and the literal "x" as the
/// password. All endpoints used here were verified against the live sandbox API:
/// </para>
/// <list type="bullet">
/// <item><description>GET /product_families.json</description></item>
/// <item><description>GET /products.json?product_family_id={id}</description></item>
/// <item><description>GET /customers/lookup.json?reference={reference}</description></item>
/// <item><description>POST /customers.json</description></item>
/// <item><description>GET /customers/{customerId}/subscriptions.json</description></item>
/// <item><description>POST /subscriptions.json</description></item>
/// </list>
/// </summary>
public class MaxioClient : IMaxioClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly HttpClient _httpClient;

    public MaxioClient(HttpClient httpClient, IOptions<MaxioOptions> options)
    {
        var maxioOptions = options.Value;
        maxioOptions.EnsureConfigured();

        _httpClient = httpClient;

        // Maxio expects HTTP Basic auth with the API key as the username and "x" as the password.
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{maxioOptions.ApiKey}:x"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task<MaxioProductFamily?> FindProductFamilyByHandleAsync(string handle, CancellationToken cancellationToken = default)
    {
        var families = await GetAsync<List<MaxioProductFamilyEnvelope>>("product_families.json", cancellationToken);

        return families
            .Select(envelope => envelope.ProductFamily)
            .Where(family => family != null
                && string.Equals(family.Handle, handle, StringComparison.OrdinalIgnoreCase)
                && family.ArchivedAt == null)
            .FirstOrDefault();
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsForFamilyAsync(long productFamilyId, CancellationToken cancellationToken = default)
    {
        var products = await GetAsync<List<MaxioProductEnvelope>>(
            $"products.json?product_family_id={productFamilyId}", cancellationToken);

        return products
            .Select(envelope => envelope.Product)
            .Where(product => product != null)
            .ToList()!;
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        try
        {
            var envelope = await GetAsync<MaxioCustomerEnvelope>(
                $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);

            return envelope?.Customer;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == (int)HttpStatusCode.NotFound)
        {
            // A missing customer is an expected outcome here, not an error.
            return null;
        }
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(
        string reference,
        string? firstName,
        string? lastName,
        string? email,
        string? organization,
        CancellationToken cancellationToken = default)
    {
        var request = new MaxioCreateCustomerRequest(reference, firstName, lastName, email, organization);

        var envelope = await SendAsync<MaxioCustomerEnvelope>(HttpMethod.Post, "customers.json", request, cancellationToken);

        return envelope?.Customer ?? throw new MaxioApiException(
            (int)HttpStatusCode.InternalServerError,
            new[] { "Maxio returned an empty response while creating a customer." });
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var subscriptions = await GetAsync<List<MaxioSubscriptionEnvelope>>(
            $"customers/{customerId}/subscriptions.json", cancellationToken);

        return subscriptions
            .Select(envelope => envelope.Subscription)
            .Where(subscription => subscription != null)
            .ToList()!;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        string customerReference,
        string productHandle,
        string paymentCollectionMethod,
        CancellationToken cancellationToken = default)
    {
        var request = new MaxioCreateSubscriptionRequest(customerReference, productHandle, paymentCollectionMethod);

        var envelope = await SendAsync<MaxioSubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json", request, cancellationToken);

        return envelope?.Subscription ?? throw new MaxioApiException(
            (int)HttpStatusCode.InternalServerError,
            new[] { "Maxio returned an empty response while creating a subscription." });
    }

    private async Task<T> GetAsync<T>(string url, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync(url, cancellationToken);
        return await ReadAsync<T>(response, cancellationToken);
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string url, object body, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(body, JsonOptions);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await _httpClient.SendAsync(new HttpRequestMessage(method, url) { Content = content }, cancellationToken);
        return await ReadAsync<T>(response, cancellationToken);
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new MaxioApiException((int)response.StatusCode, ParseErrors(body));
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            return default!;
        }

        return JsonSerializer.Deserialize<T>(body, JsonOptions)
            ?? throw new MaxioApiException(
                (int)response.StatusCode,
                new[] { "Maxio returned a response body that could not be parsed." });
    }

    /// <summary>
    /// Maxio reports errors in an "errors" field that is usually an array of strings but has
    /// been observed as a bare string as well. Both shapes are tolerated, and unparseable
    /// bodies simply yield no messages.
    /// </summary>
    private static IReadOnlyList<string> ParseErrors(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("errors", out var errors))
            {
                return Array.Empty<string>();
            }

            return errors.ValueKind switch
            {
                JsonValueKind.Array => errors
                    .EnumerateArray()
                    .Select(element => element.ValueKind == JsonValueKind.String ? element.GetString() : element.ToString())
                    .Where(message => !string.IsNullOrWhiteSpace(message))
                    .ToList()!,
                JsonValueKind.String when !string.IsNullOrWhiteSpace(errors.GetString()) => new[] { errors.GetString()! },
                _ => (IReadOnlyList<string>)Array.Empty<string>(),
            };
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }
}