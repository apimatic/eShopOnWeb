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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class SubscriptionBilling(MaxioClient maxio, EnrollmentReservations reservations,
    IOptions<MaxioOptions> options, IHostEnvironment environment, ILogger<SubscriptionBilling> logger) : ISubscriptionBilling
{
    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken ct)
    {
        var site = await GetSiteAsync(ct);
        var products = await GetProductsAsync(ct);
        return products.Where(CanEnroll).Select(p => new SubscriptionPlan(p.Handle!, p.Name, p.Description,
            p.PriceInCents!.Value, site.Currency, p.Interval!.Value, p.IntervalUnit!)).ToList();
    }

    public async Task<IReadOnlyList<ShopperSubscription>> GetMySubscriptionsAsync(string userId, CancellationToken ct)
    {
        if (environment.IsDevelopment())
            await GetSiteAsync(ct);

        var reference = CustomerReference(userId);
        var customer = await maxio.FindCustomerAsync(reference, ct);
        if (customer is null)
            return Array.Empty<ShopperSubscription>();

        ValidateCustomer(customer, reference);
        var subscriptions = await maxio.GetSubscriptionsAsync(customer.Id, ct);
        return subscriptions.Select(s => MapSubscription(s, customer)).ToList();
    }

    public async Task<(ShopperSubscription Subscription, bool Created)> SubscribeAsync(ApplicationUser user, string planHandle, CancellationToken ct)
    {
        var site = await GetSiteAsync(ct);
        var customerReference = CustomerReference(user.Id);
        var customer = await maxio.FindCustomerAsync(customerReference, ct);

        // Replays are based on the original handle even if the catalog has since changed.
        if (customer is not null)
        {
            ValidateCustomer(customer, customerReference);
            var previousReference = SubscriptionReference(EnrollmentKey(site.Id, customer.Id, planHandle));
            var previous = await maxio.FindSubscriptionAsync(previousReference, ct);
            if (previous is not null)
                return (previous.State == "pending" ? await ReconcileAsync(customer, previousReference, ct, previous)
                    : MapSubscription(previous, customer), false);
        }

        var products = await GetProductsAsync(ct);
        var product = products.FirstOrDefault(p => p.Handle == planHandle && CanEnroll(p));
        if (product is null)
            throw new BillingException(404, "That subscription plan is not available for no-card enrollment.");

        customer ??= await EnsureCustomerAsync(user, customerReference, ct);
        var key = EnrollmentKey(site.Id, customer.Id, planHandle);
        var reference = SubscriptionReference(key);
        var reservation = await reservations.TryReserveAsync(key, ct);
        if (reservation is null)
            return (await ReconcileAsync(customer, reference, ct), false);

        try
        {
            // Maxio does not replay the original response, and its uniqueness token expires. Only
            // the request that inserts the durable reservation may ever send this write.
            var subscription = await maxio.CreateSubscriptionAsync(customer.Id, product.Id, reference,
                site.RelationshipInvoicingEnabled ? "remittance" : "invoice", Guid.NewGuid().ToString("N"), CancellationToken.None);
            if (subscription.Reference != reference || subscription.Product?.Id != product.Id)
                throw MaxioClient.InvalidResponse();
            return (MapSubscription(subscription, customer), true);
        }
        catch (MaxioException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            await reservations.ReleaseRejectedAsync(reservation);
            throw new BillingException(422, "Maxio rejected the enrollment. The plan or customer may not be eligible.");
        }
        catch (MaxioException ex)
        {
            logger.LogWarning("Maxio enrollment {EnrollmentKey} could not be confirmed (upstream status {StatusCode}).",
                key, ex.StatusCode);
            return (await ReconcileAsync(customer, reference, ct), false);
        }
    }

    private async Task<MaxioSite> GetSiteAsync(CancellationToken ct)
    {
        var site = await maxio.GetSiteAsync(ct);
        if (site.Id <= 0 || string.IsNullOrWhiteSpace(site.Currency))
            throw MaxioClient.InvalidResponse();
        if (environment.IsDevelopment() && site.Test != true)
            throw new BillingException(503, "Development subscription billing requires a Maxio sandbox.");
        return site;
    }

    private async Task<List<MaxioProduct>> GetProductsAsync(CancellationToken ct)
    {
        var handle = options.Value.ProductFamilyHandle!;
        var family = await maxio.GetFamilyAsync(handle, ct);
        if (family.Id <= 0 || family.Handle != handle)
            throw MaxioClient.InvalidResponse();
        return await maxio.GetProductsAsync(family.Id, ct);
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(ApplicationUser user, string reference, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(user.Email))
            throw new BillingException(422, "Add an email address to your account before subscribing.");

        MaxioCustomer customer;
        try
        {
            customer = await maxio.CreateCustomerAsync(reference, user.Email, ct);
        }
        catch (MaxioException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // A racing request may have created the customer since the first lookup. Never adopt by email.
            var existing = await maxio.FindCustomerAsync(reference, ct);
            if (existing is null)
                throw new BillingException(422, "Maxio rejected the billing customer details.");
            customer = existing;
        }
        ValidateCustomer(customer, reference);
        return customer;
    }

    private async Task<ShopperSubscription> ReconcileAsync(MaxioCustomer customer, string reference, CancellationToken ct,
        MaxioSubscription? observed = null)
    {
        for (var i = observed is null ? 0 : 1; i < 4; i++)
        {
            if (i != 0)
                await Task.Delay(TimeSpan.FromMilliseconds(250 * i), ct);
            var subscription = await maxio.FindSubscriptionAsync(reference, ct);
            if (subscription is null)
                continue;
            observed = subscription;
            if (subscription.State != "pending")
                return MapSubscription(subscription, customer);
        }
        if (observed is not null)
            return MapSubscription(observed, customer);
        throw new BillingException(409, "Enrollment is pending confirmation. Check your subscriptions and try again later.");
    }

    private static bool CanEnroll(MaxioProduct p) => p.Id > 0 && p.ArchivedAt is null && p.RequireCreditCard == false
        && p.RequireBillingAddress != true && p.RequireShippingAddress != true
        && !string.IsNullOrWhiteSpace(p.Handle) && !string.IsNullOrWhiteSpace(p.Name) && p.PriceInCents >= 0
        && p.Interval > 0 && !string.IsNullOrWhiteSpace(p.IntervalUnit);

    private static void ValidateCustomer(MaxioCustomer customer, string reference)
    {
        if (customer.Id <= 0 || customer.Reference != reference)
            throw MaxioClient.InvalidResponse();
    }

    private static ShopperSubscription MapSubscription(MaxioSubscription s, MaxioCustomer expectedCustomer)
    {
        if (s.Id <= 0 || s.Customer?.Id != expectedCustomer.Id || s.Product is null ||
            string.IsNullOrWhiteSpace(s.Product.Name) || s.ProductPriceInCents is not >= 0 ||
            string.IsNullOrWhiteSpace(s.Currency) || string.IsNullOrWhiteSpace(s.State))
            throw MaxioClient.InvalidResponse();

        return new ShopperSubscription(s.Id, s.Product.Handle, s.Product.Name, s.ProductPriceInCents.Value,
            s.Currency, s.State, s.NextAssessmentAt);
    }

    private static string CustomerReference(string userId) => "eshoponweb-c-" + Hash(new[] { userId });
    private static string SubscriptionReference(string key) => "eshoponweb-s-" + key;
    private static string EnrollmentKey(int siteId, int customerId, string handle) => Hash(new { siteId, customerId, handle });
    private static string Hash<T>(T input) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(input))).ToLowerInvariant();
}
