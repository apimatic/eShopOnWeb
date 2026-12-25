using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Hosting;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class SubscriptionBilling(MaxioClient maxio, EnrollmentGate gate, IHostEnvironment environment) : ISubscriptionBilling
{
    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken ct)
    {
        var site = await ReadSiteAsync(ct);
        var plans = new List<SubscriptionPlan>();
        await foreach (var product in ListEnrollableProductsAsync(ct))
        {
            plans.Add(new SubscriptionPlan(product.Handle!, product.Name, product.Description, product.PriceInCents!.Value,
                site.Currency, product.Interval, product.IntervalUnit));
        }
        return plans;
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> ListSubscriptionsAsync(string userId, CancellationToken ct)
    {
        if (environment.IsDevelopment())
            await ReadSiteAsync(ct);

        var reference = CustomerReference(userId);
        var customer = await maxio.FindCustomerAsync(reference, ct);
        if (customer is null)
            return Array.Empty<SubscriptionDetails>();

        var subscriptions = await maxio.ListSubscriptionsAsync(VerifyCustomer(customer, reference).Id, ct);
        return subscriptions.Select(wrapper =>
        {
            var subscription = wrapper?.Subscription ?? throw BillingException.InvalidResponse();
            if (subscription.Customer?.Id != customer.Id)
                throw BillingException.InvalidResponse();
            return ToDetails(subscription);
        }).ToArray();
    }

    public async Task<(SubscriptionDetails Subscription, bool Created)> SubscribeAsync(string userId, string email,
        SubscribeRequest request, CancellationToken ct)
    {
        var handle = request.ProductHandle.Trim();
        var site = await ReadSiteAsync(ct);
        var customerReference = CustomerReference(userId);
        var subscriptionReference = Reference("subscription", site.Id, customerReference, handle);

        // Look up before validating today's offer: a retry must still find yesterday's signup.
        var existing = await FindOwnedSubscriptionAsync(subscriptionReference, customerReference, ct);
        if (existing is not null)
            return (existing, false);

        if (!await IsEnrollableAsync(handle, ct))
            throw new BillingException(StatusCodes.Status404NotFound, "This plan is not available for cardless enrollment.");

        var customer = await EnsureCustomerAsync(customerReference, email, request, ct);
        if (!await gate.TryReserveAsync(subscriptionReference, ct))
        {
            existing = await FindOwnedSubscriptionAsync(subscriptionReference, customerReference, ct);
            if (existing is not null)
                return (existing, false);

            throw new BillingException(StatusCodes.Status409Conflict,
                "Enrollment is not yet confirmed. Check your subscriptions or retry with the same plan.");
        }

        // Invoiced enrollment, not an automatic payment or a trial. No payment profile is collected.
        var collectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
        try
        {
            var subscription = await maxio.CreateSubscriptionAsync(
                new NewMaxioSubscription(handle, customer.Id, subscriptionReference, collectionMethod), ct);
            return (VerifySubscription(subscription, subscriptionReference, customerReference), true);
        }
        catch (BillingException exception)
        {
            existing = await FindOwnedSubscriptionAsync(subscriptionReference, customerReference, ct);
            if (existing is not null)
                return (existing, false);

            if (exception.StatusCode == StatusCodes.Status422UnprocessableEntity)
                await gate.ReleaseAsync(subscriptionReference, CancellationToken.None);

            // Unknown outcomes keep the durable reservation: a lookup miss cannot prove non-commit.
            throw;
        }
    }

    private async Task<MaxioSite> ReadSiteAsync(CancellationToken ct)
    {
        var site = await maxio.ReadSiteAsync(ct);
        if (site.Id <= 0 || string.IsNullOrWhiteSpace(site.Currency))
            throw BillingException.InvalidResponse();
        if (environment.IsDevelopment() && !site.Test)
            throw new BillingException(StatusCodes.Status503ServiceUnavailable, "Development billing requires a Maxio sandbox.");
        return site;
    }

    private async IAsyncEnumerable<MaxioProduct> ListEnrollableProductsAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        for (var page = 1; ; page++)
        {
            var products = await maxio.ListProductsAsync(page, ct);
            foreach (var wrapper in products)
            {
                var product = wrapper?.Product ?? throw BillingException.InvalidResponse();
                if (product.ArchivedAt is null && product.RequireCreditCard is false && !string.IsNullOrWhiteSpace(product.Handle))
                {
                    if (product.PriceInCents is null || product.Interval <= 0 || string.IsNullOrWhiteSpace(product.IntervalUnit) ||
                        string.IsNullOrWhiteSpace(product.Name))
                        throw BillingException.InvalidResponse();
                    yield return product;
                }
            }
            if (products.Length < MaxioClient.PageSize)
                yield break;
        }
    }

    private async Task<bool> IsEnrollableAsync(string handle, CancellationToken ct)
    {
        await foreach (var product in ListEnrollableProductsAsync(ct))
            if (string.Equals(product.Handle, handle, StringComparison.Ordinal))
                return true;
        return false;
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(string reference, string email, SubscribeRequest request, CancellationToken ct)
    {
        var existing = await maxio.FindCustomerAsync(reference, ct);
        if (existing is not null)
            return VerifyCustomer(existing, reference);

        try
        {
            var customer = await maxio.CreateCustomerAsync(
                new NewMaxioCustomer(request.FirstName.Trim(), request.LastName.Trim(), email, reference), ct);
            return VerifyCustomer(customer, reference);
        }
        catch (BillingException)
        {
            // Customer references are unique per Maxio's createCustomer contract (including across API hosts).
            existing = await maxio.FindCustomerAsync(reference, ct);
            if (existing is not null)
                return VerifyCustomer(existing, reference);
            throw;
        }
    }

    private async Task<SubscriptionDetails?> FindOwnedSubscriptionAsync(string reference, string customerReference, CancellationToken ct)
    {
        var subscription = await maxio.FindSubscriptionAsync(reference, ct);
        return subscription is null ? null : VerifySubscription(subscription, reference, customerReference);
    }

    private static MaxioCustomer VerifyCustomer(MaxioCustomer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference ? customer : throw BillingException.InvalidResponse();

    private static SubscriptionDetails VerifySubscription(MaxioSubscription subscription, string reference, string customerReference)
    {
        if (subscription.Reference != reference)
            throw BillingException.InvalidResponse();
        VerifyCustomer(subscription.Customer, customerReference);
        return ToDetails(subscription);
    }

    private static SubscriptionDetails ToDetails(MaxioSubscription subscription)
    {
        if (subscription.Id <= 0 || string.IsNullOrWhiteSpace(subscription.State) || string.IsNullOrWhiteSpace(subscription.Currency))
            throw BillingException.InvalidResponse();

        var product = subscription.Product;
        return new SubscriptionDetails(subscription.Id, product?.Handle, product?.Name, subscription.ProductPriceInCents,
            subscription.Currency, product?.Interval, product?.IntervalUnit, subscription.State, subscription.NextAssessmentAt);
    }

    private static string CustomerReference(string userId) => Reference("customer", userId);

    // Versioned, stable and opaque; no mutable usernames or emails in provider references.
    private static string Reference(params object[] parts) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new object[] { "eshoponweb-billing-v1", parts })));
}
