using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SignupPendingException : Exception { }
public sealed class InvalidPlanException : Exception { }
public sealed class ShopperNotFoundException : Exception { }

public sealed class SubscriptionService
{
    private readonly MaxioClient _maxio;
    private readonly AppIdentityDbContext _db;
    private readonly UserManager<ApplicationUser> _users;

    public SubscriptionService(MaxioClient maxio, AppIdentityDbContext db, UserManager<ApplicationUser> users)
        => (_maxio, _db, _users) = (maxio, db, users);

    private async Task<ApplicationUser> User(ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name;
        var user = name == null ? null : await _users.FindByNameAsync(name);
        return user is { Email: not null } ? user : throw new ShopperNotFoundException();
    }

    private static string CustomerReference(ApplicationUser user) => "eshop-user-" + user.Id;
    private static string ReservationId(string userId, string handle)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(userId + "\n" + handle)));
    private static bool Available(Product p) => p.RequireCreditCard == false && p.ArchivedAt == null && !string.IsNullOrEmpty(p.Handle);
    private static Subscription ToDto(MaxioSubscription s)
    {
        if (string.IsNullOrWhiteSpace(s.Currency) || (s.Product != null && s.ProductPriceInCents == null)) throw new MaxioException();
        return new(s.Id, s.Product?.Handle, s.Product?.Name, s.ProductPriceInCents,
            s.Currency, s.State, s.CurrentPeriodEndsAt, s.PaymentCollectionMethod);
    }

    public async Task<IReadOnlyList<Plan>> Plans(CancellationToken ct)
    {
        var products = await _maxio.Products(ct);
        var currency = (await _maxio.Site(ct)).Currency;
        var available = products.Where(Available).ToList();
        if (string.IsNullOrWhiteSpace(currency) || available.Any(p => p.PriceInCents == null || p.Interval == null || p.Interval <= 0 || string.IsNullOrWhiteSpace(p.IntervalUnit)))
            throw new MaxioException();
        return available.Select(p => new Plan(p.Handle!, p.Name, p.Description, p.PriceInCents!.Value, currency, p.Interval!.Value, p.IntervalUnit)).ToList();
    }

    public async Task<IReadOnlyList<Subscription>> Mine(ClaimsPrincipal principal, CancellationToken ct)
    {
        var user = await User(principal);
        var customer = await _maxio.FindCustomer(CustomerReference(user), ct);
        if (customer == null) return Array.Empty<Subscription>();
        var subscriptions = await _maxio.CustomerSubscriptions(customer.Id, ct);
        return subscriptions.Select(x => ToDto(x.Subscription)).ToList();
    }

    private async Task<Customer> EnsureCustomer(ApplicationUser user, CancellationToken ct)
    {
        var reference = CustomerReference(user);
        var customer = await _maxio.FindCustomer(reference, ct);
        if (customer != null) return customer;
        try { return await _maxio.CreateCustomer(reference, user.Email!, ct); }
        catch (MaxioException)
        {
            // Another request may have created the unique reference, or the response
            // may have been lost. Only continue if Maxio confirms the customer.
            customer = await _maxio.FindCustomer(reference, ct);
            if (customer == null) throw;
            return customer;
        }
    }

    public async Task<Subscription> Subscribe(ClaimsPrincipal principal, string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle) || handle.Length > 200) throw new InvalidPlanException();
        var user = await User(principal);
        var id = ReservationId(user.Id, handle);
        var reservation = await _db.SubscriptionSignups.FindAsync(new object[] { id }, ct);
        if (reservation != null)
        {
            var existingCustomer = await _maxio.FindCustomer(CustomerReference(user), ct) ?? throw new MaxioException();
            return await Reconcile(reservation, existingCustomer, ct);
        }
        var products = await _maxio.Products(ct);
        if (!products.Any(p => Available(p) && p.Handle == handle)) throw new InvalidPlanException();
        var site = await _maxio.Site(ct);
        var customer = await EnsureCustomer(user, ct);
        reservation = new SubscriptionSignup
        {
            Id = id, UserId = user.Id, ProductHandle = handle,
            Reference = "eshop-signup-" + id, UniquenessToken = Guid.NewGuid().ToString()
        };
        _db.SubscriptionSignups.Add(reservation);
        try { await _db.SaveChangesAsync(ct); }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            _db.Entry(reservation).State = EntityState.Detached;
            var existing = await _db.SubscriptionSignups.FindAsync(new object[] { id }, ct);
            if (existing == null) throw;
            return await Reconcile(existing, customer, ct);
        }

        MaxioSubscription created;
        try
        {
            // After reserving, client disconnects must not interrupt recording the outcome.
            created = await _maxio.CreateSubscription(customer.Id, handle, reservation.Reference, reservation.UniquenessToken,
                site.RelationshipInvoicingEnabled == true ? "remittance" : "invoice");
        }
        catch (MaxioException ex) when (ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
        {
            // A definite rejection is safe to try again with a new token.
            _db.SubscriptionSignups.Remove(reservation);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
        // Retain the reservation on uncertain outcomes, including 422 (which can
        // represent a payment authentication flow), 409, timeouts, and 5xx.
        if (created.Customer?.Id != customer.Id || created.Product?.Handle != handle) throw new MaxioException();
        reservation.SubscriptionId = created.Id;
        await _db.SaveChangesAsync(CancellationToken.None);
        return ToDto(created);
    }

    private async Task<Subscription> Reconcile(SubscriptionSignup reservation, Customer customer, CancellationToken ct)
    {
        var subscription = reservation.SubscriptionId is long id
            ? await _maxio.ReadSubscription(id, ct)
            : await _maxio.FindSubscription(reservation.Reference, ct);
        if (subscription == null) throw new SignupPendingException();
        if (subscription.Customer?.Id != customer.Id || subscription.Product?.Handle != reservation.ProductHandle) throw new MaxioException();
        if (reservation.SubscriptionId == null)
        {
            reservation.SubscriptionId = subscription.Id;
            await _db.SaveChangesAsync(ct);
        }
        return ToDto(subscription);
    }
}
