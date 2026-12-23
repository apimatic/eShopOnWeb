using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// <see cref="ISubscriptionBillingGateway"/> backed by the Maxio Advanced Billing REST API.
/// </summary>
/// <remarks>
/// Endpoints used (see https://developers.maxio.com/http/advanced-billing-api):
/// <list type="bullet">
/// <item><c>GET /product_families/handle:{handle}/products.json</c> - List Products for Product Family</item>
/// <item><c>GET /customers/lookup.json?reference=</c> - Read Customer by Reference</item>
/// <item><c>POST /customers.json</c> - Create Customer</item>
/// <item><c>GET /customers/{id}/subscriptions.json</c> - List Customer Subscriptions</item>
/// <item><c>GET /subscriptions/lookup.json?reference=</c> - Find Subscription</item>
/// <item><c>POST /subscriptions.json</c> - Create Subscription</item>
/// </list>
/// The <see cref="HttpClient"/> arrives configured with the site's base address, credentials and the
/// resilience pipeline; see <see cref="MaxioServiceCollectionExtensions"/>.
/// </remarks>
public sealed class MaxioBillingGateway : ISubscriptionBillingGateway
{
    public const string HttpClientName = "Maxio";

    // Shoppers subscribe without entering a card, so subscriptions are invoice-billed: Maxio issues
    // an invoice each period instead of charging a stored payment method. With the default
    // ("automatic") Maxio refuses a signup to a priced plan when no payment method is on file.
    // Maxio does not apply a product's "require credit card" option to invoice-billed signups.
    private const string InvoiceCollectionMethod = "remittance";

    // Maxio caps per_page at 200.
    private const int PageSize = 200;
    private const int MaxPages = 25;

