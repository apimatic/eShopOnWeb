using System;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class EnrollmentPendingException : Exception { }
public sealed class EnrollmentRejectedException : Exception { }
public sealed class UnknownPlanException : Exception { }

public sealed class SubscriptionService
{
    private readonly MaxioClient _maxio;
    private readonly AppIdentityDbContext _db;
    private readonly MaxioOptions _options;
    public SubscriptionService(MaxioClient maxio, AppIdentityDbContext db, IOptions<MaxioOptions> options)
        => (_maxio, _db, _options) = (maxio, db, options.Value);

    private static string CustomerReference(ApplicationUser user) => $"eshop-{user.Id}";
    private string EnrollmentId(ApplicationUser user, string handle)
    {
        var input = $"{user.Id.Length}:{user.Id}{_options.ProductFamilyHandle!.Length}:{_options.ProductFamilyHandle}{handle.Length}:{handle}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
    }

    private async Task<Customer> EnsureCustomer(ApplicationUser user, CancellationToken ct)
    {
        var reference = CustomerReference(user);
        var existing = await _maxio.Customer(reference, ct);
        if (existing != null) return existing;
        if (string.IsNullOrWhiteSpace(user.Email)) throw new InvalidOperationException("The account has no email address.");
        try { return await _maxio.CreateCustomer(reference, user.Email, ct); }
        catch (MaxioException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // Another request may have created the same uniquely referenced customer.
            var created = await _maxio.Customer(reference, ct);
            if (created == null) throw;
            return created;
        }
    }

    public async Task<Subscription> Subscribe(ApplicationUser user, string handle, CancellationToken ct)
    {
        var plans = await _maxio.Plans(ct);
        if (!plans.Any(p => string.Equals(p.Handle, handle, StringComparison.Ordinal))) throw new UnknownPlanException();
        var customer = await EnsureCustomer(user, ct);
        var id = EnrollmentId(user, handle);
        var reference = "eshop-" + id;
        var existing = await _maxio.Subscription(reference, ct);
        if (existing != null) return Verify(existing, customer, handle);
        var reservation = new SubscriptionEnrollment { Id = id };
        _db.SubscriptionEnrollments.Add(reservation);
        var ownsReservation = true;
        try { await _db.SaveChangesAsync(ct); }
        catch (Exception ex) when (ex is DbUpdateException || ex is ArgumentException)
        {
            _db.ChangeTracker.Clear();
            var prior = await _db.SubscriptionEnrollments.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (prior == null) throw;
            reservation = prior;
            ownsReservation = false;
        }

        if (!ownsReservation)
        {
            existing = await _maxio.Subscription(reference, ct);
            if (existing != null) return Verify(existing, customer, handle);
            if (reservation.Rejected) throw new EnrollmentRejectedException();
            throw new EnrollmentPendingException();
        }

        try { return await _maxio.CreateSubscription(reference, CustomerReference(user), handle, ct); }
        catch (MaxioException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // Never automatically replay a dispatched subscription creation, including a 422.
            reservation.Rejected = true;
            await _db.SaveChangesAsync(CancellationToken.None);
            throw new EnrollmentRejectedException();
        }
    }

    private static Subscription Verify(Subscription subscription, Customer customer, string handle)
    {
        if (subscription.Customer?.Id != customer.Id || subscription.Product?.Handle != handle)
            throw new InvalidOperationException("Maxio subscription reference does not match this enrollment.");
        return subscription;
    }

    public async Task<System.Collections.Generic.List<Subscription>> Mine(ApplicationUser user, CancellationToken ct)
    {
        var customer = await _maxio.Customer(CustomerReference(user), ct);
        return customer == null ? new() : await _maxio.CustomerSubscriptions(customer.Id, ct);
    }
}
