using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models.SubscriptionBilling;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.SubscriptionBilling;

/// <summary>
/// Maxio Advanced Billing implementation of the subscription capability.
/// Maxio is the system of record: stable app references are stored on Maxio
/// customers and subscriptions so identity mappings survive application restarts.
/// </summary>
public sealed partial class MaxioBillingService : ISubscriptionBillingService
{
    private const int PageSize = 200;
    private const int MaxPages = 10;
    private const string Remittance = "remittance";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioBillingService> _logger;
    // Typed HttpClient clients are transient; the gate must be shared across requests.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> SubscriberLocks = new();

    public MaxioBillingService(
        HttpClient httpClient,
        IOptions<MaxioSettings> options,
        ILogger<MaxioBillingService> logger)
    {
        _httpClient = httpClient;
        _settings = options.Value;
        _logger = logger;

        if (string.IsNullOrWhiteSpace(_settings.ApiKey))
        {
            throw new OptionsValidationException(MaxioSettings.SectionName, typeof(MaxioSettings),
                new[] { $"{MaxioSettings.SectionName}:ApiKey must be configured" });
        }

        if (string.IsNullOrWhiteSpace(_settings.ProductFamilyHandle))
        {
            throw new OptionsValidationException(MaxioSettings.SectionName, typeof(MaxioSettings),
                new[] { $"{MaxioSettings.SectionName}:ProductFamilyHandle must be configured" });
        }

        var baseUrl = ResolveBaseUrl(_settings);
        _httpClient.BaseAddress = new Uri(baseUrl, UriKind.Absolute);
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        // Maxio documents HTTP Basic with the API key as username and "X" as password.
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_settings.ApiKey}:X"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    }

    /// <summary>
    /// An explicit Maxio:BaseUrl is used verbatim. Otherwise the API address is
    /// derived from the configured subdomain.
    /// </summary>
    private static string ResolveBaseUrl(MaxioSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            if (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                throw new OptionsValidationException(MaxioSettings.SectionName, typeof(MaxioSettings),
                    new[] { $"{MaxioSettings.SectionName}:BaseUrl must be an absolute HTTP(S) URL" });
            }

            // Keep a path prefix if present; a trailing slash makes relative API
            // paths resolve beneath it instead of replacing its last segment.
            return settings.BaseUrl.EndsWith('/') ? settings.BaseUrl : string.Concat(settings.BaseUrl, "/");
        }

        if (string.IsNullOrWhiteSpace(settings.Subdomain) || !SubdomainPattern().IsMatch(settings.Subdomain))
        {
            throw new OptionsValidationException(MaxioSettings.SectionName, typeof(MaxioSettings),
                new[] { $"{MaxioSettings.SectionName}:Subdomain must be a valid site subdomain" });
        }

        return $"https://{settings.Subdomain}.chargify.com/";
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var plans = new List<SubscriptionPlan>();
        var familySegment = $"handle:{Uri.EscapeDataString(_settings.ProductFamilyHandle)}";

        for (var page = 1; page <= MaxPages; page++)
        {
            var path = $"product_families/{familySegment}/products.json?page={page}&per_page={PageSize}";
            using var response = await SendAsync(HttpMethod.Get, path, body: null, cancellationToken);
            await EnsureSuccessAsync(response, cancellationToken, HttpStatusCode.OK);

            var items = await DeserializeAsync<List<ProductEnvelope>>(response, cancellationToken);
            foreach (var product in items.Select(item => item.Product).Where(p => p is not null))
            {
                if (!string.IsNullOrWhiteSpace(product!.ArchivedAt) || string.IsNullOrWhiteSpace(product.Handle))
                {
                    continue;
                }

                plans.Add(new SubscriptionPlan(
                    product.Handle,
                    product.Name ?? product.Handle,
                    product.Description ?? string.Empty,
                    product.PriceInCents,
                    product.Interval,
                    product.IntervalUnit ?? string.Empty,
                    product.RequiresPaymentMethod));
            }

            if (items.Count < PageSize)
            {
                break;
            }
        }

