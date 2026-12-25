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

public sealed class SubscriptionService
{
    private readonly CatalogContext _db;
    private readonly IMaxioClient _maxio;

    public SubscriptionService(CatalogContext db, IMaxioClient maxio)
    {
        _db = db;
        _maxio = maxio;
    }

    private static string CustomerReference(ApplicationUser user) => $"eshop-user-{user.Id}";

    // Keys use Maxio's returned site ID rather than a configured URL, so a proxy
    // and the direct site URL still share the same cross-instance claim. The
    // product-ID key handles renamed handles; a second handle key survives re-seeds.
    private static string ClaimKey(long siteId, string userId, string kind, string value) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes($"{siteId.ToString(System.Globalization.CultureInfo.InvariantCulture)}:{userId.Length}:{userId}:{kind}:{value}")));

    public async Task<EnrollmentResult> SubscribeAsync(ApplicationUser user, string handle, CancellationToken ct)
    {
        // All read-only preflight happens before claiming an enrollment or
        // sending the irreversible subscription-create request.
        var site = await _maxio.GetSiteAsync(ct);
        var handleKey = ClaimKey(site.Id, user.Id, "handle", handle);
        var existing = await _db.SubscriptionIntents.AsNoTracking().SingleOrDefaultAsync(x => x.HandleKey == handleKey, ct);
        if (existing is not null) return await ExistingAsync(existing, handleKey, ct);

        var plans = await _maxio.GetPlansAsync(ct);
        var plan = plans.SingleOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan is null) return new EnrollmentResult(EnrollmentStatus.InvalidPlan, null);

        var id = ClaimKey(site.Id, user.Id, "product", plan.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        existing = await _db.SubscriptionIntents.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (existing is not null) return await ExistingAsync(existing, handleKey, ct);

        var intent = new SubscriptionIntent { Id = id, HandleKey = handleKey, SiteId = site.Id, UserId = user.Id, ProductHandle = handle };
        _db.SubscriptionIntents.Add(intent);
        try
        {
            // The database primary key is the cross-instance enrollment claim.
            // It must be committed before making the remote create request.
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            _db.Entry(intent).State = EntityState.Detached;
            existing = await _db.SubscriptionIntents.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id || x.HandleKey == handleKey, ct);
            if (existing is null) throw;
            return await ExistingAsync(existing, handleKey, ct);
        }
        catch (ArgumentException) when (_db.Database.IsInMemory())
        {
            // EF's in-memory provider reports a duplicate primary key differently.
            _db.Entry(intent).State = EntityState.Detached;
            existing = await _db.SubscriptionIntents.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id || x.HandleKey == handleKey, ct);
            if (existing is null) throw;
            return await ExistingAsync(existing, handleKey, ct);
        }

        var createStarted = false;
        try
        {
            var reference = CustomerReference(user);
            var customer = await _maxio.FindCustomerByReferenceAsync(reference, ct);
            if (customer is null)
            {
                // Identity has no given/family name fields. Use neutral display names;
                // the account email is used for Maxio's required email field.
                if (string.IsNullOrWhiteSpace(user.Email)) throw new InvalidOperationException("The account has no email address.");
                try
                {
                    customer = await _maxio.CreateCustomerAsync(reference, user.Email, "eShop", "Customer", ct);
                }
                catch (MaxioException)
                {
                    // A concurrent request may have created this uniquely referenced
                    // customer. If not visible, fail instead of guessing.
                    customer = await _maxio.FindCustomerByReferenceAsync(reference, ct);
                    if (customer is null) throw;
                }
            }

            // Mark the attempt before calling Maxio: timeout/cancellation/5xx can
            // all occur after Maxio has created the subscription. Never retry it.
            createStarted = true;
            var subscription = await _maxio.CreateSubscriptionAsync(customer.Id, handle, $"eshop-{id}", site, ct);
            intent.SubscriptionId = subscription.Id;
            await _db.SaveChangesAsync(CancellationToken.None);
            return new EnrollmentResult(EnrollmentStatus.Completed, subscription);
        }
        catch
        {
            if (!createStarted)
            {
                // No subscription request was sent. It is safe to retry enrollment;
                // customer references are unique in Maxio.
                _db.SubscriptionIntents.Remove(intent);
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            throw;
        }
    }

    private async Task<EnrollmentResult> ExistingAsync(SubscriptionIntent intent, string handleKey, CancellationToken ct)
    {
        // An ID may have been reassigned on re-seed, or the product may have
        // been renamed. Do not create again or present a different plan as the
        // one requested until an operator has reconciled that ambiguity.
        if (!string.Equals(intent.HandleKey, handleKey, StringComparison.Ordinal))
            return new EnrollmentResult(EnrollmentStatus.Conflict, null);
        if (!intent.SubscriptionId.HasValue) return new EnrollmentResult(EnrollmentStatus.Pending, null);
        return new EnrollmentResult(EnrollmentStatus.Completed, await _maxio.GetSubscriptionAsync(intent.SubscriptionId.Value, ct));
    }

    public async Task<System.Collections.Generic.IReadOnlyList<MaxioSubscription>> GetMineAsync(ApplicationUser user, CancellationToken ct)
    {
        var customer = await _maxio.FindCustomerByReferenceAsync(CustomerReference(user), ct);
        return customer is null ? Array.Empty<MaxioSubscription>() : await _maxio.GetCustomerSubscriptionsAsync(customer.Id, ct);
    }
}

public enum EnrollmentStatus { Completed, Pending, Conflict, InvalidPlan }
public sealed record EnrollmentResult(EnrollmentStatus Status, MaxioSubscription? Subscription);
