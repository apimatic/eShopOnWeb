using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public class EnrollmentPendingException : Exception { }
public class UnknownPlanException : Exception { }

public class SubscriptionService
{
    private readonly AppIdentityDbContext _db;
    private readonly MaxioClient _maxio;

    public SubscriptionService(AppIdentityDbContext db, MaxioClient maxio) { _db = db; _maxio = maxio; }

    private static string CustomerReference(ApplicationUser user) => "eshop-" + user.Id;
    public Task<List<SubscriptionPlan>> PlansAsync(CancellationToken ct) => _maxio.PlansAsync(ct);

    public async Task<List<SubscriptionView>> ListAsync(ApplicationUser user, CancellationToken ct)
    {
        var customer = await _maxio.FindCustomerAsync(CustomerReference(user), ct);
        return customer.HasValue ? await _maxio.CustomerSubscriptionsAsync(customer.Value, ct) : new List<SubscriptionView>();
    }

    public async Task<SubscriptionView> SubscribeAsync(ApplicationUser user, string productHandle, CancellationToken ct)
    {
        var plans = await _maxio.PlansAsync(ct);
        var plan = plans.SingleOrDefault(p => p.Handle == productHandle) ?? throw new UnknownPlanException();
        if (string.IsNullOrWhiteSpace(user.Email)) throw new MaxioException("The account has no email address.");
        var customerId = await _maxio.EnsureCustomerAsync(CustomerReference(user), user.Email, ct);
        var enrollment = await _db.SubscriptionEnrollments.FindAsync(new object[] { user.Id, plan.Handle }, ct);
        var created = false;
        if (enrollment == null)
        {
            enrollment = new SubscriptionEnrollment { UserId = user.Id, ProductHandle = plan.Handle, Reference = Guid.NewGuid().ToString(), CreatedAt = DateTimeOffset.UtcNow };
            _db.SubscriptionEnrollments.Add(enrollment);
            try
            {
                await _db.SaveChangesAsync(ct);
                created = true;
            }
            catch (DbUpdateException)
            {
                _db.Entry(enrollment).State = EntityState.Detached;
                enrollment = await _db.SubscriptionEnrollments.FindAsync(new object[] { user.Id, plan.Handle }, ct);
                if (enrollment == null) throw;
            }
        }

        if (created)
        {
            // Never automatically repeat this write: an interrupted request may already have succeeded.
            var subscription = await _maxio.CreateSubscriptionAsync(customerId, plan.Handle, enrollment.Reference, plan.PaymentCollectionMethod, ct);
            return MaxioClient.ToView(subscription, plan.Currency);
        }

        var existing = await _maxio.FindSubscriptionAsync(enrollment.Reference, ct);
        if (existing == null) throw new EnrollmentPendingException();
        if (existing["customer"]?["id"]?.GetValue<long>() != customerId || existing["product"]?["handle"]?.GetValue<string>() != plan.Handle)
            throw new MaxioException("The stored subscription does not match the account and plan.");
        return MaxioClient.ToView(existing, plan.Currency);
    }
}
