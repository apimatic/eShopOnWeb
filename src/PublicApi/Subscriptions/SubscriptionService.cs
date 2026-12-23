using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public class SubscriptionGate
{
    private readonly SemaphoreSlim[] _stripes = Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    public SemaphoreSlim ForKey(string key) => _stripes[Convert.ToInt32(key.Substring(0, 2), 16)];
}

public class SubscriptionService
{
    private readonly MaxioClient _maxio;
    private readonly AppIdentityDbContext _db;
    private readonly SubscriptionGate _gate;
    public SubscriptionService(MaxioClient maxio, AppIdentityDbContext db, SubscriptionGate gate) => (_maxio, _db, _gate) = (maxio, db, gate);

    private static string CustomerReference(ApplicationUser user) => "eshop-user-" + user.Id;

    public async Task<(SubscriptionView? Subscription, string? Error)> Subscribe(ApplicationUser user, string handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle) || handle.Length > 255) return (null, "Choose a valid plan handle.");
        var plans = await _maxio.Plans(ct);
        var plan = plans.SingleOrDefault(p => p.Handle == handle);
        if (plan == null) return (null, "Plan is not available.");
        if (plan.RequiresPaymentMethod) return (null, "This plan requires a payment method and cannot be purchased here.");
        if (string.IsNullOrWhiteSpace(user.Email)) return (null, "Your account needs an email address before subscribing.");

        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{_maxio.Scope}\n{user.Id}\n{handle}")));
        var semaphore = _gate.ForKey(key);
        await semaphore.WaitAsync(ct);
        try
        {
            var customerId = await _maxio.EnsureCustomer(CustomerReference(user), user.Email, ct);
            var reservation = await _db.SubscriptionReservations.FindAsync(new object[] { key }, ct);
            var owned = false;
            string? collection = null;
            if (reservation == null)
            {
                collection = await _maxio.InvoiceCollectionMethod(ct);
                reservation = new SubscriptionReservation { Key = key, UserId = user.Id, ProductHandle = handle, Reference = "eshop-sub-" + Guid.NewGuid().ToString("N") };
                _db.SubscriptionReservations.Add(reservation);
                try { await _db.SaveChangesAsync(ct); owned = true; }
                catch (DbUpdateException)
                {
                    _db.Entry(reservation).State = EntityState.Detached;
                    reservation = await _db.SubscriptionReservations.FindAsync(new object[] { key }, ct);
                    if (reservation == null) throw;
                }
            }
            if (!owned)
            {
                var existing = await _maxio.FindSubscription(reservation.Reference, customerId, ct);
                return existing == null ? (null, "Subscription outcome is pending reconciliation. Contact support before retrying.") : (existing, null);
            }
            try
            {
                return (await _maxio.CreateSubscription(reservation.Reference, customerId, handle, collection!, ct), null);
            }
            catch (MaxioException)
            {
                // Never issue a second create after an ambiguous outcome, even after Maxio's token expires.
                var existing = await _maxio.FindSubscription(reservation.Reference, customerId, ct);
                return existing == null ? (null, "Subscription outcome is pending reconciliation. Contact support before retrying.") : (existing, null);
            }
        }
        finally { semaphore.Release(); }
    }

    public async Task<System.Collections.Generic.List<SubscriptionView>> Mine(ApplicationUser user, CancellationToken ct)
    {
        var id = await _maxio.FindCustomer(CustomerReference(user), ct);
        return id == null ? new() : await _maxio.CustomerSubscriptions(id.Value, ct);
    }
}
