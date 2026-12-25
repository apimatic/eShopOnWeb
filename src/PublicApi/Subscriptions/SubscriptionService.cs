using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken ct);
    Task<IReadOnlyList<ShopperSubscription>> ListMySubscriptionsAsync(string userId, CancellationToken ct);
    Task<(ShopperSubscription Subscription, bool Created)> SubscribeAsync(ApplicationUser user, string handle, CancellationToken ct);
}

internal sealed class SubscriptionService(MaxioClient maxio, IEnrollmentReservations reservations, IOptions<MaxioOptions> options)
    : ISubscriptionService
{
    // Same-process double-clicks wait for the first response. The database, not these locks,
    // provides safety across instances or after a crash.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1)).ToArray();

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken ct)
    {
        var site = await maxio.ReadSiteAsync(ct);
        var products = await maxio.ListProductsAsync(ct);
        return products.OrderBy(product => product.Name, StringComparer.Ordinal)
            .Select(product => new SubscriptionPlan(product.Handle!, product.Name, product.Description,
                product.PriceInCents!.Value, site.Currency, product.Interval!.Value, product.IntervalUnit!, SupportsSignup(product)))
            .ToArray();
    }

    public async Task<IReadOnlyList<ShopperSubscription>> ListMySubscriptionsAsync(string userId, CancellationToken ct)
    {
        await maxio.ReadSiteAsync(ct);
        var reference = CustomerReference(userId);
        var customer = await maxio.FindCustomerAsync(reference, ct);
        if (customer is null) return Array.Empty<ShopperSubscription>();

        var subscriptions = await maxio.ListCustomerSubscriptionsAsync(customer.Id, ct);
        return subscriptions.Select(entry => ToShopperSubscription(entry?.Subscription, reference, customer.Id)).ToArray();
    }

    public async Task<(ShopperSubscription Subscription, bool Created)> SubscribeAsync(ApplicationUser user, string handle, CancellationToken ct)
    {
        var site = await maxio.ReadSiteAsync(ct);
        var customerReference = CustomerReference(user.Id);
        var reference = Reference("sub", user.Id, options.Value.ProductFamilyHandle!, handle);
        var reservationId = FormattableString.Invariant($"{site.Id}:{reference}");
        var gate = Gates[(int)((uint)StringComparer.Ordinal.GetHashCode(reservationId) % (uint)Gates.Length)];
        await gate.WaitAsync(ct);
        try
        {
            var existing = await maxio.FindSubscriptionAsync(reference, ct);
            if (existing is not null) return (VerifyEnrollment(existing, reference, customerReference), false);

            var catalog = await maxio.ListProductsAsync(ct);
            var product = catalog.FirstOrDefault(product => product.Handle == handle);
            if (product is null)
                throw new BillingException(StatusCodes.Status404NotFound, "This subscription plan is not available.");
            if (!SupportsSignup(product))
                throw new BillingException(StatusCodes.Status422UnprocessableEntity, "This plan requires details that this signup flow does not collect.");

            var customer = await EnsureCustomerAsync(user, customerReference, ct);
            if (!await reservations.TryReserveAsync(reservationId, ct))
            {
                // Another instance may have finished since the first lookup. A miss does not authorize a second write.
                existing = await maxio.FindSubscriptionAsync(reference, ct);
                if (existing is null) throw BillingException.Pending();
                return (VerifyEnrollment(existing, reference, customerReference, customer.Id), false);
            }

            // Once reserved, try to finish the write even if the shopper closes the connection.
            // The HTTP client still enforces a timeout. Any subsequent request reconciles by reference.
            // This flow does not collect payment details. Use invoice-based collection on Maxio's
            // current Relationship Invoicing architecture, rather than inheriting automatic charging.
            var created = await maxio.CreateSubscriptionAsync(
                new NewMaxioSubscription(handle, customer.Id, reference, "remittance"), CancellationToken.None);
            if (created.Product?.Handle != handle || created.ProductPriceInCents is null || string.IsNullOrWhiteSpace(created.Currency))
                throw BillingException.InvalidResponse();
            return (VerifyEnrollment(created, reference, customerReference, customer.Id), true);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(ApplicationUser user, string reference, CancellationToken ct)
    {
        var existing = await maxio.FindCustomerAsync(reference, ct);
        if (existing is not null) return existing;
        if (string.IsNullOrWhiteSpace(user.Email))
            throw new BillingException(StatusCodes.Status422UnprocessableEntity, "Your account needs an email address to subscribe.");

        // ASP.NET Identity in this app has no first/last-name profile. Maxio requires both.
        var displayName = user.UserName?.Split('@', 2)[0];
        var name = string.IsNullOrWhiteSpace(displayName) ? "Online" : displayName;
        try
        {
            return await maxio.CreateCustomerAsync(new NewMaxioCustomer(name, "Shopper", user.Email, reference), ct);
        }
        catch (BillingException)
        {
            // Maxio documents a unique customer reference. A concurrent winner or a lost
            // create response may already have established the customer; only accept an exact match.
            var reconciled = await maxio.FindCustomerAsync(reference, ct);
            if (reconciled is not null) return reconciled;
            throw;
        }
    }

    private static bool SupportsSignup(MaxioProduct product) => product.RequireCreditCard != true
        && product.RequireBillingAddress != true && product.RequireShippingAddress != true;

    private static string CustomerReference(string userId) => Reference("user", userId);

    private static string Reference(string kind, params string[] parts)
        => $"eshop-{kind}-{Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts))).ToLowerInvariant()}";

    private static ShopperSubscription VerifyEnrollment(MaxioSubscription subscription, string reference, string customerReference,
        int? expectedCustomerId = null)
    {
        if (subscription.Reference != reference) throw BillingException.InvalidResponse();
        return ToShopperSubscription(subscription, customerReference, expectedCustomerId);
    }

    private static ShopperSubscription ToShopperSubscription(MaxioSubscription? subscription, string customerReference, int? expectedCustomerId)
    {
        if (subscription is not { Id: > 0, Customer: { Id: > 0 } customer }
            || customer.Reference != customerReference || (expectedCustomerId is not null && customer.Id != expectedCustomerId)
            || string.IsNullOrWhiteSpace(subscription.State))
            throw BillingException.InvalidResponse();

        return new ShopperSubscription(subscription.Id, subscription.Product?.Handle, subscription.Product?.Name,
            subscription.ProductPriceInCents, subscription.Currency, subscription.State, subscription.NextAssessmentAt);
    }
}
