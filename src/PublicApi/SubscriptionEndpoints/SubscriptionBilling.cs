using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class SubscriptionBilling(MaxioClient maxio)
{
    public async Task<SubscriptionPlan[]> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await maxio.ListProductsAsync(cancellationToken);
        var currency = await GetSiteCurrencyAsync(cancellationToken);
        return products.Where(CanSubscribe).Select(product => ToPlan(product, currency)).ToArray();
    }

    public async Task<(AccountSubscription Subscription, bool Created)?> SubscribeAsync(ApplicationUser user, string email,
        string planHandle, CancellationToken cancellationToken)
    {
        var customerReference = CustomerReference(user.Id);
        var reference = SubscriptionReference(user.Id, planHandle);
        var customer = await FindCustomerAsync(customerReference, cancellationToken);
        if (customer is not null && await maxio.FindSubscriptionAsync(reference, cancellationToken) is { } existing)
        {
            // Replays still resolve if the original plan has since been taken off sale.
            return (await ConfirmSubscriptionAsync(existing, customer, planHandle, reference, null, cancellationToken), false);
        }

        var products = await maxio.ListProductsAsync(cancellationToken);
        if (!products.Any(plan => CanSubscribe(plan) && plan.Handle == planHandle))
        {
            return null;
        }

        var site = await maxio.GetSiteAsync(cancellationToken);
        var currency = GetCurrency(site);
        customer ??= await CreateCustomerAsync(email, customerReference, cancellationToken);

        // Invoice the shopper without attempting to charge a payment profile at signup.
        var collectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
        try
        {
            var subscription = await maxio.CreateSubscriptionAsync(customer.Id, planHandle, reference, collectionMethod,
                cancellationToken);
            return (await ConfirmSubscriptionAsync(subscription, customer, planHandle, reference, currency, cancellationToken), true);
        }
        catch (MaxioException ex) when (ex.ProviderStatus == HttpStatusCode.UnprocessableEntity)
        {
            // Maxio rejects a duplicate reference, including when two requests race after the lookup.
            var subscription = await maxio.FindSubscriptionAsync(reference, cancellationToken);
            if (subscription is null)
            {
                throw;
            }

            return (await ConfirmSubscriptionAsync(subscription, customer, planHandle, reference, currency, cancellationToken), false);
        }
    }

    public async Task<IReadOnlyList<AccountSubscription>> ListSubscriptionsAsync(ApplicationUser user,
        CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(CustomerReference(user.Id), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<AccountSubscription>();
        }

        var subscriptions = await maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        var result = new List<AccountSubscription>();
        string? siteCurrency = null;
        foreach (var subscription in subscriptions.Where(s => s.Product?.ProductFamily?.Handle == maxio.ProductFamilyHandle))
        {
            if (subscription.Customer?.Id != customer.Id)
            {
                throw MaxioException.InvalidResponse("check subscription owner");
            }

            if (string.IsNullOrWhiteSpace(subscription.Currency))
            {
                siteCurrency ??= await GetSiteCurrencyAsync(cancellationToken);
            }

            result.Add(ToSubscription(subscription, siteCurrency));
        }

        return result;
    }

    private async Task<MaxioCustomer> CreateCustomerAsync(string email, string reference, CancellationToken cancellationToken)
    {
        try
        {
            return CheckCustomer(await maxio.CreateCustomerAsync(email, reference, cancellationToken), reference);
        }
        catch (MaxioException ex) when (ex.ProviderStatus == HttpStatusCode.UnprocessableEntity)
        {
            var customer = await FindCustomerAsync(reference, cancellationToken);
            if (customer is null)
            {
                throw;
            }

            return customer;
        }
    }

    private async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var customer = await maxio.FindCustomerAsync(reference, cancellationToken);
        return customer is null ? null : CheckCustomer(customer, reference);
    }

    private static MaxioCustomer CheckCustomer(MaxioCustomer customer, string reference) =>
        customer.Id > 0 && customer.Reference == reference
            ? customer
            : throw MaxioException.InvalidResponse("check customer reference");

    private async Task<AccountSubscription> ConfirmSubscriptionAsync(MaxioSubscription subscription, MaxioCustomer customer,
        string planHandle, string reference, string? siteCurrency, CancellationToken cancellationToken)
    {
        if (subscription.Customer?.Id != customer.Id || subscription.Reference != reference
            || subscription.Product?.Handle != planHandle || subscription.Product.ProductFamily?.Handle != maxio.ProductFamilyHandle)
        {
            throw MaxioException.InvalidResponse("check subscription reference");
        }

        if (string.IsNullOrWhiteSpace(subscription.Currency))
        {
            siteCurrency ??= await GetSiteCurrencyAsync(cancellationToken);
        }

        return ToSubscription(subscription, siteCurrency);
    }

    private async Task<string> GetSiteCurrencyAsync(CancellationToken cancellationToken) =>
        GetCurrency(await maxio.GetSiteAsync(cancellationToken));

    private static string GetCurrency(MaxioSite site) => string.IsNullOrWhiteSpace(site.Currency)
        ? throw MaxioException.InvalidResponse("read site currency")
        : site.Currency;

    private static bool CanSubscribe(MaxioProduct product) => product.ArchivedAt is null && product.RequireCreditCard == false;

    private static string CustomerReference(string userId) => $"eshop-user-{userId}";

    private static string SubscriptionReference(string userId, string planHandle)
    {
        // A fixed-length reference survives retries, process restarts and catalog re-seeds.
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes($"{userId}\n{planHandle}"));
        return $"eshop-subscription-{Convert.ToHexString(digest)}";
    }

    private static SubscriptionPlan ToPlan(MaxioProduct product, string currency)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name)
            || product.PriceInCents is not >= 0 || product.Interval is not > 0 || string.IsNullOrWhiteSpace(product.IntervalUnit))
        {
            throw MaxioException.InvalidResponse("read plan details");
        }

        return new SubscriptionPlan(product.Handle, product.Name, product.Description, product.PriceInCents.Value,
            currency, product.Interval.Value, product.IntervalUnit);
    }

    private static AccountSubscription ToSubscription(MaxioSubscription subscription, string? siteCurrency)
    {
        var product = subscription.Product;
        var currency = string.IsNullOrWhiteSpace(subscription.Currency) ? siteCurrency : subscription.Currency;
        if (subscription.Id <= 0 || string.IsNullOrWhiteSpace(subscription.State) || subscription.ProductPriceInCents is not >= 0
            || string.IsNullOrWhiteSpace(currency) || product is null || string.IsNullOrWhiteSpace(product.Handle)
            || string.IsNullOrWhiteSpace(product.Name) || product.Interval is not > 0 || string.IsNullOrWhiteSpace(product.IntervalUnit))
        {
            throw MaxioException.InvalidResponse("read subscription details");
        }

        return new AccountSubscription(subscription.Id, product.Handle, product.Name, subscription.ProductPriceInCents.Value,
            currency, product.Interval.Value, product.IntervalUnit, subscription.State, subscription.NextAssessmentAt);
    }
}
