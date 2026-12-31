using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public class MaxioBillingGateway : IBillingGateway
{
    // The site collects no card data, so Maxio invoices the customer instead of charging a stored method.
    // With the default "automatic" method, signup is refused when there is no payment profile.
    public const string CollectionMethod = "remittance";

    private const int PageSize = 200;
    private const int MaxPages = 50;

    private readonly MaxioClient _client;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(MaxioClient client, IOptions<MaxioSettings> settings, ILogger<MaxioBillingGateway> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        CallAsync<IReadOnlyList<SubscriptionPlan>>(async () =>
        {
            var products = new List<MaxioProduct>();
            for (var page = 1; page <= MaxPages; page++)
            {
                var batch = await _client.ListProductsForProductFamilyAsync(
                    _settings.ProductFamilyHandle!, page, PageSize, cancellationToken);
                products.AddRange(batch);
                if (batch.Count < PageSize) break;
            }

            // A plan without a handle cannot be referred to, so it cannot be offered.
            return products
                .Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle))
                .Select(p => new SubscriptionPlan(p.Handle!, p.Name ?? p.Handle!, p.Description,
                    p.PriceInCents ?? 0, p.Interval ?? 1, p.IntervalUnit ?? "month", p.RequireCreditCard ?? false))
                .ToList();
        });

    public Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default) =>
        CallAsync(async () =>
        {
            var customer = await _client.ReadCustomerByReferenceAsync(reference, cancellationToken);
            return customer is null ? null : new BillingCustomer(customer.Id);
        });

    public Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default) =>
        CallAsync(async () =>
        {
            var customer = await _client.CreateCustomerAsync(new MaxioCreateCustomerRequest(new MaxioCreateCustomer(
                subscriber.FirstName, subscriber.LastName, subscriber.Email, subscriber.Reference)), cancellationToken);
            return new BillingCustomer(customer.Id);
        });

    public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId,
        CancellationToken cancellationToken = default) =>
        CallAsync<IReadOnlyList<CustomerSubscription>>(async () =>
        {
            var subscriptions = await _client.ListCustomerSubscriptionsAsync(customerId, cancellationToken);
            return subscriptions.Select(Map).ToList();
        });

    public Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, string planHandle, string reference,
        CancellationToken cancellationToken = default) =>
        CallAsync(async () => Map(await _client.CreateSubscriptionAsync(
            new MaxioCreateSubscriptionRequest(new MaxioCreateSubscription(planHandle, customerId, reference, CollectionMethod)),
            cancellationToken)));

    private static CustomerSubscription Map(MaxioSubscription subscription) => new()
    {
        Id = subscription.Id,
        State = subscription.State ?? "unknown",
        Reference = subscription.Reference,
        PlanHandle = subscription.Product?.Handle,
        PlanName = subscription.Product?.Name,
        // What this subscription pays, which can differ from the product's current list price.
        PriceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
        Currency = subscription.Currency,
        Interval = subscription.Product?.Interval,
        IntervalUnit = subscription.Product?.IntervalUnit,
        CreatedAt = subscription.CreatedAt,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
        NextAssessmentAt = subscription.NextAssessmentAt,
        CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false
    };

    private async Task<T> CallAsync<T>(Func<Task<T>> call)
    {
        if (!_settings.IsConfigured) throw new BillingNotConfiguredException();

        try
        {
            return await call();
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            _logger.LogWarning("{Message} {Errors}", ex.Message, string.Join("; ", ex.Errors));
            throw new BillingRejectedException(ex.Errors.Count > 0
                ? string.Join(" ", ex.Errors)
                : "The billing system rejected the request.");
        }
        catch (MaxioApiException ex)
        {
            // Includes 401/403/404: our credentials, site or catalog are wrong, which the shopper cannot fix.
            _logger.LogError(ex, "{Message}", ex.Message);
            throw new BillingUnavailableException("The billing service is currently unavailable. Please try again later.", ex);
        }
    }
}
