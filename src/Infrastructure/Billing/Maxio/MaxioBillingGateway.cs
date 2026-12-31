using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Maxio Advanced Billing over HTTP, written against the OpenAPI specification in maxio-spec/.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    // We never capture cards, so Maxio must invoice the shopper. With the default ("automatic") it refuses
    // to create a paid subscription that has no payment method on file.
    private const string CollectionMethod = "remittance";

    // The largest page the specification allows.
    private const int PageSize = 200;

    private readonly HttpClient _httpClient;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient httpClient, IOptions<MaxioSettings> settings, ILogger<MaxioBillingGateway> logger)
    {
        _httpClient = httpClient;
        _settings = settings.Value;
        _logger = logger;
    }

    // operationId: listProductsForProductFamily
    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var family = Uri.EscapeDataString(_settings.ProductFamilyHandle!.Trim());
        var plans = new List<SubscriptionPlan>();

        for (var page = 1; ; page++)
        {
            var products = await SendAsync<List<ProductResponse>>("listProductsForProductFamily", HttpMethod.Get,
                $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}",
                body: null, cancellationToken)
                ?? throw new BillingException(BillingErrorKind.Misconfigured,
                    $"The product family '{_settings.ProductFamilyHandle}' does not exist on the Maxio site.");

            plans.AddRange(products
                .Select(p => p.Product)
                .Where(p => p is { ArchivedAt: null } && !string.IsNullOrEmpty(p.Handle))
                .Select(p => ToPlan(p!)));

            if (products.Count < PageSize)
            {
                return plans.OrderBy(p => p.PriceInCents).ThenBy(p => p.Handle, StringComparer.Ordinal).ToList();
            }
        }
    }

    // operationId: readProductByHandle
    public async Task<SubscriptionPlan?> FindPlanAsync(string planHandle, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var response = await SendAsync<ProductResponse>("readProductByHandle", HttpMethod.Get,
            $"products/handle/{Uri.EscapeDataString(planHandle)}.json", body: null, cancellationToken);

        // The lookup is site wide; only products of the configured family are on sale here.
        var product = response?.Product;
        return product is { ArchivedAt: null } && !string.IsNullOrEmpty(product.Handle) && IsInCatalog(product)
            ? ToPlan(product)
            : null;
    }

    // operationId: readCustomerByReference
    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var response = await SendAsync<CustomerResponse>("readCustomerByReference", HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", body: null, cancellationToken);

        return response == null ? null : ToCustomer(response, reference);
    }

    // operationId: createCustomer
    public async Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var request = new CreateCustomerRequest(new CreateCustomerContract(
            subscriber.FirstName, subscriber.LastName, subscriber.Email, subscriber.Reference));

        var response = await SendAsync<CustomerResponse>("createCustomer", HttpMethod.Post,
            "customers.json", request, cancellationToken);

        return ToCustomer(Required(response, "createCustomer"), subscriber.Reference);
    }

    // operationId: listCustomerSubscriptions
    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var response = await SendAsync<List<SubscriptionResponse>>("listCustomerSubscriptions", HttpMethod.Get,
            $"customers/{customerId}/subscriptions.json", body: null, cancellationToken);

        return Required(response, "listCustomerSubscriptions")
            .Where(s => s.Subscription != null)
            .Select(s => ToSubscription(s.Subscription!))
            .ToList();
    }

    // operationId: findSubscription
    public async Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var response = await SendAsync<SubscriptionResponse>("findSubscription", HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", body: null, cancellationToken);

        return response?.Subscription == null ? null : ToSubscription(response.Subscription);
    }

    // operationId: createSubscription
    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var request = new CreateSubscriptionRequest(new CreateSubscriptionContract(
            planHandle, customerId, reference, CollectionMethod));

        var response = await SendAsync<SubscriptionResponse>("createSubscription", HttpMethod.Post,
            "subscriptions.json", request, cancellationToken);

        return ToSubscription(Required(response, "createSubscription").Subscription
            ?? throw Unexpected("createSubscription"));
    }

    private void EnsureConfigured()
    {
        var errors = _settings.GetConfigurationErrors();
        if (errors.Count > 0)
        {
            throw new BillingException(BillingErrorKind.Misconfigured, string.Join(" ", errors));
        }
    }

    /// <returns>The response body, or null when a GET answers 404.</returns>
    private async Task<T?> SendAsync<T>(string operation, HttpMethod method, string path, object? body,
        CancellationToken cancellationToken) where T : class
    {
        using var request = new HttpRequestMessage(method, path);
        // securitySchemes.BasicAuth: the API key is the user name and the password is "x".
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_settings.ApiKey!.Trim()}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body != null)
        {
            request.Content = JsonContent.Create(body, body.GetType());
        }

        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            // Paths carry shopper references (e-mail addresses), so only the operation is logged.
            _logger.LogInformation("Maxio {Operation} returned {StatusCode}", operation, (int)response.StatusCode);

            if (response.StatusCode == HttpStatusCode.NotFound && method == HttpMethod.Get)
            {
                return null;
            }
            if (!response.IsSuccessStatusCode)
            {
                throw await ToExceptionAsync(operation, response, cancellationToken);
            }

            return await response.Content.ReadFromJsonAsync<T>(cancellationToken: cancellationToken)
                ?? throw Unexpected(operation);
        }
        catch (HttpRequestException ex)
        {
            throw new BillingException(BillingErrorKind.Unavailable, $"Maxio {operation} could not be reached.", ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingException(BillingErrorKind.Unavailable, $"Maxio {operation} timed out.", ex);
        }
        catch (JsonException ex)
        {
            throw new BillingException(BillingErrorKind.Unexpected, $"Maxio {operation} returned an unreadable response.", ex);
        }
    }

    private static async Task<BillingException> ToExceptionAsync(string operation, HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var status = (int)response.StatusCode;
        switch (response.StatusCode)
        {
            case HttpStatusCode.UnprocessableEntity:
                var errors = ReadErrors(await response.Content.ReadAsStringAsync(cancellationToken));
                return new BillingException(BillingErrorKind.Rejected,
                    errors.Count > 0 ? string.Join(" ", errors) : "The billing system rejected the request.");
            case HttpStatusCode.Unauthorized:
            case HttpStatusCode.Forbidden:
                return new BillingException(BillingErrorKind.Misconfigured,
                    $"Maxio {operation} was refused ({status}). Check Maxio:ApiKey and the site.");
            case HttpStatusCode.TooManyRequests:
            case HttpStatusCode.RequestTimeout:
                return new BillingException(BillingErrorKind.Unavailable, $"Maxio {operation} was throttled ({status}).");
            default:
                return new BillingException(status >= 500 ? BillingErrorKind.Unavailable : BillingErrorKind.Unexpected,
                    $"Maxio {operation} failed ({status}).");
        }
    }

    // Error-List-Response has "errors" as a list; Customer-Error-Response may instead send an object.
    private static IReadOnlyList<string> ReadErrors(string body)
    {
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
                JsonValueKind.Array => errors.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.String)
                    .Select(e => e.GetString()!)
                    .ToList(),
                JsonValueKind.Object => errors.EnumerateObject()
                    .Select(p => $"{p.Name}: {p.Value}")
                    .ToList(),
                _ => Array.Empty<string>()
            };
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private static T Required<T>(T? response, string operation) where T : class =>
        response ?? throw Unexpected(operation);

    private static BillingException Unexpected(string operation) =>
        new(BillingErrorKind.Unexpected, $"Maxio {operation} returned an unexpected response.");

    private static BillingCustomer ToCustomer(CustomerResponse response, string reference)
    {
        if (response.Customer is not { Id: > 0 } customer)
        {
            throw Unexpected("customer");
        }
        return new BillingCustomer(customer.Id, customer.Reference ?? reference);
    }

    private bool IsInCatalog(ProductContract? product) =>
        string.Equals(product?.ProductFamily?.Handle, _settings.ProductFamilyHandle?.Trim(), StringComparison.OrdinalIgnoreCase);

    private static SubscriptionPlan ToPlan(ProductContract product) => new(
        product.Handle!,
        product.Name ?? product.Handle!,
        string.IsNullOrWhiteSpace(product.Description) ? null : product.Description,
        product.PriceInCents,
        product.Interval,
        product.IntervalUnit ?? string.Empty,
        product.RequireCreditCard,
        product.InitialChargeInCents,
        product.TrialInterval,
        product.TrialIntervalUnit);

    private CustomerSubscription ToSubscription(SubscriptionContract subscription)
    {
        if (subscription.Id <= 0 || string.IsNullOrEmpty(subscription.State))
        {
            throw Unexpected("subscription");
        }

        var result = new CustomerSubscription(
            subscription.Id,
            subscription.Reference,
            subscription.State,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            IsInCatalog(subscription.Product),
            subscription.ProductPriceInCents,
            subscription.Currency,
            subscription.Product?.Interval,
            subscription.Product?.IntervalUnit,
            NextBillingAt: null,
            subscription.CreatedAt,
            subscription.CancelAtEndOfPeriod ?? false,
            subscription.PaymentCollectionMethod);

        // Nothing more is billed once a subscription has ended or is set to end with this period.
        return result.HasEnded || result.CancelAtEndOfPeriod
            ? result
            : result with { NextBillingAt = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt };
    }
}
