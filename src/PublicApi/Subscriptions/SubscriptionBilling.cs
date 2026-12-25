using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class SubscriptionBilling(MaxioClient maxio, EnrollmentReservations reservations,
    IOptions<MaxioOptions> settings, IHostEnvironment environment, TimeProvider clock)
{
    // Maxio retains uniqueness tokens for at least 60 minutes. Leave headroom for
    // transport delays/clock skew, and never replace a token after an ambiguous write.
    private static readonly TimeSpan RetryWindow = TimeSpan.FromMinutes(45);
    private string? FamilyHandle => settings.Value.ProductFamilyHandle;

    public async Task<SubscriptionPlansResponse> ListPlansAsync(CancellationToken ct)
    {
        var site = await GetSiteAsync(ct);
        var families = await maxio.ListFamiliesAsync(ct);
        var family = families.Select(x => x?.ProductFamily).FirstOrDefault(x => x?.Handle == FamilyHandle);
        if (family is null || family.Id <= 0)
            throw new MaxioBillingException(503, "The subscription plan catalog is not configured at the billing provider.");

        const int pageSize = 200;
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; ; page++)
        {
            var products = await maxio.ListProductsAsync(family.Id, page, pageSize, ct);
            foreach (var row in products)
            {
                var plan = row?.Product ?? throw MaxioBillingException.InvalidResponse();
                if (IsAvailable(plan))
                    plans.Add(new(plan.Handle, plan.Name, plan.Description, plan.PriceInCents!.Value,
                        site.Currency, plan.Interval, plan.IntervalUnit));
            }
            if (products.Length < pageSize)
                return new(plans.DistinctBy(p => p.Handle).OrderBy(p => p.PriceInCents).ThenBy(p => p.Handle, StringComparer.Ordinal).ToArray());
        }
    }

    public async Task<MySubscriptionsResponse> ListMineAsync(ApplicationUser user, CancellationToken ct)
    {
        await GetSiteAsync(ct);
        var customer = await FindCustomerAsync(CustomerReference(user), ct);
        if (customer is null)
            return new(Array.Empty<ShopperSubscription>());

        var subscriptions = await maxio.ListSubscriptionsAsync(customer.Id, ct);
        return new(subscriptions.Select(x => x?.Subscription ?? throw MaxioBillingException.InvalidResponse())
            .Where(x => x.Product?.ProductFamily?.Handle == FamilyHandle)
            .Select(x => ToShopperSubscription(x, customer.Id)).OrderByDescending(x => x.Id).ToArray());
    }

    public async Task<ShopperSubscription> SubscribeAsync(ApplicationUser user, string handle, CancellationToken ct)
    {
        var site = await GetSiteAsync(ct);
        var plan = await maxio.FindProductAsync(handle, ct);
        if (plan is null || plan.Handle != handle || !IsAvailable(plan))
            throw new MaxioBillingException(404, "The requested subscription plan is not available.");

        // Bind both the provider reference and durable reservation to this site, user, and plan.
        var key = StableKey(site.Id, user.Id, plan.Handle);
        var reference = "eshop-sub-" + key;
        var customer = await EnsureCustomerAsync(user, ct);
        var existing = await FindEnrollmentAsync(reference, plan.Handle, customer.Id, ct);
        if (existing is not null)
            return await ConfirmWhenReadyAsync(existing, reference, customer.Id, ct);

        var reservation = await reservations.GetOrReserveAsync(key, ct);
        if (clock.GetUtcNow() - reservation.ReservedAt >= RetryWindow)
            throw PendingEnrollment();

        try
        {
            var subscription = await maxio.CreateSubscriptionAsync(new(customer.Id, plan.Handle, reference,
                site.RelationshipInvoicingEnabled == false ? "invoice" : "remittance"), reservation.Token, ct);
            var confirmed = ConfirmEnrollment(subscription, reference, plan.Handle, customer.Id);
            return await ConfirmWhenReadyAsync(confirmed, reference, customer.Id, ct);
        }
        catch (MaxioBillingException ex) when (ex.UpstreamStatus == HttpStatusCode.Conflict || ex.StatusCode == 503)
        {
            // 409 signifies receipt, not success. A disconnected client may also have completed the write.
            var observed = await FindEnrollmentAsync(reference, plan.Handle, customer.Id, ct)
                ?? throw (ex.UpstreamStatus == HttpStatusCode.Conflict ? PendingEnrollment() : ex);
            return await ConfirmWhenReadyAsync(observed, reference, customer.Id, ct);
        }
        catch (MaxioBillingException ex) when (ex.UpstreamStatus == HttpStatusCode.UnprocessableEntity)
        {
            await reservations.ClearRejectedAsync(reservation, ct);
            throw new MaxioBillingException(422, "The billing provider rejected this enrollment.", ex.UpstreamStatus);
        }
    }

    private async Task<MaxioSite> GetSiteAsync(CancellationToken ct)
    {
        var site = await maxio.GetSiteAsync(ct);
        if (site.Id <= 0 || string.IsNullOrWhiteSpace(site.Currency))
            throw MaxioBillingException.InvalidResponse();
        if (environment.IsDevelopment() && !site.Test)
            throw new MaxioBillingException(503, "Development subscription billing requires a Maxio test site.");
        return site;
    }

    private bool IsAvailable(MaxioProduct product) => product.ProductFamily?.Handle == FamilyHandle
        && product.ArchivedAt is null && !string.IsNullOrWhiteSpace(product.Handle) && !string.IsNullOrWhiteSpace(product.Name)
        && product.PriceInCents is >= 0 && product.Interval > 0 && product.IntervalUnit is "day" or "month"
        && product.RequireCreditCard == false && product.RequireBillingAddress != true && product.RequireShippingAddress != true;

    private async Task<MaxioCustomer> EnsureCustomerAsync(ApplicationUser user, CancellationToken ct)
    {
        var reference = CustomerReference(user);
        var existing = await FindCustomerAsync(reference, ct);
        if (existing is not null)
            return existing;
        if (string.IsNullOrWhiteSpace(user.Email))
            throw new MaxioBillingException(422, "Your eShop account needs an email address to subscribe.");

        try
        {
            // Identity does not store names; never accept an email or customer ID from the caller.
            var customer = await maxio.CreateCustomerAsync(new(reference, "eShop", "Shopper", user.Email), ct);
            return ConfirmCustomer(customer, reference);
        }
        catch (MaxioBillingException ex) when (ex.UpstreamStatus == HttpStatusCode.UnprocessableEntity || ex.StatusCode == 503)
        {
            return await FindCustomerAsync(reference, ct) ?? throw (ex.UpstreamStatus == HttpStatusCode.UnprocessableEntity
                ? new MaxioBillingException(422, "The billing provider could not use this account's billing details.", ex.UpstreamStatus) : ex);
        }
    }

    private async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var customer = await maxio.FindCustomerAsync(reference, ct);
        return customer is null ? null : ConfirmCustomer(customer, reference);
    }

    private static MaxioCustomer ConfirmCustomer(MaxioCustomer customer, string reference) =>
        customer.Id > 0 && customer.Reference == reference ? customer : throw MaxioBillingException.InvalidResponse();

    private async Task<ShopperSubscription?> FindEnrollmentAsync(string reference, string handle, long customerId, CancellationToken ct)
    {
        var subscription = await maxio.FindSubscriptionAsync(reference, ct);
        return subscription is null ? null : ConfirmEnrollment(subscription, reference, handle, customerId);
    }

    private async Task<ShopperSubscription> ConfirmWhenReadyAsync(ShopperSubscription subscription, string reference,
        long customerId, CancellationToken ct)
    {
        // A competing request can see Maxio's transient Pending state before the signup commits.
        for (var poll = 0; poll < 3 && subscription.State == "pending"; poll++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250), clock, ct);
            subscription = await FindEnrollmentAsync(reference, subscription.PlanHandle, customerId, ct) ?? subscription;
        }
        return subscription;
    }

    private static ShopperSubscription ConfirmEnrollment(MaxioSubscription subscription, string reference, string handle, long customerId) =>
        subscription.Reference == reference && subscription.Product?.Handle == handle
            ? ToShopperSubscription(subscription, customerId) : throw MaxioBillingException.InvalidResponse();

    private static ShopperSubscription ToShopperSubscription(MaxioSubscription subscription, long customerId)
    {
        if (subscription.Customer?.Id != customerId || subscription.Id <= 0 || subscription.Product is not { } product
            || string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name)
            || subscription.ProductPriceInCents is not >= 0 || string.IsNullOrWhiteSpace(subscription.State)
            || string.IsNullOrWhiteSpace(subscription.Currency))
            throw MaxioBillingException.InvalidResponse();

        return new(subscription.Id, product.Handle, product.Name, subscription.ProductPriceInCents.Value,
            subscription.Currency, subscription.State, subscription.NextAssessmentAt);
    }

    private static string CustomerReference(ApplicationUser user) => "eshop-user-" + StableKey(user.Id);
    private static string StableKey(params object[] identity) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(identity))).ToLowerInvariant();
    private static MaxioBillingException PendingEnrollment() => new(409,
        "This enrollment is unconfirmed. Check My Subscriptions before retrying. If it remains unconfirmed, contact support.");
}
