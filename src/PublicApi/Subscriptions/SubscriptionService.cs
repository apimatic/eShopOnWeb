using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscriptionPlanDto(string Handle, string Name, string? Description, long PriceInCents,
    string Currency, int Interval, string IntervalUnit);

public sealed record SubscriptionDto(long Id, string PlanHandle, string PlanName, long PriceInCents,
    string Currency, string State, DateTimeOffset? NextBillingDate);

public sealed record SubscribeRequest(string? PlanHandle);

internal sealed class SubscriptionService(MaxioClient maxio, AppIdentityDbContext db, EnrollmentLocks locks)
{
    public async Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken ct)
    {
        var products = await maxio.ListProductsAsync(ct);
        var site = await maxio.GetSiteAsync(ct);
        return products.Where(IsAvailable).Select(product =>
        {
            if (string.IsNullOrEmpty(product.Name) || product.PriceInCents is not long price ||
                product.Interval is not > 0 || string.IsNullOrEmpty(product.IntervalUnit))
                throw new MaxioException("listProductsForProductFamily");
            return new SubscriptionPlanDto(product.Handle!, product.Name, product.Description, price,
                site.Currency, product.Interval.Value, product.IntervalUnit);
        }).ToArray();
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetSubscriptionsAsync(string userId, CancellationToken ct)
    {
        var family = maxio.FamilyHandle;
        var customer = await maxio.FindCustomerAsync(CustomerReference(userId), ct);
        if (customer is null) return Array.Empty<SubscriptionDto>();

        var subscriptions = await maxio.ListSubscriptionsAsync(customer.Id, ct);
        return subscriptions.Where(subscription => subscription.Product?.ProductFamily?.Handle == family)
            .Select(subscription => ToDto(subscription, customer.Id)).ToArray();
    }

    public async Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(ApplicationUser user, string planHandle,
        CancellationToken ct)
    {
        var customerReference = CustomerReference(user.Id);
        var reference = $"eshop-sub-{Digest($"{customerReference}:{planHandle}")}";
        var site = await maxio.GetSiteAsync(ct);
        var reservationId = FormattableString.Invariant($"{site.Id}:{reference}");

        // The SQL primary key is the cross-replica fence. This lock also lets double-clicks
        // in one process wait for the first result, including with the in-memory provider.
        var gate = locks.For(customerReference);
        await gate.WaitAsync(ct);
        try
        {
            var customer = await maxio.FindCustomerAsync(customerReference, ct);
            var existing = await maxio.FindSubscriptionAsync(reference, ct);
            if (existing is not null)
                return (VerifyEnrollment(existing, customer, customerReference, planHandle), false);

            var products = await maxio.ListProductsAsync(ct);
            if (!products.Any(product => IsAvailable(product) && product.Handle == planHandle))
                throw new PlanUnavailableException();

            if (customer is null && string.IsNullOrWhiteSpace(user.Email))
                throw new BillingEmailRequiredException();

            var reservation = new SubscriptionEnrollment { Id = reservationId, ReservedAt = DateTimeOffset.UtcNow };
            if (!await TryReserveAsync(reservation, ct))
            {
                // A missing Maxio record cannot prove that an in-flight create failed. Never resend it.
                var reconciled = await maxio.FindSubscriptionAsync(reference, ct);
                if (reconciled is null) throw new EnrollmentPendingException();
                return (VerifyEnrollment(reconciled, customer, customerReference, planHandle), false);
            }

            try
            {
                var created = await maxio.CreateSubscriptionAsync(customer, customerReference, user.Email, site, planHandle, reference, ct);
                return (VerifyEnrollment(created, customer, customerReference, planHandle), true);
            }
            catch (MaxioException ex) when (ex.ValidationError)
            {
                // Only a documented validation rejection is safe to let a later request try again.
                db.SubscriptionEnrollments.Remove(reservation);
                await db.SaveChangesAsync(ct);
                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<bool> TryReserveAsync(SubscriptionEnrollment reservation, CancellationToken ct)
    {
        if (await db.SubscriptionEnrollments.AsNoTracking().AnyAsync(item => item.Id == reservation.Id, ct))
            return false;
        db.SubscriptionEnrollments.Add(reservation);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            db.Entry(reservation).State = EntityState.Detached;
            // Another replica may have inserted the primary key between the read and write.
            if (await db.SubscriptionEnrollments.AsNoTracking().AnyAsync(item => item.Id == reservation.Id, ct))
                return false;
            throw;
        }
    }

    private bool IsAvailable(MaxioClient.Product product) => product.ProductFamily?.Handle == maxio.FamilyHandle &&
        !string.IsNullOrEmpty(product.Handle) && product.ArchivedAt is null && product.RequireCreditCard == false;

    private SubscriptionDto VerifyEnrollment(MaxioClient.Subscription subscription, MaxioClient.Customer? customer,
        string customerReference, string planHandle)
    {
        if (subscription.Customer is not { Id: > 0 } owner || owner.Reference != customerReference ||
            (customer is not null && customer.Id != owner.Id) || subscription.Product?.Handle != planHandle ||
            subscription.Product.ProductFamily?.Handle != maxio.FamilyHandle)
            throw new MaxioException("verifySubscriptionOwnership");
        return ToDto(subscription, owner.Id);
    }

    private static SubscriptionDto ToDto(MaxioClient.Subscription subscription, long customerId)
    {
        if (subscription.Customer?.Id != customerId || string.IsNullOrEmpty(subscription.Product?.Handle) ||
            string.IsNullOrEmpty(subscription.Product.Name) || subscription.ProductPriceInCents is not long price ||
            string.IsNullOrEmpty(subscription.Currency) || string.IsNullOrEmpty(subscription.State))
            throw new MaxioException("mapSubscription");

        return new SubscriptionDto(subscription.Id, subscription.Product.Handle, subscription.Product.Name, price,
            subscription.Currency, subscription.State, subscription.NextAssessmentAt);
    }

    private static string CustomerReference(string userId) => $"eshop-user-{Digest(userId)}";
    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}

internal sealed class EnrollmentLocks
{
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    public SemaphoreSlim For(string key) => _locks[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)_locks.Length];
}

internal sealed class PlanUnavailableException : Exception;
internal sealed class BillingEmailRequiredException : Exception;
internal sealed class EnrollmentPendingException : Exception;
