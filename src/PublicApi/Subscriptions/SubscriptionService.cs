using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class EnrollmentPendingException : Exception { }
public sealed class EnrollmentRejectedException : Exception { }
public sealed class UnknownPlanException : Exception { }

public sealed class SubscriptionService
{
    private readonly MaxioClient _maxio;
    private readonly AppIdentityDbContext _db;
    public SubscriptionService(MaxioClient maxio, AppIdentityDbContext db) { _maxio = maxio; _db = db; }
    private static string CustomerReference(ApplicationUser user) => "eshop-user-" + user.Id;

    public async Task<SubscriptionView> SubscribeAsync(ApplicationUser user, string handle, CancellationToken ct)
    {
        var existing = await _db.SubscriptionEnrollments.AsNoTracking().SingleOrDefaultAsync(x => x.UserId == user.Id && x.ProductHandle == handle, ct);
        if (existing != null) return await ReconcileAsync(existing, ct);
        if (!(await _maxio.PlansAsync(ct)).Any(p => p.Handle == handle)) throw new UnknownPlanException();
        var customerId = await _maxio.EnsureCustomerAsync(CustomerReference(user), user.Email!, ct);
        var reservation = new SubscriptionEnrollment { UserId = user.Id, ProductHandle = handle, Reference = "eshop-sub-" + Guid.NewGuid().ToString("N") };
        _db.SubscriptionEnrollments.Add(reservation);
        bool owner = true;
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { owner = false; }
        catch (ArgumentException) { owner = false; } // In-memory provider's duplicate-key exception.
        if (!owner)
        {
            _db.Entry(reservation).State = EntityState.Detached;
            reservation = await _db.SubscriptionEnrollments.AsNoTracking().SingleOrDefaultAsync(x => x.UserId == user.Id && x.ProductHandle == handle, ct)
                ?? throw new InvalidOperationException("Could not reserve enrollment.");
            return await ReconcileAsync(reservation, ct);
        }
        try
        {
            // The reservation is committed before the only create attempt. Never repeat this POST
            // when its outcome is unknown; a later request can reconcile by reference.
            return await _maxio.CreateSubscriptionAsync(customerId, handle, reservation.Reference, ct);
        }
        catch (MaxioException ex) when (ex.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity)
        {
            reservation.Rejected = true;
            await _db.SaveChangesAsync(CancellationToken.None);
            throw new EnrollmentRejectedException();
        }
    }

    private async Task<SubscriptionView> ReconcileAsync(SubscriptionEnrollment reservation, CancellationToken ct)
    {
        if (reservation.Rejected) throw new EnrollmentRejectedException();
        return await _maxio.FindSubscriptionAsync(reservation.Reference, ct) ?? throw new EnrollmentPendingException();
    }

    public async Task<System.Collections.Generic.IReadOnlyList<SubscriptionView>> MineAsync(ApplicationUser user, CancellationToken ct)
    {
        var id = await _maxio.FindCustomerAsync(CustomerReference(user), ct);
        return id.HasValue ? await _maxio.CustomerSubscriptionsAsync(id.Value, ct) : Array.Empty<SubscriptionView>();
    }
}
