using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioBilling : ISubscriptionBilling
{
    private static readonly JsonSerializerOptions WireJson = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private const int PageSize = 200;
    private readonly HttpClient _http;
    private readonly ILogger<MaxioBilling> _logger;
    private readonly string? _family;
    private readonly AuthenticationHeaderValue? _authorization;

    public MaxioBilling(HttpClient http, IOptions<MaxioSettings> options, ILogger<MaxioBilling> logger)
    {
        _http = http;
        _logger = logger;
        var settings = options.Value;
        _family = settings.ProductFamilyHandle;
        _http.BaseAddress = settings.ResolveBaseAddress();
        if (!string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            _authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes(settings.ApiKey + ":X")));
        }
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var site = await SendAsync<MaxioSiteResponse>(HttpMethod.Get, "site.json", cancellationToken);
        var currency = Required(site?.Site?.Currency);
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; ; page++)
        {
            var path = FormattableString.Invariant($"product_families/handle:{Escape(_family!)}/products.json?page={page}&per_page={PageSize}&include_archived=false");
            var products = await SendAsync<MaxioProductResponse[]>(HttpMethod.Get, path, cancellationToken);
            foreach (var item in products!)
            {
                if (IsAvailable(item.Product))
                {
                    var product = item.Product!;
                    plans.Add(new SubscriptionPlan(product.Handle!, Required(product.Name), Amount(product.PriceInCents),
                        currency, product.Interval is > 0 ? product.Interval.Value : throw BadGateway(), Required(product.IntervalUnit)));
                }
            }
            if (products!.Length < PageSize)
            {
                return plans;
            }
        }
    }

    public async Task<SubscriptionEnrollment?> SubscribeAsync(BillingShopper shopper, string planHandle, CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var customerReference = CustomerReference(shopper.Id);
        var subscriptionReference = SubscriptionReference(customerReference, _family!, planHandle);
        var existing = await FindSubscriptionAsync(subscriptionReference, cancellationToken);
        if (existing is not null)
        {
            return await ConfirmEnrollmentAsync(existing, customerReference, subscriptionReference, false, cancellationToken);
        }

        var result = await SendAsync<MaxioProductResponse>(HttpMethod.Get,
            $"products/handle/{Escape(planHandle)}.json", cancellationToken, allowNotFound: true);
        var product = result?.Product;
        if (!IsAvailable(product) || product!.Handle != planHandle)
        {
            return null;
        }

        var customer = await EnsureCustomerAsync(shopper, customerReference, cancellationToken);
        var request = new
        {
            subscription = new
            {
                product_id = product.Id,
                customer_id = customer.Id,
                reference = subscriptionReference,
                // Card-free paid signup uses Relationship Invoicing, not automatic collection.
                payment_collection_method = "remittance"
            }
        };
        try
        {
            var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Post, "subscriptions.json", cancellationToken, request);
            var created = response?.Subscription ?? throw BadGateway();
            if (created.Reference != subscriptionReference) throw BadGateway();
            return await ConfirmEnrollmentAsync(created, customerReference, subscriptionReference, true, cancellationToken);
        }
        catch (SubscriptionBillingException original)
        {
            // Maxio enforces unique references, including on concurrent POSTs. A lookup also
            // reconciles a write whose response was lost; never blindly retry a POST.
            var recovered = await TryReconcileAsync(() => FindSubscriptionAsync(subscriptionReference, cancellationToken));
            if (recovered is null) throw;
            _logger.LogDebug("Reconciled a Maxio enrollment after {Failure}", original.Failure);
            return await ConfirmEnrollmentAsync(recovered, customerReference, subscriptionReference, false, cancellationToken);
        }
    }

    private async Task<SubscriptionEnrollment> ConfirmEnrollmentAsync(MaxioSubscription value, string customerReference,
        string subscriptionReference, bool created, CancellationToken cancellationToken)
    {
        var subscription = ConfirmOwnership(value, customerReference);
        // A concurrent lookup can observe Maxio's transient signup state before the first POST finishes.
        for (var delay = 150; subscription.State == "pending" && delay <= 1200; delay *= 2)
        {
            await Task.Delay(delay, cancellationToken);
            var latest = await TryReconcileAsync(() => FindSubscriptionAsync(subscriptionReference, cancellationToken));
            if (latest is null) break;
            subscription = ConfirmOwnership(latest, customerReference);
        }
        return new SubscriptionEnrollment(subscription, created);
    }

    public async Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var customerReference = CustomerReference(userId);
        var customer = await FindCustomerAsync(customerReference, cancellationToken);
        if (customer is null) return Array.Empty<ShopperSubscription>();

        var path = $"customers/{customer.Id.ToString(CultureInfo.InvariantCulture)}/subscriptions.json";
        var results = await SendAsync<MaxioSubscriptionResponse[]>(HttpMethod.Get, path, cancellationToken);
        return results!.Select(x => x.Subscription ?? throw BadGateway())
            .Where(x => x.Product?.ProductFamily?.Handle == _family)
            .Select(x => ConfirmOwnership(x, customerReference))
            .ToArray();
    }

    private bool IsAvailable(MaxioProduct? product) => product is { Id: > 0, ArchivedAt: null, RequireCreditCard: false }
        && !string.IsNullOrWhiteSpace(product.Handle) && product.ProductFamily?.Handle == _family;

    private async Task<MaxioCustomer> EnsureCustomerAsync(BillingShopper shopper, string reference, CancellationToken cancellationToken)
    {
        var existing = await FindCustomerAsync(reference, cancellationToken);
        if (existing is not null) return existing;

        // Identity has no given/family name fields; avoid inventing a personal name from the email.
        var request = new { customer = new { first_name = "eShop", last_name = "Shopper", email = shopper.Email, reference } };
        try
        {
            var created = await SendAsync<MaxioCustomerResponse>(HttpMethod.Post, "customers.json", cancellationToken, request);
            return CheckCustomer(created?.Customer, reference);
        }
        catch (SubscriptionBillingException)
        {
            var recovered = await TryReconcileAsync(() => FindCustomerAsync(reference, cancellationToken));
            if (recovered is null) throw;
            return recovered;
        }
    }

    private async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Get,
            $"customers/lookup.json?reference={Escape(reference)}", cancellationToken, allowNotFound: true);
        return response is null ? null : CheckCustomer(response.Customer, reference);
    }

    private async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Escape(reference)}", cancellationToken, allowNotFound: true);
        if (response is null) return null;
        return response.Subscription?.Reference == reference ? response.Subscription : throw BadGateway();
    }

    private ShopperSubscription ConfirmOwnership(MaxioSubscription subscription, string customerReference)
    {
        CheckCustomer(subscription.Customer, customerReference);
        var product = subscription.Product;
        if (subscription.Id <= 0 || product is null || product.ProductFamily?.Handle != _family) throw BadGateway();
        return new ShopperSubscription(subscription.Id, Required(product.Handle), Required(product.Name),
            Amount(subscription.ProductPriceInCents), Required(subscription.Currency), Required(subscription.State), subscription.NextAssessmentAt);
    }

    private static MaxioCustomer CheckCustomer(MaxioCustomer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference ? customer : throw BadGateway();

    private async Task<T?> TryReconcileAsync<T>(Func<Task<T?>> lookup) where T : class
    {
        try { return await lookup(); }
        catch (SubscriptionBillingException) { return null; } // Preserve the original write failure.
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, CancellationToken cancellationToken,
        object? payload = null, bool allowNotFound = false) where T : class
    {
        try
        {
            // Treat an override's entire path as the API prefix, with or without a trailing slash.
            var address = new Uri(_http.BaseAddress!.AbsoluteUri.TrimEnd('/') + "/" + path);
            using var request = new HttpRequestMessage(method, address);
            request.Headers.Authorization = _authorization;
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (payload is not null) request.Content = JsonContent.Create(payload, options: WireJson);
            using var response = await _http.SendAsync(request, cancellationToken);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
            {
                // Do not log or expose provider bodies; they may contain billing details or PII.
                _logger.LogWarning("Maxio {Method} returned HTTP {StatusCode}", method, (int)response.StatusCode);
                throw new SubscriptionBillingException(response.StatusCode switch
                {
                    HttpStatusCode.UnprocessableEntity when method == HttpMethod.Post => BillingFailure.Rejected,
                    HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => BillingFailure.Unavailable,
                    HttpStatusCode.GatewayTimeout => BillingFailure.Timeout,
                    _ => BillingFailure.BadGateway
                });
            }
            return await response.Content.ReadFromJsonAsync<T>(WireJson, cancellationToken) ?? throw BadGateway();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio {Method} timed out", method);
            throw new SubscriptionBillingException(BillingFailure.Timeout);
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or System.IO.IOException)
        {
            _logger.LogWarning("Maxio {Method} failed with {FailureType}", method, exception.GetType().Name);
            throw BadGateway();
        }
    }

    private void EnsureConfigured()
    {
        if (_http.BaseAddress is null || _authorization is null || string.IsNullOrWhiteSpace(_family))
            throw new SubscriptionBillingException(BillingFailure.Unavailable);
    }

    private static string CustomerReference(string userId) => $"eshop-c-{Hash(userId)}";
    private static string SubscriptionReference(string customer, string family, string handle) =>
        $"eshop-s-{Hash(JsonSerializer.Serialize(new[] { customer, family, handle }))}";
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private static string Escape(string value) => Uri.EscapeDataString(value);
    private static string Required(string? value) => !string.IsNullOrWhiteSpace(value) ? value : throw BadGateway();
    private static long Amount(long? cents) => cents is >= 0 ? cents.Value : throw BadGateway();
    private static SubscriptionBillingException BadGateway() => new(BillingFailure.BadGateway);
}
