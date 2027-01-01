using System;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

// In-memory EF does not enforce primary-key uniqueness under simultaneous writes.
// SQL Server additionally enforces the primary key across application instances.
public sealed class EnrollmentGate
{
    public SemaphoreSlim Semaphore { get; } = new(1, 1);
}

public sealed class SubscriptionService
{
    private readonly MaxioClient _maxio;
    private readonly AppIdentityDbContext _db;
    private readonly EnrollmentGate _gate;

    public SubscriptionService(MaxioClient maxio, AppIdentityDbContext db, EnrollmentGate gate)
        => (_maxio, _db, _gate) = (maxio, db, gate);

    private static string CustomerReference(ApplicationUser user) => "eshop-user-" + user.Id;

    public Task<System.Collections.Generic.IReadOnlyList<SubscriptionPlan>> Plans(CancellationToken ct) => _maxio.Plans(ct);

    public async Task<SubscriptionListResponse> Mine(ApplicationUser user, CancellationToken ct)
    {
        var customerId = await _maxio.FindCustomer(CustomerReference(user), ct);
        if (!customerId.HasValue) return new SubscriptionListResponse(Array.Empty<SubscriptionView>());
        var currency = (await _maxio.Site(ct)).Currency;
        var items = await _maxio.CustomerSubscriptions(customerId.Value, ct);
        return new SubscriptionListResponse(items
            .Where(s => s["product"]?["product_family"]?["handle"]?.GetValue<string>() == _maxio.Family)
            .Select(s => MaxioClient.ToView(s, currency)).ToArray());
    }

    // A reservation is never automatically discarded after an ambiguous remote result.
    // Its reference is used both to find the result and as Maxio's duplicate-prevention token.
    public async Task<(SubscriptionView? Subscription, bool Pending)> Subscribe(ApplicationUser user, string planHandle, CancellationToken ct)
    {
        var plans = await _maxio.Plans(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan == null) throw new PlanNotFoundException();
        if (string.IsNullOrWhiteSpace(user.Email)) throw new InvalidCustomerException();
        var customerId = await _maxio.EnsureCustomer(CustomerReference(user), user.Email, ct);
        var keyBytes = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', _maxio.SiteKey, _maxio.Family, user.Id, planHandle)));
        var key = Convert.ToHexString(keyBytes);
        SubscriptionEnrollment? enrollment;
        var isOwner = false;
        await _gate.Semaphore.WaitAsync(ct);
        try
        {
            enrollment = await _db.SubscriptionEnrollments.FindAsync(new object[] { key }, ct);
            if (enrollment == null)
            {
                enrollment = new SubscriptionEnrollment
                {
                    Key = key, Reference = Guid.NewGuid().ToString(), UserId = user.Id, PlanHandle = planHandle,
                    ProductFamilyHandle = _maxio.Family, SiteKey = _maxio.SiteKey, CreatedAt = DateTimeOffset.UtcNow
                };
                _db.SubscriptionEnrollments.Add(enrollment);
                try
                {
                    await _db.SaveChangesAsync(ct);
                    isOwner = true;
                }
                catch (DbUpdateException)
                {
                    _db.Entry(enrollment).State = EntityState.Detached;
                    enrollment = await _db.SubscriptionEnrollments.FindAsync(new object[] { key }, ct);
                    if (enrollment == null) throw;
                }
            }
        }
        finally { _gate.Semaphore.Release(); }

        if (!isOwner)
        {
            var existing = await _maxio.FindSubscription(enrollment.Reference, ct);
            if (existing == null)
            {
                if (enrollment.NeedsReview) throw new EnrollmentReviewException();
                return (null, true);
            }
            if (existing["state"]?.GetValue<string>() == "pending") return (null, true);
            if (existing["customer"]?["id"]?.GetValue<long>() != customerId ||
                existing["product"]?["handle"]?.GetValue<string>() != planHandle)
                throw new MaxioException(null);
            return (MaxioClient.ToView(existing, plan.Currency), false);
        }

        try
        {
            var result = await _maxio.CreateSubscription(customerId, plan.Handle, enrollment.Reference, plan.PaymentCollectionMethod, ct);
            if (result["state"]?.GetValue<string>() == "pending") return (null, true);
            var confirmed = await _maxio.FindSubscription(enrollment.Reference, ct);
            if (confirmed == null || confirmed["state"]?.GetValue<string>() == "pending") return (null, true);
            if (confirmed["customer"]?["id"]?.GetValue<long>() != customerId ||
                confirmed["product"]?["handle"]?.GetValue<string>() != planHandle)
                throw new MaxioException(null);
            return (MaxioClient.ToView(confirmed, plan.Currency), false);
        }
        catch (MaxioException ex) when (ex.Status == HttpStatusCode.UnprocessableEntity)
        {
            // A 422 can include an authentication flow; do not assume it had no side effects.
            enrollment.NeedsReview = true;
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
    }
}

public sealed class PlanNotFoundException : Exception { }
public sealed class InvalidCustomerException : Exception { }
public sealed class EnrollmentReviewException : Exception { }
