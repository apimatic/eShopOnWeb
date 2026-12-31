using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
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
/// Maxio Advanced Billing client, built to the OpenAPI specification in maxio-spec/.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    /// <summary>
    /// Subscriptions are invoiced rather than charged automatically: the shopper supplies no
    /// payment method, and Maxio refuses an automatic signup with a balance and nothing on file.
    /// </summary>
    private const string CollectionMethod = "remittance";

    private const int PageSize = 200;
    private const int MaxPages = 50;

    private readonly HttpClient _httpClient;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient httpClient, IOptions<MaxioSettings> settings,
        ILogger<MaxioBillingGateway> logger)
    {
        _httpClient = httpClient;
        _settings = settings.Value;
        _logger = logger;
    }

    // GET /product_families/{product_family_id}/products.json (listProductsForProductFamily)
    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var family = Uri.EscapeDataString(_settings.GetProductFamilyHandle());
        var plans = new List<SubscriptionPlan>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var path = string.Create(CultureInfo.InvariantCulture,
                $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}&include_archived=false");

            var products = await SendAsync<List<ProductEnvelope>>(HttpMethod.Get, path, "listProductsForProductFamily",
                body: null, cancellationToken);
            if (products is null)
            {
                _logger.LogError("Maxio has no product family with the handle set in {Key}",
                    $"{MaxioSettings.SectionName}:{nameof(MaxioSettings.ProductFamilyHandle)}");
                throw new BillingConfigurationException("The configured Maxio product family was not found.");
            }

            // A plan without a handle cannot be referred to, so it cannot be offered.
            plans.AddRange(products
                .Select(envelope => envelope.Product)
                .Where(product => product is { ArchivedAt: null } && !string.IsNullOrEmpty(product.Handle))
                .Select(product => ToPlan(product!)));

            if (products.Count < PageSize)
            {
                break;
            }
        }

        return plans;
    }

    // GET /customers/lookup.json (readCustomerByReference)
    public async Task<int?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken)
    {
        var envelope = await SendAsync<CustomerEnvelope>(HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", "readCustomerByReference",
            body: null, cancellationToken);

        return envelope is null ? null : envelope.Customer?.Id ?? throw Malformed("readCustomerByReference");
    }

    // POST /customers.json (createCustomer)
    public async Task<int> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var request = new CreateCustomerRequestContract(new CreateCustomerContract(
            subscriber.FirstName, subscriber.LastName, subscriber.Email, subscriber.Reference));

        var envelope = await SendAsync<CustomerEnvelope>(HttpMethod.Post, "customers.json", "createCustomer",
            request, cancellationToken);

        return envelope?.Customer?.Id ?? throw Malformed("createCustomer");
    }

    // GET /customers/{customer_id}/subscriptions.json (listCustomerSubscriptions)
    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId,
        CancellationToken cancellationToken)
    {
        var path = string.Create(CultureInfo.InvariantCulture, $"customers/{customerId}/subscriptions.json");

        var envelopes = await SendAsync<List<SubscriptionEnvelope>>(HttpMethod.Get, path, "listCustomerSubscriptions",
            body: null, cancellationToken) ?? throw Malformed("listCustomerSubscriptions");

        return envelopes
            .Select(envelope => ToSubscription(envelope.Subscription, "listCustomerSubscriptions"))
            .ToList();
    }

    // POST /subscriptions.json (createSubscription)
    public async Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, string planHandle,
        string subscriptionReference, CancellationToken cancellationToken)
    {
        var request = new CreateSubscriptionRequestContract(new CreateSubscriptionContract(
            planHandle, customerId, subscriptionReference, CollectionMethod));

        var envelope = await SendAsync<SubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json",
            "createSubscription", request, cancellationToken);

        return ToSubscription(envelope?.Subscription, "createSubscription");
    }

    /// <returns>The response body, or null when a read finds nothing (HTTP 404).</returns>
    private async Task<T?> SendAsync<T>(HttpMethod method, string path, string operation, object? body,
        CancellationToken cancellationToken) where T : class
    {
        using var request = new HttpRequestMessage(method, new Uri(_settings.GetBaseAddress(), path));

        // BasicAuth security scheme: the API key is the user name and "x" the password.
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_settings.GetApiKey()}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

        var timer = Stopwatch.StartNew();
        HttpStatusCode status;
        string content;
        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            status = response.StatusCode;
            content = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogWarning(ex, "Maxio {Operation} got no response after {Elapsed} ms", operation,
                timer.ElapsedMilliseconds);
            throw new BillingUnavailableException("The billing system could not be reached.", ex);
        }

        // The path is not logged: lookups carry the shopper's reference.
        _logger.LogInformation("Maxio {Operation} returned {StatusCode} in {Elapsed} ms", operation, (int)status,
            timer.ElapsedMilliseconds);

        if (status == HttpStatusCode.NotFound && method == HttpMethod.Get)
        {
            return null;
        }

        if ((int)status is < 200 or > 299)
        {
            throw ToException(status, content, operation);
        }

        try
        {
            return JsonSerializer.Deserialize<T>(content) ?? throw Malformed(operation);
        }
        catch (JsonException ex)
        {
            throw Malformed(operation, ex);
        }
    }

    private BillingException ToException(HttpStatusCode status, string content, string operation)
    {
        if (status == HttpStatusCode.UnprocessableEntity)
        {
            var errors = ReadErrors(content);
            _logger.LogWarning("Maxio {Operation} rejected the request: {Errors}", operation, string.Join(" ", errors));
            return new BillingRejectedException(errors);
        }

        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
        {
            _logger.LogError("Maxio {Operation} returned {StatusCode}; check the Maxio configuration section",
                operation, (int)status);
            return new BillingConfigurationException("Maxio refused the configured credentials or address.");
        }

        if (status == HttpStatusCode.TooManyRequests || (int)status >= 500)
        {
            return new BillingUnavailableException($"The billing system returned {(int)status}.");
        }

        return new BillingException($"The billing system returned an unexpected status {(int)status}.");
    }

    // The specification's error models put "errors" as a list of strings, a map of strings, or a string.
    private static IReadOnlyList<string> ReadErrors(string content)
    {
        try
        {
            using var document = JsonDocument.Parse(content);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("errors", out var errors))
            {
                return Array.Empty<string>();
            }

            return errors.ValueKind switch
            {
                JsonValueKind.Array => errors.EnumerateArray().Select(item => item.ToString()).ToList(),
                JsonValueKind.Object => errors.EnumerateObject().Select(p => $"{p.Name}: {p.Value}").ToList(),
                JsonValueKind.String => new[] { errors.GetString()! },
                _ => Array.Empty<string>()
            };
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private static BillingException Malformed(string operation, Exception? inner = null) =>
        new BillingUnavailableException($"The billing system sent an unreadable response to {operation}.", inner);

    private static SubscriptionPlan ToPlan(ProductContract product) => new()
    {
        Handle = product.Handle!,
        Name = product.Name ?? product.Handle!,
        Description = product.Description,
        PriceInCents = product.PriceInCents ?? 0,
        Interval = product.Interval ?? 0,
        IntervalUnit = product.IntervalUnit ?? string.Empty,
        InitialChargeInCents = product.InitialChargeInCents,
        TrialInterval = product.TrialInterval,
        TrialIntervalUnit = product.TrialIntervalUnit
    };

    private static CustomerSubscription ToSubscription(SubscriptionContract? subscription, string operation)
    {
        if (subscription?.Id is not { } id)
        {
            throw Malformed(operation);
        }

        return new CustomerSubscription
        {
            Id = id,
            Reference = subscription.Reference,
            State = subscription.State ?? string.Empty,
            PlanHandle = subscription.Product?.Handle,
            PlanName = subscription.Product?.Name,
            PriceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0,
            Currency = subscription.Currency,
            Interval = subscription.Product?.Interval,
            IntervalUnit = subscription.Product?.IntervalUnit,
            PaymentCollectionMethod = subscription.PaymentCollectionMethod,
            NextAssessmentAt = subscription.NextAssessmentAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CreatedAt = subscription.CreatedAt,
            CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false
        };
    }
}
