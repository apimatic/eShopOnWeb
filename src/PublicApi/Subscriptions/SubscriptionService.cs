using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionService
{
    private readonly MaxioClient _maxio;
    private readonly AppIdentityDbContext _db;
    private readonly MaxioSettings _settings;
    public SubscriptionService(MaxioClient maxio, AppIdentityDbContext db, IOptions<MaxioSettings> settings)
    { _maxio = maxio; _db = db; _settings = settings.Value; }
    private static string CustomerReference(ApplicationUser user) => "eshop-user-" + user.Id;
    private string EnrollmentId(ApplicationUser user, string handle)
    {
        var site = _settings.BaseUrl ?? _settings.Subdomain;
        var input = System.Text.Json.JsonSerializer.Serialize(new[] { site, _settings.ProductFamilyHandle, user.Id, handle });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
    }
    public Task<List<SubscriptionPlan>> Plans(CancellationToken ct) => _maxio.Plans(ct);
    public async Task<List<SubscriptionView>> Mine(ApplicationUser user, CancellationToken ct)
    {
        var customer = await _maxio.FindCustomer(CustomerReference(user), ct);
        if (customer == null) return new();
        var subscriptions = await _maxio.Subscriptions(customer.Id, ct);
        return subscriptions.Where(s => s.Customer?.Id == customer.Id).Select(View).ToList();
    }
    public async Task<SubscriptionView?> Subscribe(ApplicationUser user, string handle, CancellationToken ct)
    {
        var plans = await _maxio.Plans(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan == null) throw new UnknownPlanException();
        if (plan.RequiresPaymentMethod) throw new PaymentMethodRequiredException();
        if (string.IsNullOrWhiteSpace(user.Email)) throw new MissingEmailException();
        var customer = await _maxio.EnsureCustomer(CustomerReference(user), user.Email, ct);
        var id = EnrollmentId(user, handle);
        var existing = await _db.SubscriptionEnrollments.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (existing != null) return await Reconcile(existing, customer.Id, ct);

        var enrollment = new SubscriptionEnrollment { Id = id, UserId = user.Id, ProductHandle = handle, Reference = "eshop-sub-" + Guid.NewGuid().ToString("N") };
        _db.SubscriptionEnrollments.Add(enrollment);
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateException)
        {
            _db.Entry(enrollment).State = EntityState.Detached;
            existing = await _db.SubscriptionEnrollments.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (existing == null) throw;
            return await Reconcile(existing, customer.Id, ct);
        }
        var created = await _maxio.CreateSubscription(handle, customer.Id, enrollment.Reference, plan.PaymentCollectionMethod, ct);
        return VerifiedView(created, customer.Id, enrollment.Reference);
    }
    private async Task<SubscriptionView?> Reconcile(SubscriptionEnrollment enrollment, long customerId, CancellationToken ct)
    {
        var found = await _maxio.FindSubscription(enrollment.Reference, ct);
        return found == null ? null : VerifiedView(found, customerId, enrollment.Reference);
    }
    private static SubscriptionView VerifiedView(MaxioSubscription subscription, long customerId, string reference)
    {
        if (subscription.Customer?.Id != customerId || subscription.Reference != reference) throw new MaxioException(null);
        return View(subscription);
    }
    private static SubscriptionView View(MaxioSubscription s) => new(s.Id, s.Product?.Handle, s.Product?.Name, s.ProductPriceInCents, s.Currency, s.Product?.Interval, s.Product?.IntervalUnit, s.State, s.CurrentPeriodEndsAt, s.NextAssessmentAt, s.PaymentCollectionMethod);
}
public sealed class UnknownPlanException : Exception { }
public sealed class PaymentMethodRequiredException : Exception { }
public sealed class MissingEmailException : Exception { }
