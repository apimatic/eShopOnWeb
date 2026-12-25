using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class MaxioBillingGateway(MaxioAdvancedBilling.MaxioAdvancedBillingClient client,
    MaxioSettings settings, bool sandboxOnly, ILogger<MaxioBillingGateway> logger)
{
    private static readonly RequestOptions NoRetries = new() { MaxRetries = 0 };
    private const int PageSize = 100;
    private const int MaxPages = 10;

    public async Task<BillingSite> ReadSiteAsync(CancellationToken ct)
    {
        var site = (await CallAsync("read site", () => client.Sites.ReadSite(cancellationToken: ct))).Site;
        if (site?.Id is not > 0 || string.IsNullOrWhiteSpace(site.Currency) ||
            !string.Equals(site.Subdomain, settings.Subdomain, StringComparison.OrdinalIgnoreCase) ||
            (sandboxOnly && site.Test != true))
            throw new BillingFailure(502, "billingSiteMismatch", "The configured billing site could not be verified.");
        return new BillingSite(site.Id.Value, site.Currency, site.RelationshipInvoicingEnabled == true
            ? MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance
            : MaxioAdvancedBilling.Models.Enums.CollectionMethod.Invoice);
    }

    public async Task<SubscriptionPlans> ListPlansAsync(BillingSite site, CancellationToken ct)
    {
        var offers = new Dictionary<string, SubscriptionPlan>(StringComparer.Ordinal);
        var handles = new HashSet<string>(StringComparer.Ordinal);
        for (var page = 1; page <= MaxPages; page++)
        {
            var products = await CallAsync("list plans", () => client.ProductFamilies.ListProductsForProductFamily(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = $"handle:{settings.ProductFamilyHandle}", Page = page,
                    PerPage = PageSize, IncludeArchived = false
                }, cancellationToken: ct));
            foreach (var entry in products)
            {
                var product = entry?.Product ?? throw BillingFailure.InvalidProviderData();
                if (string.IsNullOrWhiteSpace(product.Handle)) continue;
                if (!handles.Add(product.Handle)) throw BillingFailure.InvalidProviderData();
                if (product.ArchivedAt is not null || product.RequireCreditCard != false ||
                    product.Interval != 1 || product.IntervalUnit != MaxioAdvancedBilling.Models.Enums.IntervalUnit.Month ||
                    product.TrialInterval is > 0 || product.TrialPriceInCents is > 0 || product.InitialChargeInCents is > 0 ||
                    product.PriceInCents is not > 0 || string.IsNullOrWhiteSpace(product.Name)) continue;
                offers.Add(product.Handle, new SubscriptionPlan(product.Handle, product.Name, product.PriceInCents.Value,
                    site.Currency, product.Interval.Value, product.IntervalUnit.Value));
            }
            if (products.Count < PageSize) return new SubscriptionPlans(offers.Values.ToArray(), true);
        }
        logger.LogWarning("Billing offer catalog exceeded the page limit");
        return new SubscriptionPlans(offers.Values.ToArray(), false);
    }

    public async Task<int?> LookupCustomerAsync(string reference, CancellationToken ct)
    {
        var response = await CallAsync("look up customer", () => client.Customers.ReadCustomerByReference(
            new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference },
            cancellationToken: ct), missingIsNull: true);
        return response is null ? null : VerifyCustomer(response.Customer, reference);
    }

    public async Task<int> CreateCustomerAsync(string reference, string firstName, string lastName, string email,
        CancellationToken ct)
    {
        var response = await CallAsync("create customer", () => client.Customers.CreateCustomer(
            new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
            {
                Body = new MaxioAdvancedBilling.Models.CreateCustomerRequest
                {
                    Customer = new MaxioAdvancedBilling.Models.CreateCustomer
                    { Reference = reference, FirstName = firstName, LastName = lastName, Email = email }
                }
            }, requestOptions: NoRetries, cancellationToken: ct), write: true);
        return VerifyCustomer(response.Customer, reference);
    }

    private static int VerifyCustomer(MaxioAdvancedBilling.Models.Customer? customer, string reference) =>
        customer?.Id is > 0 && customer.Reference == reference ? customer.Id.Value : throw BillingFailure.InvalidProviderData();

    public async Task<SubscriptionDetails> CreateSubscriptionAsync(BillingSite site, int customerId,
        string handle, string reference, CancellationToken ct)
    {
        var response = await CallAsync("create subscription", () => client.Subscriptions.CreateSubscription(
            new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
            {
                Body = new MaxioAdvancedBilling.Models.CreateSubscriptionRequest
                {
                    Subscription = new MaxioAdvancedBilling.Models.CreateSubscription
                    {
                        CustomerId = customerId, ProductHandle = handle, Reference = reference,
                        PaymentCollectionMethod = site.CollectionMethod
                    }
                }
            }, requestOptions: NoRetries, cancellationToken: ct), write: true);
        return VerifySubscription(response.Subscription, customerId, handle, reference);
    }

    public async Task<SubscriptionDetails?> LookupEnrollmentAsync(int customerId, string handle, string reference,
        CancellationToken ct)
    {
        var response = await CallAsync("look up subscription", () => client.Subscriptions.FindSubscription(
            new MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest { Reference = reference },
            cancellationToken: ct), missingIsNull: true);
        if (response is not null) return VerifySubscription(response.Subscription, customerId, handle, reference);

        var subscriptions = await ReadCustomerSubscriptionsAsync(customerId, ct);
        var matches = subscriptions.Where(s => s.Product?.Handle == handle &&
            s.Product.ProductFamily?.Handle == settings.ProductFamilyHandle).Take(2).ToArray();
        return matches.Length switch
        {
            0 => null,
            1 when matches[0].Reference is null || matches[0].Reference == reference =>
                VerifySubscription(matches[0], customerId, handle, matches[0].Reference),
            _ => throw BillingFailure.InvalidProviderData()
        };
    }

    public async Task<MySubscriptions> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var subscriptions = await ReadCustomerSubscriptionsAsync(customerId, ct);
        return new MySubscriptions(subscriptions.Where(s => s.Product?.ProductFamily?.Handle == settings.ProductFamilyHandle)
            .Select(s => Project(s)).ToArray());
    }

    private async Task<IEnumerable<MaxioAdvancedBilling.Models.Subscription>> ReadCustomerSubscriptionsAsync(int customerId,
        CancellationToken ct)
    {
        var items = await CallAsync("list customer subscriptions", () => client.Customers.ListCustomerSubscriptions(
            new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId },
            cancellationToken: ct));
        return items.Select(e => e?.Subscription is { } s && s.Customer?.Id == customerId
            ? s : throw BillingFailure.InvalidProviderData()).ToArray();
    }

    private SubscriptionDetails VerifySubscription(MaxioAdvancedBilling.Models.Subscription? subscription,
        int customerId, string handle, string? reference)
    {
        if (subscription?.Customer?.Id != customerId || subscription.Reference != reference ||
            subscription.Product?.Handle != handle || subscription.Product.ProductFamily?.Handle != settings.ProductFamilyHandle)
            throw BillingFailure.InvalidProviderData();
        return Project(subscription);
    }

    private static SubscriptionDetails Project(MaxioAdvancedBilling.Models.Subscription subscription)
    {
        if (subscription.Id is not > 0 || string.IsNullOrWhiteSpace(subscription.Product?.Handle) ||
            string.IsNullOrWhiteSpace(subscription.Product.Name) || subscription.State is null)
            throw BillingFailure.InvalidProviderData();
        return new SubscriptionDetails(subscription.Id.Value, subscription.Product.Handle, subscription.Product.Name,
            subscription.ProductPriceInCents, subscription.Currency, subscription.State.Value, subscription.NextAssessmentAt);
    }

    private async Task<T> CallAsync<T>(string operation, Func<Task<T>> call, bool missingIsNull = false, bool write = false)
        where T : class
    {
        try
        {
            return await call() ?? throw BillingFailure.InvalidProviderData();
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound && missingIsNull &&
                                     ex is not ResponseDeserializationException)
        {
            return null!; // Only an explicit lookup miss is absence; other failures must stop the workflow.
        }
        catch (SdkException ex)
        {
            var status = ex is ApiException api ? (int?)api.StatusCode : null;
            logger.LogWarning("Billing operation {Operation} failed ({FailureKind}, status {ProviderStatus})",
                operation, ex.GetType().Name, status);
            throw ex switch
            {
                SdkTimeoutException => new BillingFailure(504, "billingTimeout", "The billing service did not respond in time.", write),
                AuthSchemeException => new BillingFailure(502, "billingUnavailable", "The billing service could not be authenticated."),
                _ when status is 401 or 403 => new BillingFailure(502, "billingUnavailable", "The billing service could not be authenticated."),
                _ when status is 429 => new BillingFailure(503, "billingThrottled", "The billing service is temporarily busy.", write),
                _ when write && status is 400 => new BillingFailure(422, "billingRejected", "The billing service rejected the enrollment details."),
                // A 422 can be a reference collision or an outcome requiring provider-side continuation.
                _ when write && status is 422 => new BillingFailure(422, "billingRejected", "The billing service did not confirm enrollment.", uncertain: true),
                _ => new BillingFailure(502, "billingUnavailable", "The billing service could not complete the request.", uncertain: write)
            };
        }
    }
}

internal sealed record BillingSite(int Id, string Currency, MaxioAdvancedBilling.Models.Enums.CollectionMethod CollectionMethod);
