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

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// HTTP client for the Maxio Advanced Billing REST API.
///
/// Contract notes (verified against the official Maxio API reference and a live sandbox site):
///  - Base URL: https://{subdomain}.chargify.com (US environments), or the configured
///    Maxio:BaseUrl override used verbatim.
///  - Authentication: HTTP Basic with the API key as username and the literal "X" as password.
///  - Lookups by reference return HTTP 404 with an empty body when nothing matches.
///  - Validation problems (including duplicate references) return HTTP 422 with an
///    {"errors":[...]} body.
///  - Create endpoints accept a top-level "uniqueness_token" (UUID) that makes a retried
///    request fail with 409 instead of creating a duplicate resource.
///  - List endpoints wrap each item in a resource key and paginate with per_page (max 200).
/// </summary>
public class MaxioBillingClient : IMaxioBillingClient
{
    private const int PageSize = 200;
    private const int MaxPages = 100;
    private const int HttpStatusNotFound = 404;
    private const int HttpStatusUnprocessableEntity = 422;

    /// <summary>Maxio expects the literal password "X" paired with the API key (Basic auth).</summary>
    private const string BasicAuthPassword = "X";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly HttpClient _httpClient;
    private readonly ILogger<MaxioBillingClient> _logger;

    public MaxioBillingClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioBillingClient> logger)
    {
        _logger = logger;
        var maxioOptions = options?.Value ?? throw new ArgumentNullException(nameof(options));

        if (string.IsNullOrWhiteSpace(maxioOptions.ApiKey))
        {
            throw new InvalidOperationException(
                "The Maxio integration is not configured. Set Maxio:ApiKey (the Maxio Advanced Billing API key).");
        }

        httpClient.BaseAddress = maxioOptions.ResolveBaseUri();
        httpClient.Timeout = TimeSpan.FromSeconds(maxioOptions.TimeoutSeconds > 0 ? maxioOptions.TimeoutSeconds : 30);

        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{maxioOptions.ApiKey}:{BasicAuthPassword}"));
        httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        httpClient.DefaultRequestHeaders.Accept.ParseAdd("application/json");

        _httpClient = httpClient;
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);

        var json = await SendAsync(HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            payload: null,
            notFoundReturnsNull: true,
            cancellationToken);

        if (json is null)
        {
            return null;
        }

        var envelope = JsonSerializer.Deserialize<MaxioCustomerEnvelope>(json, SerializerOptions);
        return envelope?.Customer
            ?? throw new MaxioApiException(200, ["Unexpected Maxio response: the 'customer' object was missing."],
                "The Maxio API returned an unexpected customer response.");
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerDraft draft, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);

        var payload = new MaxioCustomerCreateRequest
        {
            Customer = new MaxioCustomerCreate
            {
                Reference = draft.Reference,
                Email = draft.Email,
                FirstName = draft.FirstName,
                LastName = draft.LastName,
                Organization = draft.Organization,
            },
            UniquenessToken = Guid.NewGuid().ToString(),
        };

        var json = await SendAsync(HttpMethod.Post, "customers.json", payload, notFoundReturnsNull: false, cancellationToken);

        var envelope = JsonSerializer.Deserialize<MaxioCustomerEnvelope>(json!, SerializerOptions);
        return envelope?.Customer
            ?? throw new MaxioApiException(201, ["Unexpected Maxio response: the 'customer' object was missing."],
                "The Maxio API returned an unexpected customer response.");
    }

    public async Task<MaxioCustomer> EnsureCustomerAsync(MaxioCustomerDraft draft, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);

        var existing = await FindCustomerByReferenceAsync(draft.Reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        try
        {
            return await CreateCustomerAsync(draft, cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusUnprocessableEntity)
        {
            // Lost a race with a concurrent request that created the same customer reference.
            _logger.LogDebug("Customer creation for reference {Reference} was rejected (422); re-reading the customer.", draft.Reference);
            var raced = await FindCustomerByReferenceAsync(draft.Reference, cancellationToken);
            if (raced is not null)
            {
                return raced;
            }

            throw;
        }
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(string productFamilyIdOrHandle, CancellationToken cancellationToken = default)
    {
        var family = FamilyPathSegment(productFamilyIdOrHandle);
        var results = new List<MaxioProduct>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var json = await SendAsync(HttpMethod.Get,
                $"product_families/{family}/products.json?per_page={PageSize}&page={page}",
                payload: null,
                notFoundReturnsNull: false,
                cancellationToken);

            var entries = JsonSerializer.Deserialize<List<MaxioProductListEntry>>(json!, SerializerOptions)
                          ?? new List<MaxioProductListEntry>();

            results.AddRange(entries.Where(entry => entry.Product is not null).Select(entry => entry.Product!));

            if (entries.Count < PageSize)
            {
                break;
            }
        }

        return results;
    }

    public async Task<IReadOnlyList<MaxioComponent>> ListComponentsAsync(string productFamilyIdOrHandle, CancellationToken cancellationToken = default)
    {
        var family = FamilyPathSegment(productFamilyIdOrHandle);
        var results = new List<MaxioComponent>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var json = await SendAsync(HttpMethod.Get,
                $"product_families/{family}/components.json?per_page={PageSize}&page={page}",
                payload: null,
                notFoundReturnsNull: false,
                cancellationToken);

            var entries = JsonSerializer.Deserialize<List<MaxioComponentListEntry>>(json!, SerializerOptions)
                          ?? new List<MaxioComponentListEntry>();

            results.AddRange(entries.Where(entry => entry.Component is not null).Select(entry => entry.Component!));

            if (entries.Count < PageSize)
            {
                break;
            }
        }

        return results;
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);

        var json = await SendAsync(HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}",
            payload: null,
            notFoundReturnsNull: true,
            cancellationToken);

        if (json is null)
        {
            return null;
        }

        var envelope = JsonSerializer.Deserialize<MaxioSubscriptionEnvelope>(json, SerializerOptions);
        return envelope?.Subscription
            ?? throw new MaxioApiException(200, ["Unexpected Maxio response: the 'subscription' object was missing."],
                "The Maxio API returned an unexpected subscription response.");
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionDraft draft, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);

        var payload = new MaxioSubscriptionCreateRequest
        {
            Subscription = new MaxioSubscriptionCreate
            {
                ProductHandle = draft.ProductHandle,
                CustomerId = draft.CustomerId,
                Reference = draft.Reference,
                PaymentCollectionMethod = draft.PaymentCollectionMethod,
                Components = draft.Components?.Select(component => new MaxioSubscriptionComponentCreate
                {
                    ComponentId = component.ComponentId,
                    UnitBalance = component.UnitBalance,
                    AllocatedQuantity = component.AllocatedQuantity,
                    Enabled = component.Enabled,
                }).ToList(),
            },
            UniquenessToken = Guid.NewGuid().ToString(),
        };

        var json = await SendAsync(HttpMethod.Post, "subscriptions.json", payload, notFoundReturnsNull: false, cancellationToken);

        var envelope = JsonSerializer.Deserialize<MaxioSubscriptionEnvelope>(json!, SerializerOptions);
        return envelope?.Subscription
            ?? throw new MaxioApiException(201, ["Unexpected Maxio response: the 'subscription' object was missing."],
                "The Maxio API returned an unexpected subscription response.");
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var json = await SendAsync(HttpMethod.Get,
            $"customers/{customerId}/subscriptions.json",
            payload: null,
            notFoundReturnsNull: true,
            cancellationToken);

        if (json is null)
        {
            return Array.Empty<MaxioSubscription>();
        }

        var entries = JsonSerializer.Deserialize<List<MaxioSubscriptionListEntry>>(json, SerializerOptions)
                      ?? new List<MaxioSubscriptionListEntry>();

        return entries.Where(entry => entry.Subscription is not null).Select(entry => entry.Subscription!).ToList();
    }

    /// <summary>
    /// Sends a request and returns the response body, or null for lookups that 404 when
    /// <paramref name="notFoundReturnsNull"/> is set. Throws <see cref="MaxioApiException"/>
    /// for any other non-success status.
    /// </summary>
    private async Task<string?> SendAsync(HttpMethod method, string url, object? payload, bool notFoundReturnsNull, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, url);
        if (payload is not null)
        {
            var json = JsonSerializer.Serialize(payload, SerializerOptions);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "The Maxio API could not be reached ({Method} {Url}).", method, url);
            throw new MaxioApiException(0, [$"Could not reach the Maxio API: {ex.Message}"],
                "The Maxio API could not be reached. Check Maxio:BaseUrl / Maxio:Subdomain and network connectivity.");
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "The Maxio API request timed out ({Method} {Url}).", method, url);
            throw new MaxioApiException(408, ["The request to the Maxio API timed out."],
                "The request to the Maxio API timed out.");
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                if (notFoundReturnsNull && response.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }

                var errors = ExtractErrors(body);
                _logger.LogWarning("The Maxio API request {Method} {Url} failed with HTTP {StatusCode}: {Errors}.",
                    method, url, (int)response.StatusCode, errors.Count > 0 ? string.Join(" ", errors) : "(no error detail)");

                throw new MaxioApiException((int)response.StatusCode, errors);
            }

            return body;
        }
    }

    /// <summary>
    /// Extracts the error messages from a Maxio error body. Maxio reports errors as
    /// {"errors":["..."]} (or nested under "result" on some legacy responses).
    /// </summary>
    internal static IReadOnlyList<string> ExtractErrors(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (TryReadStringArray(document.RootElement, "errors", out var errors))
                {
                    return errors;
                }

                if (document.RootElement.TryGetProperty("result", out var result) &&
                    result.ValueKind == JsonValueKind.Object &&
                    TryReadStringArray(result, "errors", out var nestedErrors))
                {
                    return nestedErrors;
                }
            }
        }
        catch (JsonException)
        {
            // Non-JSON error body (e.g. an HTML error page); fall through to the raw body.
        }

        return new[] { body };
    }

    private static bool TryReadStringArray(JsonElement element, string propertyName, out IReadOnlyList<string> errors)
    {
        errors = Array.Empty<string>();

        if (element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.Array)
        {
            var messages = new List<string>();
            foreach (var item in value.EnumerateArray())
            {
                messages.Add(item.ToString());
            }

            if (messages.Count > 0)
            {
                errors = messages;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Normalizes a product family locator for the URL path. Accepts a numeric id, a
    /// "handle:{handle}" locator, or a bare handle (prefixed automatically).
    /// </summary>
    internal static string FamilyPathSegment(string productFamilyIdOrHandle)
    {
        if (string.IsNullOrWhiteSpace(productFamilyIdOrHandle))
        {
            throw new ArgumentException("A product family id or handle is required.", nameof(productFamilyIdOrHandle));
        }

        if (productFamilyIdOrHandle.Contains('/') || productFamilyIdOrHandle.Contains('?') || productFamilyIdOrHandle.Contains('#'))
        {
            throw new ArgumentException($"'{productFamilyIdOrHandle}' is not a valid product family id or handle.", nameof(productFamilyIdOrHandle));
        }

        return productFamilyIdOrHandle.StartsWith("handle:", StringComparison.OrdinalIgnoreCase) ||
               long.TryParse(productFamilyIdOrHandle, out _)
            ? productFamilyIdOrHandle
            : $"handle:{productFamilyIdOrHandle}";
    }
}