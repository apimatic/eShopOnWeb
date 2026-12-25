using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record SubscriptionPlan(string Handle, string Name, long PriceInCents, int Interval, string IntervalUnit);
public record SubscriptionPlansResponse(IReadOnlyList<SubscriptionPlan> Plans, bool IsPartial);
public record SubscriptionView(int Id, string? PlanHandle, string? PlanName, long? PriceInCents, string? Currency, string? State, string? CollectionMethod, DateTimeOffset? NextBillingDate, string PaymentStatus);

/// <summary>The only boundary through which the application calls Maxio.</summary>
public sealed class MaxioGateway(MaxioAdvancedBillingClient client, MaxioSettings settings)
{
    private const int PageSize = 200;
    private const int PageLimit = 100;

    public async Task<SubscriptionPlansResponse> PlansAsync(CancellationToken ct)
    {
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; page <= PageLimit; page++)
        {
            var results = await client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PageSize,
                    IncludeArchived = false
                }, cancellationToken: ct);
            foreach (var item in results)
            {
                var p = item.Product;
                if (p.ArchivedAt != null) continue;
                if (string.IsNullOrWhiteSpace(p.Handle) || string.IsNullOrWhiteSpace(p.Name) ||
                    p.PriceInCents is null || p.Interval is null || p.IntervalUnit is null || !p.IntervalUnit.IsKnownValue())
                    throw new InvalidOperationException("The billing provider returned an incomplete plan.");
                plans.Add(new SubscriptionPlan(p.Handle, p.Name, p.PriceInCents.Value, p.Interval.Value, p.IntervalUnit.ToString()));
            }
            if (results.Count < PageSize) return new SubscriptionPlansResponse(plans, false);
        }
        return new SubscriptionPlansResponse(plans, true);
    }

    public async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            return (await client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct)).Customer;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<Customer> CreateCustomerAsync(string reference, string firstName, string lastName, string email, CancellationToken ct)
    {
        using var guard = BillingWriteGuard.Begin();
        var response = await client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest { Customer = new CreateCustomer { FirstName = firstName, LastName = lastName, Email = email, Reference = reference } }
        }, cancellationToken: ct);
        return response.Customer;
    }

    public async Task<Subscription?> FindSubscriptionAsync(string reference, CancellationToken ct)
    {
        try
        {
            return (await client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct)).Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<Subscription?> CreateSubscriptionAsync(string reference, int customerId, string productHandle, string collectionMethod, CancellationToken ct)
    {
        using var guard = BillingWriteGuard.Begin();
        var method = collectionMethod switch
        {
            "remittance" => CollectionMethod.Remittance,
            "invoice" => CollectionMethod.Invoice,
            _ => throw new ArgumentException("Unsupported collection method.")
        };
        var response = await client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest { Subscription = new CreateSubscription { Reference = reference, CustomerId = customerId, ProductHandle = productHandle, PaymentCollectionMethod = method } }
        }, cancellationToken: ct);
        return response.Subscription;
    }

    public async Task<IReadOnlyList<SubscriptionView>> CustomerSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var subscriptions = await client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        var result = new List<SubscriptionView>();
        foreach (var envelope in subscriptions)
        {
            var subscription = envelope.Subscription;
            if (subscription?.Id is null || subscription.Customer?.Id != customerId)
                throw new InvalidOperationException("The billing provider returned an unverifiable subscription.");
            result.Add(ToView(subscription));
        }
        return result;
    }

    public static bool IsCustomerMatch(Customer? customer, string reference) =>
        customer?.Id != null && customer.Reference == reference;

    public static bool IsSubscriptionMatch(Subscription? subscription, string reference, int customerId, string productHandle) =>
        subscription?.Id != null && subscription.Reference == reference && subscription.Customer?.Id == customerId && subscription.Product?.Handle == productHandle;

    public static SubscriptionView ToView(Subscription subscription) => new(
        subscription.Id ?? throw new InvalidOperationException("The subscription has no ID."),
        subscription.Product?.Handle,
        subscription.Product?.Name,
        subscription.ProductPriceInCents,
        subscription.Currency,
        subscription.State?.ToString(),
        subscription.PaymentCollectionMethod?.ToString(),
        subscription.CurrentPeriodEndsAt,
        "not_verified");
}
