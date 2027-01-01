using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class EnrollmentGate { public SemaphoreSlim Semaphore { get; } = new(1, 1); }
public sealed record PlanDto(string Handle, string? Name, string? Description, long PriceInCents, string? Currency, int Interval, string? IntervalUnit, string PaymentTerms);
public sealed record SubscriptionDto(long Id, string? PlanHandle, string? PlanName, long PriceInCents, string? Currency, string? State, DateTimeOffset? NextBillingDate, string? PaymentCollectionMethod);
public sealed record SubscribeRequest(string? ProductHandle);
public sealed record EnrollmentResult(SubscriptionDto? Subscription, bool Pending);

public sealed class SubscriptionService
{
    private readonly MaxioClient _maxio;
    private readonly AppIdentityDbContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly EnrollmentGate _gate;
    public SubscriptionService(MaxioClient maxio, AppIdentityDbContext db, UserManager<ApplicationUser> users, EnrollmentGate gate) => (_maxio, _db, _users, _gate) = (maxio, db, users, gate);
    private static string CustomerReference(ApplicationUser user) => "eshop-user-" + user.Id;
    private static string EnrollmentReference(SubscriptionEnrollment attempt) => "eshop-sub-" + attempt.Id.ToString("N");
    private static SubscriptionDto ToDto(Subscription s, string? siteCurrency) => new(s.Id, s.Product?.Handle, s.Product?.Name, s.ProductPriceInCents, s.Currency ?? siteCurrency, s.State, s.CurrentPeriodEndsAt, s.PaymentCollectionMethod);
    public Task<ApplicationUser?> User(string? name) => name == null ? Task.FromResult<ApplicationUser?>(null) : _users.FindByNameAsync(name);

    public async Task<List<PlanDto>> Plans(CancellationToken ct)
    {
        var products = await _maxio.Products(ct);
        var site = await _maxio.ReadSite(ct);
        return products.Select(p => new PlanDto(p.Handle!, p.Name, p.Description, p.PriceInCents, site.Currency, p.Interval, p.IntervalUnit, "Invoiced; payment is not collected automatically.")).ToList();
    }

    public async Task<List<SubscriptionDto>> Mine(ApplicationUser user, CancellationToken ct)
    {
        var customer = await _maxio.FindCustomer(CustomerReference(user), ct);
        if (customer == null) return new();
        var subscriptions = await _maxio.CustomerSubscriptions(customer.Id, ct);
        var site = await _maxio.ReadSite(ct);
        return subscriptions.Where(s => s.Product?.ProductFamily?.Handle == _maxio.Family).Select(s => ToDto(s, site.Currency)).ToList();
    }

    public async Task<EnrollmentResult?> Subscribe(ApplicationUser user, string handle, CancellationToken ct)
    {
        var plans = await _maxio.Products(ct);
        if (!plans.Any(p => p.Handle == handle)) return null;
        var site = await _maxio.ReadSite(ct);
        var customerReference = CustomerReference(user);
        var customer = await _maxio.FindCustomer(customerReference, ct);
        if (customer == null)
        {
            try { customer = await _maxio.CreateCustomer(customerReference, user.Email!, ct); }
            catch (MaxioException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                // Customer references are unique at Maxio; another request may have won the race.
                customer = await _maxio.FindCustomer(customerReference, ct);
                if (customer == null) throw;
            }
        }

        // SQL's unique index protects multiple instances. The gate also makes the in-memory
        // provider's reservation atomic within a process (it does not enforce unique indexes).
        SubscriptionEnrollment? attempt;
        var created = false;
        await _gate.Semaphore.WaitAsync(ct);
        try
        {
            attempt = await _db.SubscriptionEnrollments.SingleOrDefaultAsync(x => x.Site == _maxio.SiteKey && x.UserId == user.Id && x.ProductHandle == handle, ct);
            if (attempt == null)
            {
                attempt = new SubscriptionEnrollment { Id = Guid.NewGuid(), Site = _maxio.SiteKey, UserId = user.Id, ProductHandle = handle };
                _db.SubscriptionEnrollments.Add(attempt);
                try { await _db.SaveChangesAsync(ct); created = true; }
                catch (DbUpdateException)
                {
                    _db.Entry(attempt).State = EntityState.Detached;
                    attempt = await _db.SubscriptionEnrollments.SingleOrDefaultAsync(x => x.Site == _maxio.SiteKey && x.UserId == user.Id && x.ProductHandle == handle, ct);
                    if (attempt == null) throw;
                }
            }
        }
        finally { _gate.Semaphore.Release(); }

        var reference = EnrollmentReference(attempt);
        if (!created)
        {
            var existing = await _maxio.FindSubscription(reference, ct);
            if (existing == null) return new EnrollmentResult(null, true);
            if (existing.Customer?.Id != customer.Id || existing.Product?.Handle != handle) throw new MaxioException();
            return new EnrollmentResult(ToDto(existing, site.Currency), false);
        }

        // Once the reservation exists, do not let a disconnected caller cancel the request.
        // A timeout, error, or process crash leaves it unresolved rather than sending twice.
        var subscription = await _maxio.CreateSubscription(customer.Id, handle, reference, site.RelationshipInvoicingEnabled, CancellationToken.None);
        attempt.SubscriptionId = subscription.Id;
        await _db.SaveChangesAsync(CancellationToken.None);
        return new EnrollmentResult(ToDto(subscription, site.Currency), false);
    }
}
