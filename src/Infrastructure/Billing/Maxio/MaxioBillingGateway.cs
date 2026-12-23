using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>Maps the Maxio API onto the application's billing abstraction.</summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PageSize = 200;
    private const int MaxPages = 25;
    private const string DefaultCollectionMethod = "remittance";

    private readonly MaxioClient _client;
    private readonly MaxioOptions _options;

    public MaxioBillingGateway(MaxioClient client, IOptions<MaxioOptions> options)
    {
        _client = client;
        _options = options.Value;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var products = await _client.ListProductsForProductFamilyAsync(
                _options.ProductFamilyHandle ?? string.Empty, page, PageSize, cancellationToken);

            plans.AddRange(products
                .Select(response => response.Product)
                // A product can only be offered if it is live and has a handle to subscribe with.
                .Where(p => p is { ArchivedAt: null } && !string.IsNullOrEmpty(p.Handle))
                .Select(p => new SubscriptionPlan(p!.Handle!, p.Name ?? p.Handle!, p.Description,
                    p.PriceInCents, p.Interval, p.IntervalUnit ?? "month", p.RequireCreditCard)));

            if (products.Count < PageSize) break;
        }

        return plans.OrderBy(p => p.PriceInCents).ThenBy(p => p.Name, StringComparer.Ordinal).ToList();
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await _client.ReadCustomerByReferenceAsync(reference, cancellationToken);
        return response is null ? null : ToCustomer(response, reference);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default)
    {
        var response = await _client.CreateCustomerAsync(new CreateCustomerRequest(
            new CreateCustomer(customer.FirstName, customer.LastName, customer.Email, customer.Reference)), cancellationToken);
        return ToCustomer(response, customer.Reference);
    }

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default)
    {
        var responses = await _client.ListCustomerSubscriptionsAsync(customerId, cancellationToken);
        return responses.Select(ToSubscription).ToList();
    }

    public async Task<Subscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await _client.FindSubscriptionAsync(reference, cancellationToken);
        return response is null ? null : ToSubscription(response);
    }

    public async Task<Subscription> CreateSubscriptionAsync(NewSubscription subscription, CancellationToken cancellationToken = default)
    {
        var collectionMethod = string.IsNullOrWhiteSpace(_options.PaymentCollectionMethod)
            ? DefaultCollectionMethod
            : _options.PaymentCollectionMethod.Trim();

        var response = await _client.CreateSubscriptionAsync(new CreateSubscriptionRequest(new CreateSubscription(
            subscription.CustomerId, subscription.PlanHandle, collectionMethod, subscription.Reference)), cancellationToken);
        return ToSubscription(response);
    }

    private static BillingCustomer ToCustomer(CustomerResponse response, string reference) =>
        response.Customer is { Id: > 0 } customer
            ? new BillingCustomer(customer.Id, customer.Reference ?? reference)
            : throw Incomplete("customer");

    private static Subscription ToSubscription(SubscriptionResponse response)
    {
        var s = response.Subscription is { Id: > 0, State: not null } found ? found : throw Incomplete("subscription");

        return new Subscription(
            s.Id,
            s.Reference,
            s.Product?.Handle,
            s.Product?.Name,
            s.ProductPriceInCents,
            s.Currency,
            s.Product?.Interval,
            s.Product?.IntervalUnit,
            s.State!,
            s.NextAssessmentAt,
            s.CurrentPeriodEndsAt,
            s.CancelAtEndOfPeriod ?? false,
            s.CreatedAt);
    }

    private static BillingException Incomplete(string what) =>
        new(BillingFailure.Unexpected, $"The billing system returned an incomplete {what}.");
}