    private static readonly JsonSerializerOptions _json = new();

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioBillingGateway> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle!.Trim());

        var plans = new List<SubscriptionPlan>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var path = string.Create(CultureInfo.InvariantCulture,
                $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}");

            var products = await SendAsync<List<MaxioProductEnvelope>>(HttpMethod.Get, path, body: null, "list products", cancellationToken);
            if (products is null)
            {
                // The site answered, but it has no such product family: a configuration error, not
                // something the shopper can act on.
                _logger.LogError("Maxio has no product family with the handle configured in {Setting}.",
                    $"{MaxioOptions.SectionName}:{nameof(MaxioOptions.ProductFamilyHandle)}");
                throw new BillingUnavailableException("The subscription catalog is not available.");
            }

            plans.AddRange(products
                .Select(envelope => envelope.Product)
                .Where(product => product is { ArchivedAt: null } && !string.IsNullOrWhiteSpace(product.Handle))
                .Select(product => ToPlan(product!)));

            if (products.Count < PageSize)
            {
                break;
            }
        }

        return plans
            .OrderBy(plan => plan.PriceInCents)
            .ThenBy(plan => plan.Handle, StringComparer.Ordinal)
            .ToList();
    }

    public async Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";

        var envelope = await SendAsync<MaxioCustomerEnvelope>(HttpMethod.Get, path, body: null, "look up customer", cancellationToken);
        return envelope is null ? null : ToCustomer(envelope.Customer, "look up customer");
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var body = new MaxioCreateCustomerRequest
        {
            Customer = new MaxioCreateCustomer
            {
                FirstName = customer.FirstName,
                LastName = customer.LastName,
                Email = customer.Email,
                Reference = customer.Reference
            }
        };

        var envelope = await SendAsync<MaxioCustomerEnvelope>(HttpMethod.Post, "customers.json", body, "create customer", cancellationToken);
        return ToCustomer(envelope?.Customer, "create customer");
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var path = string.Create(CultureInfo.InvariantCulture, $"customers/{customerId}/subscriptions.json");

        var envelopes = await SendAsync<List<MaxioSubscriptionEnvelope>>(HttpMethod.Get, path, body: null, "list customer subscriptions", cancellationToken)
            ?? throw Unexpected("list customer subscriptions", "the customer no longer exists");

        return envelopes
            .Where(envelope => envelope.Subscription is not null)
            .Select(envelope => ToSubscription(envelope.Subscription, "list customer subscriptions"))
            .ToList();
    }

    public async Task<CustomerSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";

        var envelope = await SendAsync<MaxioSubscriptionEnvelope>(HttpMethod.Get, path, body: null, "look up subscription", cancellationToken);
        return envelope is null ? null : ToSubscription(envelope.Subscription, "look up subscription");
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(NewSubscription subscription, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var body = new MaxioCreateSubscriptionRequest
        {
            Subscription = new MaxioCreateSubscription
            {
                ProductHandle = subscription.PlanHandle,
                CustomerId = subscription.CustomerId,
                Reference = subscription.Reference,
                PaymentCollectionMethod = InvoiceCollectionMethod
            }
        };

        var envelope = await SendAsync<MaxioSubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json", body, "create subscription", cancellationToken);
        return ToSubscription(envelope?.Subscription, "create subscription");
    }

    /// <summary>
    /// Sends one API call. Returns the decoded body, or null when Maxio answers 404 Not Found.
    /// </summary>
    private async Task<T?> SendAsync<T>(HttpMethod method, string relativePath, object? body, string operation, CancellationToken cancellationToken)
        where T : class
    {
        using var request = new HttpRequestMessage(method, new Uri(_httpClient.BaseAddress!, relativePath));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: _json);
        }

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The caller gave up; that is not a billing failure.
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or ExecutionRejectedException)
        {
            // Connection failure, timeout, open circuit or a full request queue. For a write the
            // outcome is unknown, which is why creates carry a unique reference.
            _logger.LogWarning(ex, "Maxio call '{Operation}' failed before a response was received.", operation);
            throw new BillingUnavailableException("The billing service could not be reached.", ex);
        }

        using (response)
        {
            if (response.IsSuccessStatusCode)
            {
                try
                {
                    return await response.Content.ReadFromJsonAsync<T>(_json, cancellationToken)
                        ?? throw Unexpected(operation, "the response body was empty");
                }
                catch (Exception ex) when (ex is JsonException or NotSupportedException)
                {
                    // Not JSON, or JSON of another shape than the API reference describes.
                    throw Unexpected(operation, "the response body could not be read", ex);
                }
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            var errorBody = await ReadErrorBodyAsync(response, cancellationToken);

            if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                var errors = ParseErrors(errorBody);
                _logger.LogInformation("Maxio rejected '{Operation}': {Errors}", operation, string.Join(" | ", errors));
                throw new BillingRequestRejectedException(errors);
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                _logger.LogError("Maxio refused the configured credentials for '{Operation}' (HTTP {StatusCode}). Check {Setting}.",
                    operation, (int)response.StatusCode, $"{MaxioOptions.SectionName}:{nameof(MaxioOptions.ApiKey)}");
            }
            else
            {
                _logger.LogWarning("Maxio call '{Operation}' returned HTTP {StatusCode}: {Body}",
                    operation, (int)response.StatusCode, errorBody);
            }

            throw new BillingUnavailableException("The billing service is temporarily unavailable.");
        }
    }

    private void EnsureConfigured()
    {
        var problems = _options.GetConfigurationProblems();
        if (problems.Count == 0)
        {
            return;
        }

        _logger.LogError("Subscription billing is not configured: {Problems}", string.Join(" ", problems));
        throw new BillingUnavailableException("Subscription billing is not configured.");
    }

    private BillingUnavailableException Unexpected(string operation, string detail, Exception? innerException = null)
    {
        _logger.LogError(innerException, "Maxio call '{Operation}' returned an unexpected response: {Detail}.", operation, detail);
        return new BillingUnavailableException("The billing service returned an unexpected response.", innerException);
    }

    private static async Task<string> ReadErrorBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        const int maxLength = 2048;
        try
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            return body.Length <= maxLength ? body : body[..maxLength];
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// Extracts the messages from a 422 body. Maxio documents <c>{"errors": ["...", ...]}</c>; some
    /// endpoints return <c>errors</c> as an object of field -> message(s) instead.
    /// </summary>
    private static IReadOnlyList<string> ParseErrors(string body)
    {
        var errors = new List<string>();
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("errors", out var element))
            {
                Collect(element, errors);
            }
        }
        catch (JsonException)
        {
            // Fall through to the generic message.
        }

        if (errors.Count == 0)
        {
            errors.Add("The billing provider rejected the request.");
        }

        return errors;

        static void Collect(JsonElement element, List<string> target)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String:
                    var message = element.GetString();
                    if (!string.IsNullOrWhiteSpace(message))
                    {
                        target.Add(message);
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray())
                    {
                        Collect(item, target);
                    }
                    break;
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject())
                    {
                        Collect(property.Value, target);
                    }
                    break;
            }
        }
    }

    private static SubscriptionPlan ToPlan(MaxioProduct product)
    {
        return new SubscriptionPlan
        {
            Id = product.Id ?? 0,
            Handle = product.Handle!,
            Name = string.IsNullOrWhiteSpace(product.Name) ? product.Handle! : product.Name,
            Description = product.Description,
            PriceInCents = product.PriceInCents ?? 0,
            Interval = product.Interval ?? 0,
            IntervalUnit = product.IntervalUnit ?? string.Empty,
            InitialChargeInCents = product.InitialChargeInCents,
            TrialPriceInCents = product.TrialPriceInCents,
            TrialInterval = product.TrialInterval,
            TrialIntervalUnit = product.TrialIntervalUnit
        };
    }

    private BillingCustomer ToCustomer(MaxioCustomer? customer, string operation)
    {
        if (customer?.Id is not { } id)
        {
            throw Unexpected(operation, "the response did not contain a customer id");
        }

        return new BillingCustomer(id, customer.Reference);
    }

    private CustomerSubscription ToSubscription(MaxioSubscription? subscription, string operation)
    {
        if (subscription?.Id is not { } id || string.IsNullOrWhiteSpace(subscription.State))
        {
            throw Unexpected(operation, "the response did not contain a subscription id and state");
        }

        var product = subscription.Product;
        return new CustomerSubscription
        {
            Id = id,
            State = subscription.State,
            Reference = subscription.Reference,
            CustomerId = subscription.Customer?.Id,
            PlanHandle = product?.Handle,
            PlanName = product?.Name,
            // product_price_in_cents is what this subscription is actually billed; it can differ from
            // the plan's current list price when the plan was repriced after signup.
            PriceInCents = subscription.ProductPriceInCents ?? product?.PriceInCents,
            Currency = subscription.Currency,
            Interval = product?.Interval,
            IntervalUnit = product?.IntervalUnit,
            NextBillingAt = subscription.NextAssessmentAt,
            CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            ActivatedAt = subscription.ActivatedAt,
            CreatedAt = subscription.CreatedAt,
            CanceledAt = subscription.CanceledAt,
            PaymentCollectionMethod = subscription.PaymentCollectionMethod
        };
    }
}
