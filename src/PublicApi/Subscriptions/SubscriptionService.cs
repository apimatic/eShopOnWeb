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

public class SignupPendingException : Exception { }
public class InvalidPlanException : Exception { }

public class SubscriptionService
{
    private readonly MaxioClient _maxio;
    private readonly AppIdentityDbContext _db;
    private readonly MaxioOptions _options;
    public SubscriptionService(MaxioClient maxio, AppIdentityDbContext db, IOptions<MaxioOptions> options)
    {
        _maxio = maxio;
        _db = db;
        _options = options.Value;
    }
    private static string CustomerReference(ApplicationUser user) => "eshop-user-" + user.Id;
    private string ReservationId(ApplicationUser user, string handle)
    {
        var data = string.Join("\n", _maxio.SiteKey, _options.ProductFamilyHandle, user.Id, handle);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(data))).ToLowerInvariant();
    }

    public async Task<SubscriptionPlan[]> Plans(CancellationToken ct) => (await _maxio.Products(ct))
        .Where(p => p.ArchivedAt == null && !string.IsNullOrEmpty(p.Handle) && p.ProductFamily?.Handle == _options.ProductFamilyHandle)
        .Select(p => new SubscriptionPlan(p.Handle!, p.Name ?? "", p.PriceInCents, p.Interval, p.IntervalUnit ?? "", p.RequireCreditCard))
        .ToArray();

    private async Task<MaxioClient.Customer> EnsureCustomer(ApplicationUser user, CancellationToken ct)
    {
        var reference = CustomerReference(user);
        var customer = await _maxio.FindCustomer(reference, ct);
        if (customer != null) return customer;
        if (string.IsNullOrWhiteSpace(user.Email)) throw new InvalidPlanException();
        try { return await _maxio.CreateCustomer(reference, user.Email, ct); }
        catch (MaxioException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // Maxio enforces unique customer references; a concurrent request may have won.
            return await _maxio.FindCustomer(reference, ct) ?? throw new MaxioException(HttpStatusCode.UnprocessableEntity);
        }
    }

    public async Task<SubscriptionView[]> Mine(ApplicationUser user, CancellationToken ct)
    {
        var customer = await _maxio.FindCustomer(CustomerReference(user), ct);
        if (customer == null) return Array.Empty<SubscriptionView>();
        return (await _maxio.CustomerSubscriptions(customer.Id, ct)).Select(s => s.View()).ToArray();
    }

    public async Task<SubscriptionView> Subscribe(ApplicationUser user, string handle, CancellationToken ct)
    {
        var plan = (await Plans(ct)).SingleOrDefault(p => p.Handle == handle);
        if (plan == null || plan.RequiresPaymentMethod) throw new InvalidPlanException();
        var customer = await EnsureCustomer(user, ct);
        var id = ReservationId(user, handle);
        var reference = "eshop-sub-" + id;
        var existing = await _maxio.FindSubscription(reference, ct);
        if (existing != null) return Verify(existing, customer, handle);

        var reservation = new SubscriptionReservation { Id = id };
        _db.SubscriptionReservations.Add(reservation);
        try { await _db.SaveChangesAsync(ct); }
        catch (Exception ex) when (ex is DbUpdateException || ex is ArgumentException)
        {
            _db.Entry(reservation).State = EntityState.Detached;
            if (!await _db.SubscriptionReservations.AsNoTracking().AnyAsync(x => x.Id == id, ct)) throw;
            existing = await _maxio.FindSubscription(reference, ct);
            if (existing != null) return Verify(existing, customer, handle);
            throw new SignupPendingException();
        }

        try
        {
            var created = await _maxio.CreateSubscription(customer.Id, handle, reference, ct);
            return Verify(created, customer, handle);
        }
        catch (MaxioException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // A documented validation rejection means no subscription was created.
            _db.SubscriptionReservations.Remove(reservation);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
        // A timeout, crash, or other uncertain outcome keeps the reservation. Retrying
        // only looks up the reference; it never sends a second signup blindly.
    }

    private static SubscriptionView Verify(MaxioClient.Subscription subscription, MaxioClient.Customer customer, string handle)
    {
        if (subscription.Customer?.Id != customer.Id || subscription.Product?.Handle != handle) throw new MaxioException();
        return subscription.View();
    }
}

