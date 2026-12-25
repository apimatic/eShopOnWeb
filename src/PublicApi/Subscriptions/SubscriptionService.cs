using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscriptionPlan(string? Handle, string Name, string? Description, long PriceInCents,
    string Currency, int Interval, string IntervalUnit);

public sealed record ShopperSubscription(long Id, SubscriptionPlan? Plan, string State, DateTimeOffset? NextBillingDate);

internal sealed record SignupResult(SignupStatus Status, ShopperSubscription? Subscription = null);
internal enum SignupStatus { Created, Existing, PlanNotFound, EmailRequired, Rejected, Unconfirmed }

internal sealed class SubscriptionService(MaxioClient maxio, CatalogContext catalog, ILogger<SubscriptionService> logger)
{
    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken ct)
    {
        var products = await maxio.GetProductsAsync(ct);
        var site = await maxio.GetSiteAsync(ct);
        return products.Where(IsOffered).Select(product => MapPlan(product, site.Currency, product.PriceInCents)).ToArray();
    }

    public async Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(ApplicationUser user, CancellationToken ct)
    {
        var customer = await maxio.FindCustomerAsync(CustomerReference(user), ct);
        if (customer is null) return Array.Empty<ShopperSubscription>();
        return (await maxio.GetSubscriptionsAsync(customer.Id, ct)).Select(MapSubscription).ToArray();
    }

    public async Task<SignupResult> SubscribeAsync(ApplicationUser user, string handle, CancellationToken ct)
    {
        var customerReference = CustomerReference(user);
        var reference = $"eshop-sub-{Digest($"{customerReference}:{handle}")}";
        var customer = await maxio.FindCustomerAsync(customerReference, ct);
        if (customer is not null && await FindSignupAsync(customer.Id, reference, ct) is { } prior)
            return new(SignupStatus.Existing, prior);

        var products = await maxio.GetProductsAsync(ct);
        if (!products.Any(product => product.Handle == handle && IsOffered(product)))
            return new(SignupStatus.PlanNotFound);

        // Automatic collection can attempt a charge at signup even when the plan doesn't require a card.
        var site = await maxio.GetSiteAsync(ct);
        var collectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
        if (customer is null)
        {
            if (string.IsNullOrWhiteSpace(user.Email)) return new(SignupStatus.EmailRequired);
            customer = await EnsureCustomerAsync(user.Email, customerReference, ct);
        }

        // The persisted primary key admits only one dispatcher across API instances. Never reuse a
        // dispatch slot on timeout or process restart: a missing record at Maxio is not proof of failure.
        var intentId = Digest($"{maxio.BaseAddress.AbsoluteUri.TrimEnd('/')}:{reference}");
        if (!await TryClaimDispatchAsync(intentId, customer.Id, reference, ct))
        {
            var existing = await FindSignupAsync(customer.Id, reference, ct);
            return existing is null ? new(SignupStatus.Unconfirmed) : new(SignupStatus.Existing, existing);
        }

        try
        {
            var created = await maxio.CreateSubscriptionAsync(customer.Id, handle, reference, collectionMethod, ct);
            return new(SignupStatus.Created, MapSubscription(created));
        }
        catch (MaxioException ex)
        {
            logger.LogWarning("Confirming the outcome of Maxio signup dispatch {DispatchId} after an unsuccessful response", intentId);
            var existing = await FindSignupAsync(customer.Id, reference, ct);
            if (existing is not null) return new(SignupStatus.Existing, existing);
            return new(ex.StatusCode == HttpStatusCode.UnprocessableEntity ? SignupStatus.Rejected : SignupStatus.Unconfirmed);
        }
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(string email, string reference, CancellationToken ct)
    {
        try
        {
            return await maxio.CreateCustomerAsync(email, reference, ct);
        }
        catch (MaxioException)
        {
            // Maxio enforces uniqueness on customer references. Recover a concurrent or timed-out create.
            var existing = await maxio.FindCustomerAsync(reference, ct);
            if (existing is not null) return existing;
            throw;
        }
    }

    private async Task<ShopperSubscription?> FindSignupAsync(long customerId, string reference, CancellationToken ct)
    {
        var matches = (await maxio.GetSubscriptionsAsync(customerId, ct))
            .Where(subscription => subscription.Reference == reference).Take(2).ToArray();
        if (matches.Length > 1) throw new MaxioException();
        // Do not compare today's product handle here: a plan may have been renamed or changed upstream.
        return matches.Length == 1 ? MapSubscription(matches[0]) : null;
    }

    private async Task<bool> TryClaimDispatchAsync(string id, long customerId, string reference, CancellationToken ct)
    {
        if (await catalog.SubscriptionSignups.AnyAsync(signup => signup.Id == id, ct)) return false;
        var entry = catalog.SubscriptionSignups.Add(new()
        {
            Id = id, MaxioCustomerId = customerId, MaxioReference = reference, StartedAt = DateTimeOffset.UtcNow
        });
        try
        {
            await catalog.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException || ex is ArgumentException && catalog.Database.IsInMemory())
        {
            entry.State = EntityState.Detached;
            if (await catalog.SubscriptionSignups.AnyAsync(signup => signup.Id == id, ct)) return false;
            throw;
        }
    }

    private static bool IsOffered(MaxioProduct product) => !string.IsNullOrWhiteSpace(product.Handle) &&
        product.ArchivedAt is null && !product.RequireCreditCard;

    private static SubscriptionPlan MapPlan(MaxioProduct product, string currency, long price) =>
        new(product.Handle, product.Name, product.Description, price, currency, product.Interval, product.IntervalUnit);

    private static ShopperSubscription MapSubscription(MaxioSubscription subscription) =>
        new(subscription.Id,
            subscription.Product is { } product
                ? MapPlan(product, subscription.Currency, subscription.ProductPriceInCents ?? throw new MaxioException())
                : null,
            subscription.State, subscription.NextAssessmentAt);

    private static string CustomerReference(ApplicationUser user) => $"eshop-user-{Digest(user.Id)}";
    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
