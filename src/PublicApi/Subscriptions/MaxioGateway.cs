using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record PageResult<T>(IReadOnlyList<T> Items, bool IsPartial, int? NextPage);
public sealed record PlanDto(string Handle, string Name, long PriceInCents, int Interval, string IntervalUnit, string PaymentCollectionMethod);
public sealed record SubscriptionDto(int Id, string? Reference, string? PlanHandle, string? PlanName,
    long? PriceInCents, string? Currency, string? State, DateTimeOffset? NextBillingDate, DateTimeOffset? NextAssessmentDate,
    string? PaymentCollectionMethod);

public sealed class MaxioGateway
{
    private const int PageSize = 200;
    private const int MaxPages = 10;
    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;

    public MaxioGateway(MaxioAdvancedBillingClient client, MaxioSettings settings)
    {
        _client = client;
        _settings = settings;
    }

    public async Task<PageResult<PlanDto>> ListPlansAsync(CancellationToken ct, int startPage = 1)
    {
        var result = new List<PlanDto>();
        for (var page = startPage; page < startPage + MaxPages; page++)
        {
            var products = await _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                Page = page,
                PerPage = PageSize,
                IncludeArchived = false
            }, cancellationToken: ct);
            foreach (var item in products)
            {
                var p = item?.Product;
                // The sandbox's no-fee/no-trial/no-expiry plans return null for those fields.
                // Unknown or taxable plans are not offered as simple recurring prices.
                if (p != null && p.ArchivedAt == null && p.RequireCreditCard == false && p.Taxable == false &&
                    p.InitialChargeInCents.GetValueOrDefault() == 0 && p.TrialPriceInCents.GetValueOrDefault() == 0 &&
                    p.TrialInterval.GetValueOrDefault() == 0 && p.ExpirationInterval.GetValueOrDefault() == 0 &&
                    (p.ExpirationIntervalUnit == null || p.ExpirationIntervalUnit == MaxioAdvancedBilling.Models.Enums.ExpirationIntervalUnit.Never) &&
                    !string.IsNullOrWhiteSpace(p.Handle) && !string.IsNullOrWhiteSpace(p.Name) &&
                    p.PriceInCents.HasValue && p.PriceInCents >= 0 && p.Interval is > 0 && p.IntervalUnit != null &&
                    (p.IntervalUnit == MaxioAdvancedBilling.Models.Enums.IntervalUnit.Day || p.IntervalUnit == MaxioAdvancedBilling.Models.Enums.IntervalUnit.Month))
                    result.Add(new PlanDto(p.Handle, p.Name, p.PriceInCents.Value, p.Interval.Value, p.IntervalUnit.Value, MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance.Value));
            }
            if (products.Count < PageSize) return new PageResult<PlanDto>(result, false, null);
        }
        return new PageResult<PlanDto>(result, true, startPage + MaxPages);
    }

    public async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest
            {
                Reference = reference
            }, cancellationToken: ct);
            if (response.Customer?.Reference != reference || response.Customer.Id is null)
                throw new InvalidOperationException("The billing system returned an invalid customer.");
            return response.Customer;
        }
        catch (ApiException ex) when ((int)ex.StatusCode == 404 && ex is not ResponseDeserializationException)
        {
            // A missing reference returned 404 from the configured sandbox in the live probe.
            return null;
        }
    }

    public async Task<Customer> CreateCustomerAsync(string reference, string firstName, string lastName, string email, CancellationToken ct)
    {
        using var writeGuard = SingleSendGuard.Begin();
        var response = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer { FirstName = firstName, LastName = lastName, Email = email, Reference = reference }
            }
        }, cancellationToken: ct);
        if (response.Customer?.Reference != reference || response.Customer.Id is null)
            throw new InvalidOperationException("The billing system returned an invalid customer.");
        return response.Customer;
    }

    public async Task<Subscription?> FindSubscriptionAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
            return response.Subscription;
        }
        catch (ApiException ex) when ((int)ex.StatusCode == 404 && ex is not ResponseDeserializationException)
        {
            return null;
        }
    }

    public async Task<Subscription> CreateSubscriptionAsync(string reference, string productHandle, int customerId, CancellationToken ct)
    {
        using var writeGuard = SingleSendGuard.Begin();
        var response = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription { Reference = reference, ProductHandle = productHandle, CustomerId = customerId,
                    PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance }
            }
        }, cancellationToken: ct);
        return response.Subscription ?? throw new InvalidOperationException("The billing system returned an empty subscription.");
    }

    public async Task<PageResult<SubscriptionDto>> ListSubscriptionsAsync(int customerId, CancellationToken ct, int startPage = 1)
    {
        var result = new List<SubscriptionDto>();
        for (var page = startPage; page < startPage + MaxPages; page++)
        {
            var subscriptions = await _client.Subscriptions.ListSubscriptions(new ListSubscriptionsRequest
            {
                CustomerId = customerId, Page = page, PerPage = PageSize
            }, cancellationToken: ct);
            foreach (var item in subscriptions)
            {
                var subscription = item?.Subscription;
                if (subscription?.Customer?.Id != customerId || subscription.Id is null)
                    throw new InvalidOperationException("The billing system returned an invalid subscription.");
                result.Add(ToDto(subscription));
            }
            if (subscriptions.Count < PageSize) return new PageResult<SubscriptionDto>(result, false, null);
        }
        return new PageResult<SubscriptionDto>(result, true, startPage + MaxPages);
    }

    public static SubscriptionDto ToDto(Subscription subscription) => new(
        subscription.Id ?? throw new InvalidOperationException("The billing system omitted the subscription ID."),
        subscription.Reference, subscription.Product?.Handle, subscription.Product?.Name,
        subscription.ProductPriceInCents, subscription.Currency, subscription.State?.Value,
        subscription.CurrentPeriodEndsAt, subscription.NextAssessmentAt, subscription.PaymentCollectionMethod?.Value);

    public static bool Matches(Subscription subscription, string reference, int customerId, string handle) =>
        subscription.Id.HasValue && subscription.Reference == reference && subscription.Customer?.Id == customerId &&
        string.Equals(subscription.Product?.Handle, handle, StringComparison.Ordinal);
}
