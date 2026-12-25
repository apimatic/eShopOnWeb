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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed record BillingSite(int Id, string Currency, CollectionMethod? InvoiceCollection);
internal sealed record RemoteSubscription(string? Reference, BillingSubscription Value);
internal sealed record BillingPage<T>(IReadOnlyList<T> Items, bool IsComplete);

internal sealed class MaxioBillingGateway(IServiceProvider services, IOptions<MaxioSettings> settings,
    IHostEnvironment environment, ILogger<MaxioBillingGateway> logger)
{
    private const int PageSize = 100;
    private const int MaxPages = 10;
    private MaxioAdvancedBillingClient Client => services.GetRequiredService<MaxioAdvancedBillingClient>();

    public Task<BillingSite> ReadSiteAsync(CancellationToken ct) => CallAsync("ReadSite", async () =>
    {
        var site = (await Client.Sites.ReadSite(cancellationToken: ct))?.Site;
        if (site?.Id is not > 0 || string.IsNullOrWhiteSpace(site.Currency)) throw BillingException.InvalidResponse();
        if (environment.IsDevelopment() && site.Test != true)
            throw BillingException.Unavailable("Development billing requires a Maxio sandbox site.");
        // This checkout does not collect a payment method. Use the site's invoice architecture
        // instead of inheriting a site-wide automatic-collection default.
        var invoiceCollection = site.RelationshipInvoicingEnabled switch
        {
            true => CollectionMethod.Remittance,
            false => CollectionMethod.Invoice,
            null when site.DefaultPaymentCollectionMethod == "remittance" => CollectionMethod.Remittance,
            null when site.DefaultPaymentCollectionMethod == "invoice" => CollectionMethod.Invoice,
            _ => null
        };
        return new BillingSite(site.Id.Value, site.Currency, invoiceCollection);
    });

    public async Task<BillingPage<SubscriptionPlan>> ReadPlansAsync(BillingSite site, CancellationToken ct)
    {
        var family = settings.Value.ProductFamilyHandle!;
        var products = await ReadPagesAsync("ListProductsForProductFamily", page =>
            Client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = $"handle:{family}", IncludeArchived = false, Page = page, PerPage = PageSize
            }, cancellationToken: ct));
        var plans = new List<SubscriptionPlan>();
        foreach (var item in products.Items)
        {
            var product = item?.Product ?? throw BillingException.InvalidResponse();
            if (product.ArchivedAt != null || product.ProductFamily?.ArchivedAt != null ||
                (product.ProductFamily?.Handle is { } returnedFamily && returnedFamily != family) ||
                product.RequireCreditCard == true || product.RequireBillingAddress == true || product.RequireShippingAddress == true ||
                string.IsNullOrWhiteSpace(product.Handle) || product.Handle.Length > 255 || string.IsNullOrWhiteSpace(product.Name) ||
                product.PriceInCents is not >= 0 || product.Interval is not > 0 ||
                product.IntervalUnit?.Value is not ("month" or "day")) continue;
            plans.Add(new SubscriptionPlan(product.Handle, product.Name, product.PriceInCents.Value,
                site.Currency, product.Interval.Value, product.IntervalUnit.Value));
        }
        return new BillingPage<SubscriptionPlan>(plans.DistinctBy(p => p.PlanHandle).ToArray(), products.IsComplete);
    }

    public Task<int?> FindCustomerAsync(string reference, CancellationToken ct) => CallAsync("ReadCustomerByReference", async () =>
    {
        try
        {
            var response = await Client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return (int?)VerifyCustomer(response, reference);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    });

    public Task<int> CreateCustomerAsync(string reference, string email, string firstName, string lastName, CancellationToken ct) =>
        CallAsync("CreateCustomer", async () => VerifyCustomer(await Client.Customers.CreateCustomer(
            new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { Reference = reference, Email = email, FirstName = firstName, LastName = lastName }
                }
            }, cancellationToken: ct), reference), write: true);

    public Task<RemoteSubscription?> FindSubscriptionAsync(int customerId, string reference, CancellationToken ct) =>
        CallAsync<RemoteSubscription?>("FindSubscription", async () =>
        {
            try
            {
                var response = await Client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference },
                    cancellationToken: ct);
                var result = VerifySubscription(response, customerId);
                if (result.Reference != reference) throw BillingException.InvalidResponse();
                return result;
            }
            catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound && ex.Error.TryGetNoContent(out _))
            {
                return null;
            }
        });

    public async Task<BillingPage<RemoteSubscription>> ReadSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var page = await ReadPagesAsync("ListSubscriptions", p => Client.Subscriptions.ListSubscriptions(
            new ListSubscriptionsRequest { CustomerId = customerId, Page = p, PerPage = PageSize }, cancellationToken: ct));
        return new BillingPage<RemoteSubscription>(page.Items.Select(item => VerifySubscription(item, customerId))
            .DistinctBy(item => item.Value.Id).ToArray(), page.IsComplete);
    }

    public Task<RemoteSubscription> CreateSubscriptionAsync(BillingSite site, int customerId, string planHandle, string reference, CancellationToken ct) =>
        CallAsync("CreateSubscription", async () =>
        {
            var result = VerifySubscription(await Client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        CustomerId = customerId, ProductHandle = planHandle, Reference = reference,
                        PaymentCollectionMethod = site.InvoiceCollection
                    }
                }
            }, cancellationToken: ct), customerId);
            if (result.Value.PlanHandle != planHandle || (!string.IsNullOrEmpty(result.Reference) && result.Reference != reference))
                throw BillingException.InvalidResponse();
            return result;
        }, write: true);

    private static int VerifyCustomer(CustomerResponse? response, string reference)
    {
        var customer = response?.Customer;
        if (customer?.Id is not > 0 || customer.Reference != reference) throw BillingException.InvalidResponse();
        return customer.Id.Value;
    }

    private static RemoteSubscription VerifySubscription(SubscriptionResponse? response, int customerId)
    {
        var subscription = response?.Subscription;
        if (subscription?.Id is not > 0 || subscription.Customer?.Id != customerId) throw BillingException.InvalidResponse();
        return new RemoteSubscription(subscription.Reference, new BillingSubscription(subscription.Id.Value,
            subscription.Product?.Handle, subscription.Product?.Name, subscription.ProductPriceInCents, subscription.Currency,
            subscription.Product?.Interval, subscription.Product?.IntervalUnit?.Value, subscription.State?.Value,
            subscription.CurrentPeriodEndsAt));
    }

    private async Task<BillingPage<T>> ReadPagesAsync<T>(string operation, Func<int, Task<IReadOnlyList<T>>> read)
    {
        var items = new List<T>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await CallAsync(operation, () => read(page)) ?? throw BillingException.InvalidResponse();
            items.AddRange(batch);
            if (batch.Count < PageSize) return new BillingPage<T>(items, true);
        }
        logger.LogWarning("Maxio operation {Operation} reached the page limit", operation);
        return new BillingPage<T>(items, false);
    }

    private async Task<T> CallAsync<T>(string operation, Func<Task<T>> call, bool write = false)
    {
        try { return await call(); }
        catch (SdkException ex)
        {
            var status = ex is ApiException api ? (int?)api.StatusCode : null;
            logger.LogWarning("Maxio operation {Operation} returned {Status} ({FailureKind})", operation, status, ex.GetType().Name);
            if (ex is SdkTimeoutException) throw BillingException.TimedOut();
            if (status == 429) throw new BillingException(503, "Subscription billing is temporarily unavailable.", write);
            if (ex is AuthSchemeException || status is 401 or 403)
                throw new BillingException(502, "The billing provider is not available.", write);
            if (write && ex is ApiException<CreateSubscriptionError> validation && status == 422 &&
                validation.Error.TryGetErrorListResponseModel(out _))
                throw new BillingException(422, "The billing provider declined the subscription.");
            if (write && status is 400 or 404 or 405)
                throw new BillingException(502, "The billing provider rejected the request.", definiteRefusal: true);
            if (ex is ResponseDeserializationException) throw BillingException.InvalidResponse();
            throw new BillingException(502, "The billing provider is not available.");
        }
    }
}
