using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Maxio Advanced Billing implementation of <see cref="ISubscriptionBillingService"/>.
///
/// Maxio is the system of record. Idempotency is achieved with deterministic, unique
/// references: Maxio rejects a second customer or subscription with the same reference
/// (HTTP 422), so concurrent double-submits cannot create duplicate records.
///
/// Plans are created with <c>payment_collection_method: remittance</c>: the seeded plans
/// do not require a payment method, but Maxio still attempts to collect a positive signup
/// balance under automatic collection and rejects a cardless subscription without it.
/// </summary>
public sealed class MaxioBillingService : ISubscriptionBillingService
{
    private const int PageSize = 200;
    private const int MaxPages = 10;
    private const string RemittanceCollectionMethod = "remittance";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _httpClient;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(
        HttpClient httpClient,
        IOptions<MaxioSettings> settings,
        ILogger<MaxioBillingService> logger)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _settings = settings?.Value ?? throw new ArgumentNullException(nameof(settings));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>Configures the typed client's base address and authentication. Used by DI.</summary>
    public static void ConfigureClient(IServiceProvider services, HttpClient client)
    {
        var settings = services.GetRequiredService<IOptions<MaxioSettings>>().Value;
        var baseAddress = BuildBaseAddress(settings);

        if (!Uri.TryCreate(baseAddress, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute http(s) URL when supplied.");
        }

        // Ensure relative API paths append to (rather than replace) any path in the override.
        client.BaseAddress = new Uri(baseAddress.TrimEnd('/') + "/", UriKind.Absolute);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes(settings.ApiKey + ":x")));
        client.Timeout = TimeSpan.FromSeconds(30);
    }

    /// <summary>Derives the API base address from the subdomain unless explicitly overridden.</summary>
    public static string BuildBaseAddress(MaxioSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            // "Use it verbatim": no derivation from the subdomain when an override is present.
            return settings.BaseUrl;
        }

        var subdomain = settings.Subdomain.Trim();
        if (subdomain.Length == 0 || subdomain.Any(c => !char.IsLetterOrDigit(c) && c != '-'))
        {
            throw new InvalidOperationException(
                "Maxio:Subdomain must be a valid Advanced Billing site subdomain when Maxio:BaseUrl is not set.");
        }

        return $"https://{subdomain}.chargify.com/";
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        // Handle-based path: numeric product-family IDs are not stable across site re-seeds.
        var path = $"product_families/handle:{Uri.EscapeDataString(_settings.ProductFamilyHandle)}/products.json";
        var plans = new List<SubscriptionPlan>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var pagedPath = $"{path}?page={page}&per_page={PageSize}";
            var response = await SendAsync<List<MaxioProductWrapper>>(HttpMethod.Get, pagedPath, null, cancellationToken);
            EnsureSuccess(response, "Unable to load subscription plans from Maxio.");

            var products = response.Value ?? new List<MaxioProductWrapper>();
            plans.AddRange(products
                .Where(p => p.Product is not null && p.Product.ArchivedAt is null && !string.IsNullOrWhiteSpace(p.Product.Handle))
                .Select(p => MapPlan(p.Product!)));

            if (products.Count < PageSize)
            {
                break;
            }
        }

        return plans;
    }

    public async Task<SubscriptionDetails> SubscribeAsync(
        string userIdentifier,
        string email,
        string planHandle,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userIdentifier);
        ArgumentException.ThrowIfNullOrWhiteSpace(planHandle);

        var plan = (await GetPlansAsync(cancellationToken))
            .FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (plan is null)
        {
            throw new SubscriptionPlanNotFoundException(
                $"The plan '{planHandle}' is not available in the configured subscription catalog.");
        }

        var customer = await EnsureCustomerAsync(userIdentifier, email, cancellationToken);
        var subscriptionReference = SubscriptionReference(userIdentifier, plan.Handle);

        var existing = await LookupSubscriptionAsync(subscriptionReference, cancellationToken);
        if (existing is not null)
        {
            _logger.LogInformation(
                "Subscription {SubscriptionReference} already exists for this user and plan; returning it (idempotent subscribe).",
                subscriptionReference);
            return MapSubscription(existing);
        }

        var body = new
        {
            subscription = new
            {
                customer_reference = customer.Reference,
                product_handle = plan.Handle,
                reference = subscriptionReference,
                payment_collection_method = RemittanceCollectionMethod
            }
        };

        var response = await SendAsync<MaxioSubscriptionWrapper>(HttpMethod.Post, "subscriptions.json", body, cancellationToken);
        if (response.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK && response.Value?.Subscription is not null)
        {
            return MapSubscription(response.Value.Subscription);
        }

        // A concurrent request may have won the race on the unique reference.
        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            existing = await LookupSubscriptionAsync(subscriptionReference, cancellationToken);
            if (existing is not null)
            {
                return MapSubscription(existing);
            }
        }

        throw ToBillingException(response, "Unable to create the subscription in Maxio.");
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> GetSubscriptionsAsync(
        string userIdentifier,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userIdentifier);

        var reference = CustomerReference(userIdentifier);
        var lookup = await SendAsync<MaxioCustomerWrapper>(
            HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            null,
            cancellationToken);

        // A shopper who has never subscribed has no Maxio customer yet.
        if (lookup.StatusCode == HttpStatusCode.NotFound)
        {
            return Array.Empty<SubscriptionDetails>();
        }

        EnsureSuccess(lookup, "Unable to look up the Maxio customer.");
        var customerId = lookup.Value?.Customer?.Id;
        if (customerId is null)
        {
            return Array.Empty<SubscriptionDetails>();
        }

        var response = await SendAsync<List<MaxioSubscriptionWrapper>>(
            HttpMethod.Get,
            $"customers/{customerId.Value}/subscriptions.json",
            null,
            cancellationToken);
        EnsureSuccess(response, "Unable to load subscriptions from Maxio.");

        return (response.Value ?? new List<MaxioSubscriptionWrapper>())
            .Where(s => s.Subscription is not null)
            .Select(s => MapSubscription(s.Subscription!))
            .OrderByDescending(s => s.Id)
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(
        string userIdentifier,
        string email,
        CancellationToken cancellationToken)
    {
        var reference = CustomerReference(userIdentifier);
        var lookup = await SendAsync<MaxioCustomerWrapper>(
            HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            null,
            cancellationToken);

        if (lookup.StatusCode == HttpStatusCode.OK && lookup.Value?.Customer is not null)
        {
            return lookup.Value.Customer;
        }

        if (lookup.StatusCode != HttpStatusCode.NotFound)
        {
            throw ToBillingException(lookup, "Unable to look up the Maxio customer.");
        }

        var body = new
        {
            customer = new
            {
                email = string.IsNullOrWhiteSpace(email) ? $"{reference}@users.eshop.local" : email.Trim(),
                first_name = "eShop",
                last_name = "Customer",
                reference
            }
        };

        var created = await SendAsync<MaxioCustomerWrapper>(HttpMethod.Post, "customers.json", body, cancellationToken);
        if (created.StatusCode == HttpStatusCode.Created && created.Value?.Customer is not null)
        {
            _logger.LogInformation("Created Maxio customer {CustomerReference} for an eShopOnWeb user.", reference);
            return created.Value.Customer;
        }

        // Maxio enforces reference uniqueness; a concurrent request may have created it first.
        if (created.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            var retry = await SendAsync<MaxioCustomerWrapper>(
                HttpMethod.Get,
                $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
                null,
                cancellationToken);
            if (retry.StatusCode == HttpStatusCode.OK && retry.Value?.Customer is not null)
            {
                return retry.Value.Customer;
            }
        }

        throw ToBillingException(created, "Unable to create the Maxio customer.");
    }

    private async Task<MaxioSubscription?> LookupSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSubscriptionWrapper>(
            HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}",
            null,
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        EnsureSuccess(response, "Unable to look up the Maxio subscription.");
        return response.Value?.Subscription;
    }

    private async Task<MaxioResponse<T>> SendAsync<T>(
        HttpMethod method,
        string path,
        object? body,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/json");
        }

        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var errorText = response.IsSuccessStatusCode ? string.Empty : ExtractError(content);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Maxio request {Method} {Path} returned {(int)StatusCode}. {Error}",
                    method,
                    path,
                    response.StatusCode,
                    errorText);
            }

            T? value = default;
            if (response.IsSuccessStatusCode && !string.IsNullOrWhiteSpace(content))
            {
                try
                {
                    value = JsonSerializer.Deserialize<T>(content, JsonOptions);
                }
                catch (JsonException ex)
                {
                    throw new BillingServiceException("Maxio returned a response that could not be parsed.", ex);
                }
            }

            return new MaxioResponse<T>(response.StatusCode, value, errorText);
        }
        catch (HttpRequestException ex)
        {
            throw new BillingServiceException("The Maxio billing service could not be reached.", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingServiceException("The Maxio billing service request timed out.", ex);
        }
    }

    private static void EnsureSuccess<T>(MaxioResponse<T> response, string fallbackMessage)
    {
        if (!IsSuccess(response.StatusCode))
        {
            throw ToBillingException(response, fallbackMessage);
        }
    }

    private static BillingServiceException ToBillingException<T>(MaxioResponse<T> response, string fallbackMessage)
    {
        var detail = string.IsNullOrWhiteSpace(response.Error) ? fallbackMessage : $"{fallbackMessage} {response.Error}";
        return new BillingServiceException($"{detail} (Maxio status {(int)response.StatusCode}).");
    }

    private static bool IsSuccess(HttpStatusCode statusCode) => (int)statusCode >= 200 && (int)statusCode < 300;

    private static string ExtractError(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return string.Empty;
        }

        try
        {
            var error = JsonSerializer.Deserialize<MaxioErrorBody>(content, JsonOptions);
            if (error?.Errors is { Count: > 0 } errors)
            {
                return string.Join(" ", errors);
            }

            if (!string.IsNullOrWhiteSpace(error?.Error))
            {
                return error.Error!;
            }
        }
        catch (JsonException)
        {
            // Fall through to the raw (truncated) body for non-JSON responses.
        }

        return content.Length > 500 ? content[..500] : content;
    }

    private static SubscriptionPlan MapPlan(MaxioProduct product) => new()
    {
        Id = product.Id,
        Handle = product.Handle,
        Name = string.IsNullOrWhiteSpace(product.Name) ? product.Handle : product.Name,
        PriceInCents = product.PriceInCents,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit,
        RequiresPaymentMethod = product.RequireCreditCard
    };

    private static SubscriptionDetails MapSubscription(MaxioSubscription subscription)
    {
        var product = subscription.Product;
        return new SubscriptionDetails
        {
            Id = subscription.Id,
            Reference = subscription.Reference,
            State = subscription.State,
            PlanHandle = product?.Handle ?? string.Empty,
            PlanName = product?.Name ?? string.Empty,
            PriceInCents = subscription.ProductPriceInCents ?? product?.PriceInCents ?? 0,
            Interval = product?.Interval ?? 0,
            IntervalUnit = product?.IntervalUnit ?? string.Empty,
            NextBillingDate = subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt,
            CustomerId = subscription.Customer?.Id ?? 0
        };
    }

    /// <summary>Stable, PII-free, case-insensitive reference derived from the JWT identity.</summary>
    internal static string CustomerReference(string userIdentifier) =>
        "eshop-user-" + StableHash(userIdentifier);

    internal static string SubscriptionReference(string userIdentifier, string planHandle) =>
        "eshop-sub-" + StableHash($"{userIdentifier.Trim()}|{planHandle.Trim()}");

    private static string StableHash(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value.Trim()));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private sealed record MaxioResponse<T>(HttpStatusCode StatusCode, T? Value, string Error);
}
