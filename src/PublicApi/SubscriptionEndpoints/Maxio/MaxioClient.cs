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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Maxio;

/// <summary>
/// HttpClient-based implementation of <see cref="IMaxioClient"/>.
///
/// Authentication follows the Maxio Billing API scheme: HTTP Basic over TLS with
/// the API key as the username and the literal "X" as the password. The base
/// address is https://{Subdomain}.chargify.com unless Maxio:BaseUrl overrides it.
/// </summary>
public sealed class MaxioClient : IMaxioClient
{
    private const int PageSize = 200;

    private readonly HttpClient _httpClient;
    private readonly ILogger<MaxioClient> _logger;
    private readonly MaxioOptions _options;

    private static readonly JsonSerializerOptions SerializerOptions =
        new(JsonSerializerDefaults.Web)
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        };

    public MaxioClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));

        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw new InvalidOperationException(
                $"Maxio is not configured: '{MaxioOptions.ConfigurationSectionName}:ApiKey' is missing. " +
                "Set it via user-secrets (Development) or the Maxio__ApiKey environment variable.");
        }

        _httpClient.BaseAddress = new Uri(ResolveBaseUrl());
        _httpClient.Timeout = TimeSpan.FromSeconds(60);
        _httpClient.DefaultRequestHeaders.Accept.ParseAdd("application/json");

        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:X"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    }

    private string ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(_options.BaseUrl))
        {
            return _options.BaseUrl!.TrimEnd('/') + "/";
        }

        if (string.IsNullOrWhiteSpace(_options.Subdomain))
        {
            throw new InvalidOperationException(
                $"Maxio is not configured: set '{MaxioOptions.ConfigurationSectionName}:Subdomain' " +
                $"or '{MaxioOptions.ConfigurationSectionName}:BaseUrl'.");
        }

        return $"https://{_options.Subdomain}.chargify.com/";
    }

    public async Task<IReadOnlyList<MaxioPlan>> GetProductFamilyPlansAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new InvalidOperationException(
                $"Maxio is not configured: '{MaxioOptions.ConfigurationSectionName}:ProductFamilyHandle' is missing.");
        }

        var familyId = await GetProductFamilyIdAsync(cancellationToken);

        var plans = new List<MaxioPlan>();
        var page = 1;
        while (true)
        {
            using var response = await SendAsync(
                new HttpRequestMessage(HttpMethod.Get,
                    $"products.json?product_family_id={familyId}&per_page={PageSize}&page={page}"),
                cancellationToken);

            using var document = await ReadDocumentAsync(response, cancellationToken);
            var batch = EnumeratePlans(document.RootElement).ToList();
            if (batch.Count == 0)
            {
                break;
            }

            plans.AddRange(batch.Where(plan => !plan.Archived));
            if (batch.Count < PageSize)
            {
                break;
            }

            page++;
        }

        return plans;
    }

    public async Task<MaxioCustomer?> GetCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            throw new ArgumentException("A customer reference is required.", nameof(reference));
        }

        try
        {
            using var response = await SendAsync(
                new HttpRequestMessage(HttpMethod.Get,
                    $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}"),
                cancellationToken);

            using var document = await ReadDocumentAsync(response, cancellationToken);
            return MaxioCustomer.FromJson(document.RootElement);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == (int)HttpStatusCode.NotFound)
        {
            // Lookup by reference returns 404 when the customer does not exist.
            return null;
        }
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerCreate customer, CancellationToken cancellationToken = default)
    {
        if (customer is null)
        {
            throw new ArgumentNullException(nameof(customer));
        }

        try
        {
            using var response = await SendAsyncJson(
                HttpMethod.Post,
                "customers.json",
                customer,
                cancellationToken);

            using var document = await ReadDocumentAsync(response, cancellationToken);
            var created = MaxioCustomer.FromJson(document.RootElement);
            if (created is null)
            {
                throw new MaxioApiException((int)HttpStatusCode.BadGateway,
                    new[] { "Maxio returned an empty customer payload." }, "customers.json");
            }

            return created;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == (int)HttpStatusCode.UnprocessableEntity &&
                                           ex.Errors.Any(e => e.Contains("reference", StringComparison.OrdinalIgnoreCase)))
        {
            // Another request created this reference first (double-click race).
            // Maxio enforces one customer per reference, so resolve the winner.
            _logger.LogInformation(
                "Maxio customer with reference '{Reference}' already exists; resolving the existing record.",
                customer.Customer.Reference);

            var existing = await GetCustomerByReferenceAsync(customer.Customer.Reference, cancellationToken);
            if (existing is not null)
            {
                return existing;
            }

            throw;
        }
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(string productHandle, long customerId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(productHandle))
        {
            throw new ArgumentException("A product handle is required.", nameof(productHandle));
        }

        // One uniqueness token guards the whole attempt chain: a retry of the same
        // logical enrollment can never produce a second subscription.
        var uniquenessToken = Guid.NewGuid().ToString();

        // The seeded eShopOnWeb plans do not require a payment method, so the
        // enrollment is made on an invoiced basis. Different Maxio sites accept
        // different collection methods, so try the invoiced variants first and
        // fall back to the site default (parameter omitted).
        string?[] collectionMethodAttempts = { "remittance", "invoice", null };

        MaxioApiException? lastException = null;
        foreach (var collectionMethod in collectionMethodAttempts)
        {
            try
            {
                return await CreateSubscriptionAttemptAsync(productHandle, customerId, collectionMethod, uniquenessToken, cancellationToken);
            }
            catch (MaxioApiException ex) when (ex.StatusCode == (int)HttpStatusCode.UnprocessableEntity)
            {
                lastException = ex;
            }
        }

        throw lastException!;
    }

    public async Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(
            new HttpRequestMessage(HttpMethod.Get, $"customers/{customerId}/subscriptions.json"),
            cancellationToken);

        using var document = await ReadDocumentAsync(response, cancellationToken);
        return EnumerateSubscriptions(document.RootElement).ToList();
    }

    private async Task<long> GetProductFamilyIdAsync(CancellationToken cancellationToken)
    {
        using var response = await SendAsync(
            new HttpRequestMessage(HttpMethod.Get,
                $"product_families/handle:{Uri.EscapeDataString(_options.ProductFamilyHandle)}.json"),
            cancellationToken);

        using var document = await ReadDocumentAsync(response, cancellationToken);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("product_family", out var family) && family.ValueKind == JsonValueKind.Object)
        {
            root = family;
        }

        var id = MaxioPlan.ReadInt64(root, "id");
        if (id == 0)
        {
            throw new MaxioApiException((int)HttpStatusCode.BadGateway,
                new[] { $"Product family '{_options.ProductFamilyHandle}' was not found or has no id." },
                "product_families");
        }

        return id;
    }

    private async Task<MaxioSubscription> CreateSubscriptionAttemptAsync(
        string productHandle, long customerId, string? collectionMethod, string uniquenessToken, CancellationToken cancellationToken)
    {
        var payload = new CreateSubscriptionPayload
        {
            Subscription = new CreateSubscriptionPayload.SubscriptionInput
            {
                ProductHandle = productHandle,
                CustomerId = customerId,
                PaymentCollectionMethod = collectionMethod
            },
            UniquenessToken = uniquenessToken
        };

        using var response = await SendAsyncJson(HttpMethod.Post, "subscriptions.json", payload, cancellationToken);
        using var document = await ReadDocumentAsync(response, cancellationToken);

        var subscription = MaxioSubscription.FromJson(document.RootElement);
        if (subscription is null)
        {
            throw new MaxioApiException((int)HttpStatusCode.BadGateway,
                new[] { "Maxio returned an empty subscription payload." }, "subscriptions.json");
        }

        return subscription;
    }

    private async Task<HttpResponseMessage> SendAsyncJson(HttpMethod method, string path, object payload, CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(method, path)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload, payload.GetType(), SerializerOptions),
                Encoding.UTF8, "application/json")
        };

        return await SendAsync(request, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await _httpClient.SendAsync(request, cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        var errors = await TryReadErrorsAsync(response, cancellationToken);
        var statusCode = (int)response.StatusCode;
        var path = request.RequestUri?.AbsolutePath;

        _logger.LogWarning("Maxio API {Method} {Uri} returned {StatusCode}: {Errors}",
            request.Method, request.RequestUri, statusCode, string.Join(" | ", errors));

        response.Dispose();
        throw new MaxioApiException(statusCode, errors, path);
    }

    private static async Task<IReadOnlyList<string>> TryReadErrorsAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(body))
            {
                return Array.Empty<string>();
            }

            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array)
            {
                return errors.EnumerateArray()
                    .Select(error => error.ValueKind == JsonValueKind.String ? error.GetString() ?? "" : error.GetRawText())
                    .Where(message => !string.IsNullOrWhiteSpace(message))
                    .ToList();
            }

            return new[] { body.Length > 500 ? body.Substring(0, 500) : body };
        }
        catch (Exception ex) when (ex is JsonException or HttpRequestException)
        {
            return new[] { "The Maxio API returned an unreadable error payload." };
        }
    }

    private static async Task<JsonDocument> ReadDocumentAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        return JsonDocument.Parse(body);
    }

    private static IEnumerable<MaxioPlan> EnumeratePlans(JsonElement root)
    {
        foreach (var element in EnumerateResourceElements(root, "products", "items", "plans"))
        {
            var plan = MaxioPlan.FromJson(element);
            if (plan is not null)
            {
                yield return plan;
            }
        }
    }

    private static IEnumerable<MaxioSubscription> EnumerateSubscriptions(JsonElement root)
    {
        foreach (var element in EnumerateResourceElements(root, "subscriptions", "items"))
        {
            var subscription = MaxioSubscription.FromJson(element);
            if (subscription is not null)
            {
                yield return subscription;
            }
        }
    }

    /// <summary>
    /// Maxio list endpoints have variously returned a bare array, an { "items": [...] }
    /// envelope or a resource-named envelope. This normalizes all of them.
    /// </summary>
    private static IEnumerable<JsonElement> EnumerateResourceElements(JsonElement root, params string[] envelopeNames)
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var element in EnumerateArrayItems(root))
            {
                yield return element;
            }

            yield break;
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            yield break;
        }

        foreach (var envelopeName in envelopeNames)
        {
            if (root.TryGetProperty(envelopeName, out var envelope) && envelope.ValueKind == JsonValueKind.Array)
            {
                foreach (var element in EnumerateArrayItems(envelope))
                {
                    yield return element;
                }

                yield break;
            }
        }

        // Single-resource response (no list envelope).
        yield return root;
    }

    private static IEnumerable<JsonElement> EnumerateArrayItems(JsonElement array)
    {
        foreach (var element in array.EnumerateArray())
        {
            yield return element;
        }
    }

    private class CreateSubscriptionPayload
    {
        public SubscriptionInput Subscription { get; set; } = new();
        public string UniquenessToken { get; set; } = string.Empty;

        public class SubscriptionInput
        {
            public string ProductHandle { get; set; } = string.Empty;
            public long CustomerId { get; set; }

            public string? PaymentCollectionMethod { get; set; }
        }
    }
}