        _logger.LogInformation("Loaded {PlanCount} plans from Maxio product family {ProductFamilyHandle}",
            plans.Count, _settings.ProductFamilyHandle);
        return plans;
    }

    public async Task<SubscriptionDetails> SubscribeAsync(SubscribeRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            throw new ArgumentException("A plan handle is required", nameof(request));
        }

        var subscriptionReference = BuildSubscriptionReference(request.Owner.Reference, request.PlanHandle);
        var gate = SubscriberLocks.GetOrAdd(subscriptionReference, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);

        try
        {
            // Scope every subscription to plans in the configured family, never to
            // an arbitrary product handle supplied by a caller.
            var plans = await GetPlansAsync(cancellationToken);
            var plan = plans.FirstOrDefault(p =>
                string.Equals(p.Handle, request.PlanHandle, StringComparison.OrdinalIgnoreCase));
            if (plan is null)
            {
                throw new MaxioApiException(HttpStatusCode.NotFound,
                    $"Plan '{request.PlanHandle}' is not available in the configured catalog");
            }

            var existing = await FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
            if (existing is not null)
            {
                _logger.LogInformation("Reusing existing Maxio subscription {SubscriptionId} for reference {SubscriptionReference}",
                    existing.Id, subscriptionReference);
                return MapSubscription(existing);
            }

            var customer = await EnsureCustomerAsync(request.Owner, cancellationToken);
            _logger.LogInformation("Creating Maxio subscription for customer {CustomerId} on plan {PlanHandle}",
                customer.Id, plan.Handle);

            var created = await CreateSubscriptionAsync(
                customer.Id, plan.Handle, subscriptionReference, cancellationToken);
            return MapSubscription(created);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> GetSubscriptionsAsync(
        SubscriptionOwner owner, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(owner);

        var customer = await FindCustomerAsync(owner.Reference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDetails>();
        }

        var subscriptions = new List<SubscriptionDetails>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var path = $"subscriptions.json?customer_id={customer.Id}&page={page}&per_page={PageSize}";
            using var response = await SendAsync(HttpMethod.Get, path, body: null, cancellationToken);
            await EnsureSuccessAsync(response, cancellationToken, HttpStatusCode.OK);

            var items = await DeserializeAsync<List<SubscriptionEnvelope>>(response, cancellationToken);
            subscriptions.AddRange(items
                .Where(item => item.Subscription is not null)
                .Select(item => MapSubscription(item.Subscription!)));

            if (items.Count < PageSize)
            {
                break;
            }
        }

        return subscriptions;
    }

    private async Task<CustomerPayload> EnsureCustomerAsync(SubscriptionOwner owner, CancellationToken cancellationToken)
    {
        // Maxio only permits one customer per reference value, so the reference is
        // the idempotency key. A uniqueness_token additionally protects retries.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var existing = await FindCustomerAsync(owner.Reference, cancellationToken);
            if (existing is not null)
            {
                return existing;
            }

            var body = new
            {
                customer = new
                {
                    first_name = owner.FirstName,
                    last_name = owner.LastName,
                    email = owner.Email,
                    reference = owner.Reference
                },
                uniqueness_token = Guid.NewGuid().ToString("N")
            };

            using var response = await SendAsync(HttpMethod.Post, "customers.json", body, cancellationToken);
            if (response.StatusCode == HttpStatusCode.Conflict)
            {
                // Another request with the same uniqueness token reached Maxio.
                // A token is spent even when the original request failed, so re-read
                // before deciding whether a fresh token is needed.
                continue;
            }

            if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                // Maxio rejects a second customer with the same reference. If a
                // concurrent request won the race, reuse the customer it created.
                var racedCustomer = await FindCustomerAsync(owner.Reference, cancellationToken);
                if (racedCustomer is not null)
                {
                    return racedCustomer;
                }
            }

            await EnsureSuccessAsync(response, cancellationToken, HttpStatusCode.OK, HttpStatusCode.Created);
            var envelope = await DeserializeAsync<CustomerEnvelope>(response, cancellationToken);
            return envelope.Customer ?? throw new MaxioApiException(HttpStatusCode.InternalServerError,
                "Maxio customer response did not contain a customer");
        }

        throw new MaxioApiException(HttpStatusCode.Conflict,
            "Unable to resolve the Maxio customer after a duplicate submission");
    }

    private async Task<SubscriptionPayload> CreateSubscriptionAsync(
        long customerId, string planHandle, string reference, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var body = new
            {
                subscription = new
                {
                    product_handle = planHandle,
                    customer_id = customerId,
                    reference,
                    // The seeded plans do not require a payment method; remittance
                    // enrols without card capture or a 3-DS round trip.
                    payment_collection_method = Remittance
                },
                uniqueness_token = Guid.NewGuid().ToString("N")
            };

            using var response = await SendAsync(HttpMethod.Post, "subscriptions.json", body, cancellationToken);
            if (response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity)
            {
                // 409 is a spent uniqueness token; 422 can mean another instance
                // already used the subscription reference. Both are recovered by
                // reading the subscription back by its stable reference.
                var existing = await FindSubscriptionByReferenceAsync(reference, cancellationToken);
                if (existing is not null)
                {
                    return existing;
                }

                if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
                {
                    await EnsureSuccessAsync(response, cancellationToken);
                }

                // The token was spent without a subscription being created; retry
                // once with a new token.
                continue;
            }

            await EnsureSuccessAsync(response, cancellationToken, HttpStatusCode.OK, HttpStatusCode.Created);
            var envelope = await DeserializeAsync<SubscriptionEnvelope>(response, cancellationToken);
            return envelope.Subscription ?? throw new MaxioApiException(HttpStatusCode.InternalServerError,
                "Maxio subscription response did not contain a subscription");
        }

        throw new MaxioApiException(HttpStatusCode.Conflict,
            "Unable to create the Maxio subscription after a duplicate submission");
    }

    private async Task<CustomerPayload?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        using var response = await SendAsync(HttpMethod.Get, path, body: null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken, HttpStatusCode.OK);
        var envelope = await DeserializeAsync<CustomerEnvelope>(response, cancellationToken);
        return envelope.Customer;
    }

    private async Task<SubscriptionPayload?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        using var response = await SendAsync(HttpMethod.Get, path, body: null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken, HttpStatusCode.OK);
        var envelope = await DeserializeAsync<SubscriptionEnvelope>(response, cancellationToken);
        return envelope.Subscription;
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/json");
        }

        return await _httpClient.SendAsync(request, cancellationToken);
    }

    private static async Task EnsureSuccessAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken,
        params HttpStatusCode[] expected)
    {
        if (expected.Contains(response.StatusCode))
        {
            return;
        }

        var detail = await ReadErrorAsync(response, cancellationToken);
        throw new MaxioApiException(response.StatusCode,
            $"Maxio API request failed ({(int)response.StatusCode} {response.StatusCode}): {detail}");
    }

    private static async Task<string> ReadErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(body))
        {
            return "no response body";
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("errors", out var errors))
            {
                return errors.ToString();
            }
        }
        catch (JsonException)
        {
            // Fall through to the raw (bounded) body.
        }

        return body.Length <= 500 ? body : string.Concat(body.AsSpan(0, 500), "...");
    }

    private static async Task<T> DeserializeAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken)
            ?? throw new MaxioApiException(HttpStatusCode.InternalServerError, "Maxio returned an empty response body");
    }

    private static string BuildSubscriptionReference(string customerReference, string planHandle) =>
        $"{customerReference}:subscription:{planHandle}";

    private static SubscriptionDetails MapSubscription(SubscriptionPayload subscription) => new(
        subscription.Id,
        subscription.Reference ?? string.Empty,
        subscription.Customer?.Id ?? 0,
        subscription.Product?.Handle ?? string.Empty,
        subscription.Product?.Name ?? string.Empty,
        subscription.PriceInCents != 0 ? subscription.PriceInCents : subscription.Product?.PriceInCents ?? 0,
        subscription.State ?? string.Empty,
        ParseDate(subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt),
        subscription.PaymentCollectionMethod ?? string.Empty);

    private static DateTimeOffset? ParseDate(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9-]*$")]
    private static partial Regex SubdomainPattern();
}
