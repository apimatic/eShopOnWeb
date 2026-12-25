using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionService
{
    // Bounded stripes protect the in-memory provider without serializing all shoppers.
    // The SQL primary key remains the cross-instance reservation guard.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly MaxioClient _maxio;
    private readonly AppIdentityDbContext _db;
    public SubscriptionService(MaxioClient maxio, AppIdentityDbContext db) { _maxio = maxio; _db = db; }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private string CustomerReference(ApplicationUser user) => "eshop-" + Hash(_maxio.Scope + "\n" + user.Id);
    private string EnrollmentId(ApplicationUser user, string handle) => Hash(_maxio.Scope + "\n" + user.Id + "\n" + handle);
    private static SubscriptionView View(MaxioSubscription s, string? currency) => new(s.Id, s.Product?.Handle, s.Product?.Name, s.ProductPriceInCents, s.Currency ?? currency, s.Product?.Interval, s.Product?.IntervalUnit, s.State, s.CurrentPeriodEndsAt, s.NextAssessmentAt);

    public async Task<IReadOnlyList<SubscriptionPlan>> Plans(CancellationToken ct)
    {
        var products = await _maxio.Products(ct);
        var currency = (await _maxio.Site(ct)).Currency;
        return products.Where(p => p.ArchivedAt == null && !string.IsNullOrWhiteSpace(p.Handle))
            .Select(p => new SubscriptionPlan(p.Handle!, p.Name, p.Description, p.PriceInCents, currency, p.Interval, p.IntervalUnit, p.RequireCreditCard, p.InitialChargeInCents, p.InitialChargeAfterTrial, p.TrialPriceInCents, p.TrialInterval, p.TrialIntervalUnit, p.ExpirationInterval, p.ExpirationIntervalUnit, p.Taxable)).ToList();
    }

    public async Task<IReadOnlyList<SubscriptionView>> Mine(ApplicationUser user, CancellationToken ct)
    {
        var customer = await _maxio.Customer(CustomerReference(user), ct);
        if (customer == null) return Array.Empty<SubscriptionView>();
        var subscriptions = await _maxio.CustomerSubscriptions(customer.Id, ct);
        var currency = (await _maxio.Site(ct)).Currency;
        return subscriptions.Where(x => x.Subscription != null).Select(x => View(x.Subscription!, currency)).ToList();
    }

    public async Task<SubscriptionView> Subscribe(ApplicationUser user, string handle, CancellationToken ct)
    {
        var product = (await _maxio.Products(ct)).SingleOrDefault(p => p.Handle == handle && p.ArchivedAt == null);
        if (product == null) throw new PlanNotFoundException();
        if (product.RequireCreditCard) throw new PaymentRequiredException();
        if (string.IsNullOrWhiteSpace(user.Email)) throw new MissingEmailException();
        var site = await _maxio.Site(ct);
        var currency = site.Currency;
        var customerRef = CustomerReference(user);
        var customer = await _maxio.Customer(customerRef, ct) ?? await _maxio.CreateCustomer(customerRef, user.Email, ct);
        var id = EnrollmentId(user, handle);
        var reference = "eshop-" + id;

        var gate = Gates[Convert.ToInt32(id[..2], 16)];
        await gate.WaitAsync(ct);
        try
        {
            var existing = await _db.SubscriptionEnrollments.FindAsync(new object[] { id }, ct);
            var found = await _maxio.Subscription(reference, ct);
            if (found != null) return Validate(found, customer.Id, handle, currency);
            if (existing != null) throw new EnrollmentPendingException();

            _db.SubscriptionEnrollments.Add(new SubscriptionEnrollment { Id = id, Reference = reference, UserId = user.Id, PlanHandle = handle, CreatedAt = DateTimeOffset.UtcNow });
            try { await _db.SaveChangesAsync(ct); }
            catch (DbUpdateException)
            {
                // Another instance may have reserved this enrollment. Never issue a second POST.
                _db.ChangeTracker.Clear();
                if (await _db.SubscriptionEnrollments.FindAsync(new object[] { id }, ct) == null) throw;
                found = await _maxio.Subscription(reference, ct);
                if (found != null) return Validate(found, customer.Id, handle, currency);
                throw new EnrollmentPendingException();
            }

            // The durable reservation remains even if this call times out or its response is lost.
            // The no-card flow uses invoice billing on legacy sites and remittance on
            // relationship-invoicing sites, as specified by Collection-Method.yaml.
            var created = await _maxio.CreateSubscription(customer.Id, handle, reference, site.RelationshipInvoicingEnabled ? "remittance" : "invoice", ct);
            return Validate(created, customer.Id, handle, currency);
        }
        finally { gate.Release(); }
    }

    private static SubscriptionView Validate(MaxioSubscription subscription, long customerId, string handle, string? currency)
    {
        if (subscription.Customer?.Id != customerId || subscription.Product?.Handle != handle)
            throw new MaxioException("Maxio returned a subscription that does not match this enrollment.");
        return View(subscription, currency);
    }
}

public sealed class PlanNotFoundException : Exception { }
public sealed class PaymentRequiredException : Exception { }
public sealed class MissingEmailException : Exception { }
public sealed class EnrollmentPendingException : Exception { }
