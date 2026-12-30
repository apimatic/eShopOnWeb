using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed class SubscriptionBilling
{
    private const int ProductPageSize = 200;
    private static readonly TimeSpan[] ConfirmationDelays =
    {
        TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1)
    };
    private readonly MaxioClient _maxio;
    private readonly string _familyHandle;

    public SubscriptionBilling(MaxioClient maxio, IOptions<MaxioOptions> options)
    {
        _maxio = maxio;
        _familyHandle = options.Value.ProductFamilyHandle!;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var site = await GetSiteAsync(cancellationToken);
        var currency = site.Currency ?? throw InvalidResponse();
        var productsPath = $"product_families/handle:{Uri.EscapeDataString(_familyHandle)}/products.json";
        var plans = new List<SubscriptionPlan>();

        for (var page = 1; ; page++)
        {
            var products = await _maxio.GetAsync<MaxioProductResponse[]>(
                $"{productsPath}?page={page}&per_page={ProductPageSize}", cancellationToken);
            plans.AddRange(products.Select(item => item.Product ?? throw InvalidResponse())
                .Where(product => product.IsAvailable)
                .Select(product => new SubscriptionPlan(product.Handle ?? throw InvalidResponse(),
                    product.Name ?? throw InvalidResponse(), product.Description,
                    product.PriceInCents ?? throw InvalidResponse(), currency,
                    product.Interval ?? throw InvalidResponse(), product.IntervalUnit ?? throw InvalidResponse())));

            if (products.Length < ProductPageSize)
            {
                return plans;
            }
        }
    }

    public async Task<(SubscriptionDetails Subscription, bool Created)?> SubscribeAsync(ApplicationUser user,
        SubscribeRequest request, CancellationToken cancellationToken)
    {
        var handle = request.PlanHandle.Trim();
        var customerReference = $"eshop-customer-{ReferenceHash(user.Id)}";
        // A customer can enroll once per plan. Maxio enforces reference uniqueness across API instances.
        var subscriptionReference = $"eshop-subscription-{ReferenceHash($"{customerReference}:{handle}")}";
        var existing = await FindSubscriptionAsync(subscriptionReference, cancellationToken);
        if (existing is not null)
        {
            return (await ConfirmEnrollmentAsync(existing, customerReference, cancellationToken), false);
        }

        var response = await _maxio.FindAsync<MaxioProductResponse>(
            $"products/handle/{Uri.EscapeDataString(handle)}.json", cancellationToken);
        var product = response?.Product;
        if (product is null || !product.IsAvailable || product.Handle != handle ||
            product.ProductFamily?.Handle != _familyHandle)
        {
            return null;
        }

        var site = await GetSiteAsync(cancellationToken);
        var collectionMethod = (site.RelationshipInvoicingEnabled ?? throw InvalidResponse()) ? "remittance" : "invoice";
        var customer = await GetOrCreateCustomerAsync(user, request, customerReference, cancellationToken);

        try
        {
            var created = await _maxio.PostAsync<MaxioSubscriptionResponse>("subscriptions.json", new
            {
                subscription = new
                {
                    product_handle = product.Handle,
                    customer_id = customer.Id,
                    reference = subscriptionReference,
                    payment_collection_method = collectionMethod,
                    receives_invoice_emails = site.Test == true ? false : (bool?)null
                }
            }, cancellationToken);
            return (await ConfirmEnrollmentAsync(created.Subscription ?? throw InvalidResponse(), customerReference,
                cancellationToken), true);
        }
        catch (MaxioException ex) when (ex.UpstreamStatus == HttpStatusCode.UnprocessableEntity)
        {
            existing = await FindSubscriptionAsync(subscriptionReference, cancellationToken);
            if (existing is not null)
            {
                return (await ConfirmEnrollmentAsync(existing, customerReference, cancellationToken), false);
            }

            throw new MaxioException("Maxio could not enroll this account in the selected plan.",
                StatusCodes.Status422UnprocessableEntity, ex.UpstreamStatus);
        }
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> ListSubscriptionsAsync(string userId,
        CancellationToken cancellationToken)
    {
        var reference = $"eshop-customer-{ReferenceHash(userId)}";
        var customer = await FindCustomerAsync(reference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDetails>();
        }

        var subscriptions = await _maxio.GetAsync<MaxioSubscriptionResponse[]>(
            $"customers/{customer.Id}/subscriptions.json", cancellationToken);
        return subscriptions.Select(item => item.Subscription ?? throw InvalidResponse())
            .Where(subscription => subscription.Product is not null)
            .Select(subscription => ToDetails(subscription, reference))
            .ToArray();
    }

    private async Task<MaxioCustomer> GetOrCreateCustomerAsync(ApplicationUser user, SubscribeRequest request,
        string reference, CancellationToken cancellationToken)
    {
        var existing = await FindCustomerAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            throw new MaxioException("Add an email address to your account before subscribing.",
                StatusCodes.Status422UnprocessableEntity);
        }

        try
        {
            var created = await _maxio.PostAsync<MaxioCustomerResponse>("customers.json", new
            {
                customer = new
                {
                    email = user.Email,
                    first_name = string.IsNullOrWhiteSpace(request.FirstName) ? user.Email.Split('@')[0] : request.FirstName.Trim(),
                    last_name = string.IsNullOrWhiteSpace(request.LastName) ? "Customer" : request.LastName.Trim(),
                    reference
                }
            }, cancellationToken);
            return ValidateCustomer(created.Customer, reference);
        }
        catch (MaxioException ex) when (ex.UpstreamStatus == HttpStatusCode.UnprocessableEntity)
        {
            existing = await FindCustomerAsync(reference, cancellationToken);
            if (existing is not null)
            {
                return existing;
            }

            throw new MaxioException("Maxio could not create a billing account with these customer details.",
                StatusCodes.Status422UnprocessableEntity, ex.UpstreamStatus);
        }
    }

    private async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken) =>
        (await _maxio.GetAsync<MaxioSiteResponse>("site.json", cancellationToken)).Site ?? throw InvalidResponse();

    private async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var result = await _maxio.FindAsync<MaxioCustomerResponse>($"customers/lookup.json?reference={reference}",
            cancellationToken);
        return result is null ? null : ValidateCustomer(result.Customer, reference);
    }

    private async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var result = await _maxio.FindAsync<MaxioSubscriptionResponse>($"subscriptions/lookup.json?reference={reference}",
            cancellationToken);
        return result is null ? null : result.Subscription ?? throw InvalidResponse();
    }

    private async Task<SubscriptionDetails> ConfirmEnrollmentAsync(MaxioSubscription subscription,
        string customerReference, CancellationToken cancellationToken)
    {
        var details = ToDetails(subscription, customerReference);
        foreach (var delay in ConfirmationDelays)
        {
            if (details.State != "pending")
            {
                break;
            }

            // The reference may be visible to another request before Maxio has completed signup.
            await Task.Delay(delay, cancellationToken);
            var result = await _maxio.GetAsync<MaxioSubscriptionResponse>($"subscriptions/{details.Id}.json", cancellationToken);
            details = ToDetails(result.Subscription ?? throw InvalidResponse(), customerReference);
        }

        return details;
    }

    private static MaxioCustomer ValidateCustomer(MaxioCustomer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference ? customer : throw InvalidResponse();

    private static SubscriptionDetails ToDetails(MaxioSubscription subscription, string reference)
    {
        ValidateCustomer(subscription.Customer, reference);
        if (subscription.Id <= 0)
        {
            throw InvalidResponse();
        }

        var product = subscription.Product ?? throw InvalidResponse();
        var state = subscription.State ?? throw InvalidResponse();
        var nextBillingAt = subscription.CancelAtEndOfPeriod == true || state is "canceled" or "expired" or "failed_to_create"
            ? null
            : subscription.CurrentPeriodEndsAt;
        return new SubscriptionDetails(subscription.Id, product.Handle ?? throw InvalidResponse(),
            product.Name ?? throw InvalidResponse(), subscription.ProductPriceInCents ?? throw InvalidResponse(),
            subscription.Currency ?? throw InvalidResponse(), state, nextBillingAt);
    }

    private static string ReferenceHash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static MaxioException InvalidResponse() => new("Maxio returned an incomplete billing response.");
}
