using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class SubscriptionService
{
    private readonly MaxioClient _maxio;
    private readonly CatalogContext _db;
    public SubscriptionService(MaxioClient maxio, CatalogContext db) { _maxio = maxio; _db = db; }
    private static string Hash(params string[] parts) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(parts.Select(p => p.Length + ":" + p))))).ToLowerInvariant();
    private static string CustomerReference(ApplicationUser user) => "eshop-" + Hash(user.Id);

    private async Task<MaxioCustomer?> Customer(ApplicationUser user, bool create, CancellationToken ct)
    {
        var reference = CustomerReference(user);
        var customer = await _maxio.Customer(reference, ct);
        if (customer != null || !create) return customer;
        if (string.IsNullOrWhiteSpace(user.Email)) throw new InvalidOperationException("User email is required for billing.");
        try { return await _maxio.CreateCustomer(reference, user.Email, ct); }
        catch (MaxioException ex) when (ex.Status == 422)
        {
            // Maxio enforces customer-reference uniqueness across all application instances.
            var existing = await _maxio.Customer(reference, ct);
            if (existing == null) throw;
            return existing;
        }
    }
    public async Task<PlanDto[]> Plans(CancellationToken ct)
    {
        var site = await _maxio.Site(ct);
        return (await _maxio.Products(ct)).Select(p => p.ToDto(site)).ToArray();
    }
    public async Task<SubscriptionDto[]> Mine(ApplicationUser user, CancellationToken ct)
    {
        var customer = await Customer(user, false, ct);
        if (customer == null) return Array.Empty<SubscriptionDto>();
        return (await _maxio.Subscriptions(customer.Id, ct)).Select(e => e.Subscription.ToDto()).ToArray();
    }
    public async Task<(SubscriptionDto? Subscription, bool Rejected)> Subscribe(ApplicationUser user, string handle, CancellationToken ct)
    {
        var id = Hash(_maxio.SiteKey, _maxio.Family, user.Id, handle);
        var prior = await _db.SubscriptionEnrollments.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (prior != null) return await Reconcile(prior, user, handle, ct);
        var plan = (await _maxio.Products(ct)).SingleOrDefault(p => p.Handle == handle);
        if (plan == null) throw new PlanNotFoundException();
        if (plan.RequireCreditCard) throw new PaymentMethodRequiredException();
        var site = await _maxio.Site(ct);
        var customer = await Customer(user, true, ct) ?? throw new MaxioException(502);
        var enrollment = new SubscriptionEnrollment { Id = id, Reference = "eshop-" + Guid.NewGuid().ToString("N") };
        _db.SubscriptionEnrollments.Add(enrollment);
        var owner = false;
        try { await _db.SaveChangesAsync(ct); owner = true; }
        catch (DbUpdateException) { _db.Entry(enrollment).State = EntityState.Detached; }
        catch (ArgumentException) { _db.Entry(enrollment).State = EntityState.Detached; } // In-memory provider duplicate key
        if (!owner)
        {
            enrollment = await _db.SubscriptionEnrollments.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw new InvalidOperationException("Unable to reserve enrollment.");
            if (enrollment.Rejected) return (null, true);
            var existing = await _maxio.FindSubscription(enrollment.Reference, ct);
            if (existing == null) return (null, false);
            if (existing.Customer?.Id != customer.Id || existing.Product?.Handle != handle || existing.Reference != enrollment.Reference) throw new MaxioException(502);
            if (existing.State == "pending") return (null, false);
            if (existing.State == "failed_to_create") return (null, true);
            return (existing.ToDto(), false);
        }
        try
        {
            var created = await _maxio.CreateSubscription(customer.Id, handle, enrollment.Reference, site.CollectionMethod, ct);
            if (created.Customer?.Id != customer.Id || created.Product?.Handle != handle || created.Reference != enrollment.Reference) throw new MaxioException(502);
            if (created.State == "pending") return (null, false);
            if (created.State == "failed_to_create") return (null, true);
            return (created.ToDto(), false);
        }
        catch (MaxioException ex) when (ex.Status == 422)
        {
            enrollment.Rejected = true;
            await _db.SaveChangesAsync(CancellationToken.None);
            return (null, true);
        }
    }
    private async Task<(SubscriptionDto? Subscription, bool Rejected)> Reconcile(SubscriptionEnrollment enrollment, ApplicationUser user, string handle, CancellationToken ct)
    {
        if (enrollment.Rejected) return (null, true);
        var customer = await Customer(user, false, ct) ?? throw new MaxioException(502);
        var existing = await _maxio.FindSubscription(enrollment.Reference, ct);
        if (existing == null) return (null, false);
        if (existing.Customer?.Id != customer.Id || existing.Product?.Handle != handle || existing.Reference != enrollment.Reference) throw new MaxioException(502);
        if (existing.State == "pending") return (null, false);
        if (existing.State == "failed_to_create") return (null, true);
        return (existing.ToDto(), false);
    }
}
internal sealed class PlanNotFoundException : Exception { }
internal sealed class PaymentMethodRequiredException : Exception { }
