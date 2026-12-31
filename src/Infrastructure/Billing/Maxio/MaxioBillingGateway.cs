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
/// Maxio Advanced Billing implementation of <see cref="IBillingGateway"/>.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PageSize = 200;

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioBillingGateway> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    // listProductsForProductFamily
    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle!.Trim());
        var plans = new List<SubscriptionPlan>();

        for (var page = 1; ; page++)
        {
            var batch = await SendAsync<List<ProductResponse>>(HttpMethod.Get,
                $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}",
                body: null, cancellationToken);

            if (batch is null)
            {
                throw new BillingException(BillingErrorKind.Misconfigured,
                    $"The configured product family '{_options.ProductFamilyHandle}' was not found");
            }

            plans.AddRange(batch
                .Select(r => r.Product)
                .Where(p => p is { ArchivedAt: null } && !string.IsNullOrEmpty(p.Handle))
                .Select(p => new SubscriptionPlan(p!.Handle!, p.Name ?? p.Handle!, p.Description,
                    p.PriceInCents, p.Interval, p.IntervalUnit ?? "month", p.RequireCreditCard)));

            if (batch.Count < PageSize)
            {
                return plans.OrderBy(p => p.PriceInCents).ThenBy(p => p.Handle).ToList();
            }
        }
    }

    // readCustomerByReference
    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<CustomerResponse>(HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", body: null, cancellationToken);

        return response?.Customer is { } customer ? new BillingCustomer(customer.Id, customer.Reference) : null;
    }

    // createCustomer
    public async Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var response = await SendAsync<CustomerResponse>(HttpMethod.Post, "customers.json",
            new CreateCustomerRequest(new CreateCustomer(subscriber.FirstName, subscriber.LastName,
                subscriber.Email, subscriber.Reference)),
            cancellationToken);

        var customer = response?.Customer ?? throw Unexpected("creating a customer");
        _logger.LogInformation("Created Maxio customer {CustomerId}", customer.Id);
        return new BillingCustomer(customer.Id, customer.Reference);
    }

    // listCustomerSubscriptions
    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId,
        CancellationToken cancellationToken)
    {
        var response = await SendAsync<List<SubscriptionResponse>>(HttpMethod.Get,
            $"customers/{customerId}/subscriptions.json", body: null, cancellationToken)
            ?? throw Unexpected("listing subscriptions");

        return response
            .Where(r => r.Subscription is not null)
            .Select(r => ToDomain(r.Subscription!, customerId))
            .ToList();
    }

    // findSubscription
    public async Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<SubscriptionResponse>(HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", body: null, cancellationToken);

        return response?.Subscription is { } subscription ? ToDomain(subscription, customerId: 0) : null;
    }

    // createSubscription
    public async Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, SubscriptionPlan plan,
        string reference, CancellationToken cancellationToken)
    {
        var collectionMethod = plan.RequiresPaymentMethod ? null : await GetInvoiceCollectionMethodAsync(cancellationToken);

        var response = await SendAsync<SubscriptionResponse>(HttpMethod.Post, "subscriptions.json",
            new CreateSubscriptionRequest(new CreateSubscription(plan.Handle, customerId, reference, collectionMethod)),
            cancellationToken);

        var subscription = response?.Subscription ?? throw Unexpected("creating a subscription");
        _logger.LogInformation("Created Maxio subscription {SubscriptionId} for customer {CustomerId}",
            subscription.Id, customerId);
        return ToDomain(subscription, customerId);
    }

    /// <summary>
    /// No card is captured, so plans that do not require one are billed by invoice. Automatic collection
    /// (the default) is refused when there is a balance and no payment method. The name of the invoice
    /// method depends on the site's invoicing architecture (see the Collection Method schema).
    /// </summary>
    private async Task<string> GetInvoiceCollectionMethodAsync(CancellationToken cancellationToken)
    {
        // readSite
        var response = await SendAsync<SiteResponse>(HttpMethod.Get, "site.json", body: null, cancellationToken);
        return response?.Site?.RelationshipInvoicingEnabled == false ? "invoice" : "remittance";
    }

    private static CustomerSubscription ToDomain(Subscription subscription, int customerId) => new(
        subscription.Id,
        subscription.Customer?.Id ?? customerId,
        subscription.Reference,
        subscription.State ?? "unknown",
        subscription.Product?.Handle,
        subscription.Product?.Name,
        subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0,
        subscription.Currency,
        subscription.Product?.Interval,
        subscription.Product?.IntervalUnit,
        subscription.NextAssessmentAt,
        subscription.CurrentPeriodEndsAt,
        subscription.CreatedAt);

    private void EnsureConfigured()
    {
        var missing = _options.MissingSettings();
        if (missing.Length > 0)
        {
            throw new BillingException(BillingErrorKind.Misconfigured,
                $"Missing configuration: {string.Join(", ", missing)}");
        }
    }

    /// <summary>Returns null when a GET answers 404 Not Found.</summary>
    private async Task<T?> SendAsync<T>(HttpMethod method, string relativePath, object? body,
        CancellationToken cancellationToken) where T : class
    {
        EnsureConfigured();

        // Query strings carry user identifiers, so only the path is ever logged.
        var operation = $"{method} {relativePath.Split('?')[0]}";

        try
        {
            using var request = new HttpRequestMessage(method, new Uri(_options.GetBaseAddress(), relativePath));

            // BasicAuth security scheme: the API key is the user name and the password is "x".
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.ApiKey}:x")));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (body is not null)
            {
                request.Content = JsonContent.Create(body, body.GetType(), options: MaxioJson.Options);
            }

            using var response = await _httpClient.SendAsync(request, cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<T>(MaxioJson.Options, cancellationToken)
                    ?? throw Unexpected(operation);
            }

            if (response.StatusCode == HttpStatusCode.NotFound && method == HttpMethod.Get)
            {
                return null;
            }

            var errors = ParseErrors(await response.Content.ReadAsStringAsync(cancellationToken));
            _logger.LogWarning("Maxio {Operation} returned {StatusCode}: {Errors}",
                operation, (int)response.StatusCode, string.Join("; ", errors));

            var kind = response.StatusCode switch
            {
                HttpStatusCode.UnprocessableEntity => BillingErrorKind.Rejected,
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound
                    => BillingErrorKind.Misconfigured,
                HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests => BillingErrorKind.Unavailable,
                >= HttpStatusCode.InternalServerError => BillingErrorKind.Unavailable,
                _ => BillingErrorKind.Unexpected
            };

            throw new BillingException(kind, $"Maxio {operation} returned {(int)response.StatusCode}", errors);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Maxio {Operation} could not be completed", operation);
            throw new BillingException(BillingErrorKind.Unavailable, $"Maxio {operation} failed", innerException: ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio {Operation} timed out", operation);
            throw new BillingException(BillingErrorKind.Unavailable, $"Maxio {operation} timed out", innerException: ex);
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} returned a body that could not be read", operation);
            throw new BillingException(BillingErrorKind.Unexpected, $"Maxio {operation} returned an unreadable body",
                innerException: ex);
        }
        catch (UriFormatException ex)
        {
            throw new BillingException(BillingErrorKind.Misconfigured, ex.Message, innerException: ex);
        }
    }

    private static BillingException Unexpected(string operation) =>
        new(BillingErrorKind.Unexpected, $"Unexpected response from Maxio while {operation}");

    // "errors" is a list of messages (Error List Response) or, for customers, may be an object.
    private static IReadOnlyList<string> ParseErrors(string body)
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
                JsonValueKind.Array => errors.EnumerateArray().Select(e => e.ToString()).ToList(),
                JsonValueKind.Object => errors.EnumerateObject().Select(p => $"{p.Name}: {p.Value}").ToList(),
                _ => new List<string> { errors.ToString() }
            };
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }
}
