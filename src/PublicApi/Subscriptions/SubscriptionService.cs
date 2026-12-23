using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

// Also serializes operations for the in-memory provider, which does not enforce indexes.
public sealed class EnrollmentLock { public SemaphoreSlim Gate { get; } = new(1, 1); }

public sealed class SubscriptionService
{
    private readonly MaxioClient _maxio;
    private readonly AppIdentityDbContext _db;
    private readonly EnrollmentLock _lock;
    public SubscriptionService(MaxioClient maxio, AppIdentityDbContext db, EnrollmentLock enrollmentLock)
        => (_maxio, _db, _lock) = (maxio, db, enrollmentLock);

    private static string CustomerReference(ApplicationUser user) => "eshop-user-" + user.Id;

    public async Task<SubscriptionView?> Subscribe(ApplicationUser user, string handle, CancellationToken ct)
    {
        var plans = await _maxio.Plans(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.OrdinalIgnoreCase));
        if (plan == null) throw new InvalidPlanException();
        if (string.IsNullOrWhiteSpace(user.Email)) throw new MissingEmailException();

        await _lock.Gate.WaitAsync(ct);
        try
        {
            var customer = await _maxio.EnsureCustomer(CustomerReference(user), user.Email, ct);
            if (customer.Id <= 0 || customer.Reference != CustomerReference(user)) throw new MaxioException(HttpStatusCode.BadGateway);
            var reservation = await _db.SubscriptionEnrollments.SingleOrDefaultAsync(x => x.UserId == user.Id && x.ProductHandle == plan.Handle, ct);
            if (reservation != null) return await Reconcile(reservation, customer.Id, ct);

            reservation = new SubscriptionEnrollment { UserId = user.Id, ProductHandle = plan.Handle, Reference = "eshop-sub-" + Guid.NewGuid().ToString("N") };
            _db.SubscriptionEnrollments.Add(reservation);
            try { await _db.SaveChangesAsync(ct); }
            catch (DbUpdateException)
            {
                // A different application instance may have claimed the unique key.
                _db.Entry(reservation).State = EntityState.Detached;
                var existing = await _db.SubscriptionEnrollments.SingleOrDefaultAsync(x => x.UserId == user.Id && x.ProductHandle == plan.Handle, ct);
                if (existing == null) throw;
                return await Reconcile(existing, customer.Id, ct);
            }

            try
            {
                var subscription = await _maxio.CreateSubscription(customer.Id, plan.Handle, reservation.Reference, plan.PaymentCollectionMethod, ct);
                return Verify(subscription, reservation, customer.Id);
            }
            catch (MaxioException ex) when (ex.Status == HttpStatusCode.UnprocessableEntity)
            {
                // The documented 422 is a validation failure, so no signup was created.
                _db.SubscriptionEnrollments.Remove(reservation);
                await _db.SaveChangesAsync(CancellationToken.None);
                throw;
            }
        }
        finally { _lock.Gate.Release(); }
    }

    private async Task<SubscriptionView?> Reconcile(SubscriptionEnrollment reservation, long customerId, CancellationToken ct)
    {
        var subscription = await _maxio.FindSubscription(reservation.Reference, ct);
        return subscription == null ? null : Verify(subscription, reservation, customerId);
    }

    private static SubscriptionView Verify(MaxioClient.RemoteSubscription subscription, SubscriptionEnrollment reservation, long customerId)
    {
        if (subscription.Id <= 0 || subscription.Customer?.Id != customerId || subscription.Reference != reservation.Reference ||
            !string.Equals(subscription.Product?.Handle, reservation.ProductHandle, StringComparison.OrdinalIgnoreCase))
            throw new MaxioException(HttpStatusCode.BadGateway);
        return subscription.View();
    }

    public async Task<System.Collections.Generic.IReadOnlyList<SubscriptionView>> Mine(ApplicationUser user, CancellationToken ct)
    {
        var customer = await _maxio.FindCustomer(CustomerReference(user), ct);
        if (customer == null) return Array.Empty<SubscriptionView>();
        if (customer.Reference != CustomerReference(user) || customer.Id <= 0) throw new MaxioException(HttpStatusCode.BadGateway);
        return await _maxio.CustomerSubscriptions(customer.Id, ct);
    }
}
public sealed class InvalidPlanException : Exception { }
public sealed class MissingEmailException : Exception { }
