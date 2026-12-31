using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// <see cref="IBillingGateway"/> over the Maxio Advanced Billing HTTP API.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    // Invoice the customer instead of charging a stored card: no payment details are captured here,
    // and the default ("automatic") rejects a paid signup that has no payment method on file.
    internal const string CollectionMethod = "remittance";

    private const int PageSize = 200;
    private const string SiteCurrencyCacheKey = "maxio-site-currency";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _client;
    private readonly MaxioSettings _settings;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient client, IOptions<MaxioSettings> settings, IMemoryCache cache,
        ILogger<MaxioBillingGateway> logger)
    {
        _client = client;
        _settings = settings.Value;
        _cache = cache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        EnsureConfigured();

        var currency = await GetSiteCurrencyAsync(cancellationToken);
        var family = Uri.EscapeDataString(_settings.ProductFamilyHandle!);
        var plans = new List<SubscriptionPlan>();

        for (var page = 1; ; page++)
        {
            var products = await GetAsync<List<MaxioProductResponse>>(
                $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}",
                "list plans", cancellationToken);

            foreach (var product in products.Select(p => p.Product))
            {
                // A product without a handle cannot be referred to reliably, so it is not offered.
                if (product is null || product.ArchivedAt is not null || string.IsNullOrEmpty(product.Handle))
                {
                    continue;
                }

                plans.Add(new SubscriptionPlan(
                    product.Handle,
                    product.Name ?? product.Handle,
                    string.IsNullOrWhiteSpace(product.Description) ? null : product.Description,
                    product.PriceInCents ?? 0,
                    currency,
                    product.Interval ?? 1,
                    product.IntervalUnit ?? "month",
                    product.RequireCreditCard ?? false));
            }

            if (products.Count < PageSize)
            {
                return plans;
            }
        }
    }

    public async Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();

        var response = await FindAsync<MaxioCustomerResponse>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            "find customer", cancellationToken);

        return response is null ? null : ToCustomer(response);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();

        var body = new MaxioCustomerRequest(new MaxioNewCustomer(
            subscriber.FirstName, subscriber.LastName, subscriber.Email, subscriber.CustomerReference));

        return ToCustomer(await PostAsync<MaxioCustomerResponse>("customers.json", body, "create customer",
            cancellationToken));
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();

        var responses = await GetAsync<List<MaxioSubscriptionResponse>>(
            $"customers/{customerId}/subscriptions.json", "list subscriptions", cancellationToken);

        // The billing site may sell other things; only this store's catalog is relevant.
        return responses
            .Where(r => string.Equals(r.Subscription?.Product?.ProductFamily?.Handle,
                _settings.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase))
            .Select(ToSubscription)
            .ToList();
    }

    public async Task<CustomerSubscription?> FindSubscriptionByReferenceAsync(string reference,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();

        var response = await FindAsync<MaxioSubscriptionResponse>(
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}",
            "find subscription", cancellationToken);

        return response is null ? null : ToSubscription(response);
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle,
        string reference, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();

        // The customer is identified by id: Maxio does not resolve "customer_reference" on signup for
        // every reference that customer lookup accepts (observed with '+' and '@').
        var body = new MaxioSubscriptionRequest(new MaxioNewSubscription(
            planHandle, customerId, reference, CollectionMethod));

        return ToSubscription(await PostAsync<MaxioSubscriptionResponse>("subscriptions.json", body,
            "create subscription", cancellationToken));
    }

    private async Task<string> GetSiteCurrencyAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(SiteCurrencyCacheKey, out string? cached) && cached is not null)
        {
            return cached;
        }

        var site = await GetAsync<MaxioSiteResponse>("site.json", "read site", cancellationToken);
        var currency = site.Site?.Currency ?? throw new BillingGatewayException();

        return _cache.Set(SiteCurrencyCacheKey, currency, TimeSpan.FromHours(1));
    }

    private void EnsureConfigured()
    {
        if (_settings.Problems().Count > 0)
        {
            throw new BillingNotConfiguredException();
        }
    }

    private async Task<T> GetAsync<T>(string path, string operation, CancellationToken cancellationToken)
        where T : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        return await SendAsync<T>(request, operation, allowNotFound: false, cancellationToken)
            ?? throw new BillingGatewayException();
    }

    /// <summary>Like <see cref="GetAsync{T}"/>, but "not found" is an answer rather than a fault.</summary>
    private async Task<T?> FindAsync<T>(string path, string operation, CancellationToken cancellationToken)
        where T : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        return await SendAsync<T>(request, operation, allowNotFound: true, cancellationToken);
    }

    private async Task<T> PostAsync<T>(string path, object body, string operation,
        CancellationToken cancellationToken) where T : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(body, body.GetType(), options: Json)
        };
        return await SendAsync<T>(request, operation, allowNotFound: false, cancellationToken)
            ?? throw new BillingGatewayException();
    }

    // Request paths carry customer references (personal data), so logs name the operation instead.
    private async Task<T?> SendAsync<T>(HttpRequestMessage request, string operation, bool allowNotFound,
        CancellationToken cancellationToken) where T : class
    {
        try
        {
            using var response = await _client.SendAsync(request, cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken);
            }

            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            var status = (int)response.StatusCode;

            if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                var errors = ParseErrors(await response.Content.ReadAsStringAsync(cancellationToken));
                _logger.LogWarning("Maxio rejected '{Operation}': {Errors}", operation, string.Join(" ", errors));
                throw new BillingRequestRejectedException(errors);
            }

            if (response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.Conflict
                    or HttpStatusCode.TooManyRequests || status >= 500)
            {
                _logger.LogWarning("Maxio could not complete '{Operation}': HTTP {Status}", operation, status);
                throw new BillingUnavailableException();
            }

            _logger.LogError(
                "Maxio refused '{Operation}': HTTP {Status}. Check the Maxio API key, site and product family settings.",
                operation, status);
            throw new BillingGatewayException();
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Maxio could not be reached for '{Operation}'", operation);
            throw new BillingUnavailableException(ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio timed out on '{Operation}'", operation);
            throw new BillingUnavailableException(ex);
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Maxio returned an unreadable response to '{Operation}'", operation);
            throw new BillingGatewayException(ex);
        }
    }

    /// <summary>
    /// Maxio reports validation errors as {"errors": [..]}, {"errors": "..."} or {"errors": {field: ..}}.
    /// </summary>
    internal static IReadOnlyList<string> ParseErrors(string body)
    {
        var messages = new List<string>();
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("errors", out var errors))
            {
                Collect(errors, field: null, messages);
            }
        }
        catch (JsonException)
        {
            // Not JSON, so there is nothing trustworthy to pass on.
        }

        return messages;

        static void Collect(JsonElement element, string? field, List<string> into)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String:
                    into.Add(field is null ? element.GetString()! : $"{field}: {element.GetString()}");
                    break;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray())
                    {
                        Collect(item, field, into);
                    }

                    break;
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject())
                    {
                        Collect(property.Value, property.Name, into);
                    }

                    break;
            }
        }
    }

    private static BillingCustomer ToCustomer(MaxioCustomerResponse response)
    {
        var customer = response.Customer;
        if (customer?.Id is null)
        {
            throw new BillingGatewayException();
        }

        return new BillingCustomer(customer.Id.Value, customer.Reference ?? string.Empty);
    }

    private static CustomerSubscription ToSubscription(MaxioSubscriptionResponse response)
    {
        var subscription = response.Subscription;
        if (subscription?.Id is null || subscription.State is null || subscription.Customer?.Id is null)
        {
            throw new BillingGatewayException();
        }

        var product = subscription.Product;
        return new CustomerSubscription
        {
            Id = subscription.Id.Value,
            CustomerId = subscription.Customer.Id.Value,
            State = subscription.State,
            Reference = subscription.Reference,
            PlanHandle = product?.Handle ?? string.Empty,
            PlanName = product?.Name ?? string.Empty,
            // What this subscriber pays, which can differ from the plan's current list price.
            PriceInCents = subscription.ProductPriceInCents ?? product?.PriceInCents ?? 0,
            Currency = subscription.Currency ?? string.Empty,
            Interval = product?.Interval ?? 1,
            IntervalUnit = product?.IntervalUnit ?? "month",
            PaymentCollectionMethod = subscription.PaymentCollectionMethod,
            NextAssessmentAt = subscription.NextAssessmentAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false,
            CreatedAt = subscription.CreatedAt
        };
    }
}
