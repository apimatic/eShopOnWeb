using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.Hooks;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class MaxioBilling(MaxioAdvancedBillingClient client, IOptions<MaxioBillingSettings> settings) : IMaxioBilling
{
    private const int PageSize = 200;
    private readonly string _family = settings.Value.ProductFamilyHandle;

    public Task<PlanPage> ListPlansAsync(int page, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(page);
        return Execute(async options =>
        {
            var result = await client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = "handle:" + _family, Page = page, PerPage = PageSize, IncludeArchived = false
            }, options, cancellationToken);
            if (result is null || result.Count > PageSize) throw new InvalidEnvelopeException();
            var items = new List<BillingPlan>();
            foreach (var envelope in result)
            {
                var product = envelope?.Product ?? throw new InvalidEnvelopeException();
                if (product.ArchivedAt is not null || string.IsNullOrWhiteSpace(product.Handle)) continue;
                items.Add(new BillingPlan(product.Handle, product.Name, product.PriceInCents, product.Interval, product.IntervalUnit?.Value));
            }
            return new PlanPage(items, result.Count == PageSize);
        }, false);
    }

    public Task<BillingSite> GetSiteAsync(CancellationToken cancellationToken) => Execute(async options =>
    {
        var response = await client.Sites.ReadSite(options, cancellationToken);
        var site = response?.Site ?? throw new InvalidEnvelopeException();
        return new BillingSite(site.RelationshipInvoicingEnabled, site.Test);
    }, false);

    public Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);
        return Execute<BillingCustomer?>(async options =>
        {
            // The generated raw-error contract does not specify a not-found status for this operation.
            var result = await client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, options, cancellationToken);
            return MapCustomer(result, reference);
        }, false);
    }

    public Task<BillingCustomer> CreateCustomerAsync(string firstName, string lastName, string email, string reference, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(firstName);
        ArgumentException.ThrowIfNullOrWhiteSpace(lastName);
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);
        return Execute(async options =>
        {
            var result = await client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest { Customer = new CreateCustomer { FirstName = firstName, LastName = lastName, Email = email, Reference = reference } }
            }, options, cancellationToken);
            return MapCustomer(result, reference);
        }, true);
    }

    public Task<BillingSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);
        return Execute<BillingSubscription?>(async options =>
        {
            try
            {
                var result = await client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, options, cancellationToken);
                var subscription = MapSubscription(result);
                if (!string.Equals(subscription.Reference, reference, StringComparison.Ordinal)) throw new InvalidEnvelopeException();
                return subscription;
            }
            catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound && ex.Error.TryGetNoContent(out _))
            {
                return null;
            }
        }, false);
    }

    public Task<BillingSubscription> CreateSubscriptionAsync(int customerId, string productHandle, string reference, bool relationshipInvoicing, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(customerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(productHandle);
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);
        return Execute(async options =>
        {
            var result = await client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest { Subscription = new CreateSubscription { CustomerId = customerId, ProductHandle = productHandle, Reference = reference, PaymentCollectionMethod = relationshipInvoicing ? MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance : MaxioAdvancedBilling.Models.Enums.CollectionMethod.Invoice } }
            }, options, cancellationToken);
            var subscription = MapSubscription(result);
            if (subscription.CustomerId != customerId || subscription.ProductHandle != productHandle || subscription.Reference != reference)
                throw new InvalidEnvelopeException();
            return subscription;
        }, true);
    }

    public Task<SubscriptionPage> ListSubscriptionsAsync(int customerId, int page, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(customerId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(page);
        return Execute(async options =>
        {
            var result = await client.Subscriptions.ListSubscriptions(new ListSubscriptionsRequest
            {
                CustomerId = customerId, Page = page, PerPage = PageSize
            }, options, cancellationToken);
            if (result is null || result.Count > PageSize) throw new InvalidEnvelopeException();
            var items = result.Select(MapSubscription).ToArray();
            if (items.Any(item => item.CustomerId != customerId)) throw new InvalidEnvelopeException();
            return new SubscriptionPage(items, result.Count == PageSize);
        }, false);
    }

    private static BillingCustomer MapCustomer(CustomerResponse? envelope, string reference)
    {
        var customer = envelope?.Customer;
        if (customer?.Id is not > 0 || customer.Reference != reference) throw new InvalidEnvelopeException();
        return new BillingCustomer(customer.Id.Value, customer.Reference);
    }

    private static BillingSubscription MapSubscription(SubscriptionResponse? envelope)
    {
        var subscription = envelope?.Subscription;
        if (subscription?.Id is not > 0) throw new InvalidEnvelopeException();
        return new BillingSubscription(subscription.Id.Value, subscription.Reference, subscription.Customer?.Id,
            subscription.Product?.Handle, subscription.Product?.Name, subscription.ProductPriceInCents,
            subscription.Currency, subscription.State?.Value, subscription.CurrentPeriodEndsAt,
            subscription.BalanceInCents, subscription.PaymentCollectionMethod?.Value);
    }

    private static async Task<T> Execute<T>(Func<RequestOptions, Task<T>> call, bool write)
    {
        int? observedStatus = null;
        var options = new RequestOptions
        {
            MaxRetries = 0,
            Hooks = [SdkHook.OnResponse((response, _) => observedStatus = (int)response.StatusCode)]
        };
        using var guard = write ? SingleSendHandler.BeginWrite() : null;
        try
        {
            return await call(options);
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            throw new BillingProviderException(status, write && (status is >= 200 and < 300 || AmbiguousStatus(status)), ex);
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            throw new BillingProviderException(status, write && AmbiguousStatus(status), ex);
        }
        catch (InvalidEnvelopeException ex)
        {
            throw new BillingProviderException(observedStatus, write, ex);
        }
        catch (OperationCanceledException ex) when (write)
        {
            throw new BillingProviderException(observedStatus, true, ex);
        }
        catch (SingleSendHandler.DuplicateSendException ex)
        {
            throw new BillingProviderException(observedStatus, write, ex);
        }
        catch (SdkException ex)
        {
            throw new BillingProviderException(observedStatus, write && ex is SdkConnectionException, ex);
        }
    }

    private static bool AmbiguousStatus(int status) =>
        status < 400 || status >= 500 || status is 408 or 409 or 425 or 429;

    private sealed class InvalidEnvelopeException : Exception;
}
