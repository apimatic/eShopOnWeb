using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class BillingPendingException : Exception { }
public sealed class PlanNotFoundException : Exception { }
public sealed class PlanRequiresPaymentException : Exception { }

public sealed class SubscriptionService
{
    private readonly BillingContext _db;
    private readonly MaxioClient _maxio;
    public SubscriptionService(BillingContext db, MaxioClient maxio) { _db = db; _maxio = maxio; }
    private static string CustomerReference(string userId) => "eshop-user-" + userId;
    private static SubscriptionView View(MaxioSubscription s) => new(s.Id, s.Product?.Handle, s.Product?.Name,
        s.PriceInCents, s.Currency, s.Product?.Interval, s.Product?.IntervalUnit, s.State, s.NextBillingDate, s.NextAssessmentAt, s.PaymentCollectionMethod, s.BalanceInCents);
    private static string CollectionMethod(MaxioSite site) => site.RelationshipInvoicingEnabled ? "remittance" : "invoice";

    public async Task<List<SubscriptionPlan>> Plans(CancellationToken ct)
    {
        var site = await _maxio.GetSite(ct);
        var products = await _maxio.GetProducts(ct);
        return products.Where(p => p.ArchivedAt == null && !string.IsNullOrEmpty(p.Handle))
            .Select(p => new SubscriptionPlan(p.Handle!, p.Name, p.Description, p.PriceInCents, site.Currency, p.Interval, p.IntervalUnit, p.RequireCreditCard, CollectionMethod(site))).ToList();
    }

    public async Task<List<SubscriptionView>> Mine(ApplicationUser user, CancellationToken ct)
    {
        var customer = await _maxio.FindCustomer(CustomerReference(user.Id), ct);
        if (customer == null) return new List<SubscriptionView>();
        ValidateCustomer(customer, CustomerReference(user.Id));
        return (await _maxio.ListSubscriptions(customer.Id, ct)).Select(View).ToList();
    }

    public async Task<SubscriptionView> Subscribe(ApplicationUser user, string handle, CancellationToken ct)
    {
        if (user.Id.Length > 110 || string.IsNullOrWhiteSpace(user.Email)) throw new InvalidOperationException("The account must have an email and a supported ID.");
        var product = (await _maxio.GetProducts(ct)).FirstOrDefault(p => p.ArchivedAt == null && p.Handle == handle);
        if (product == null) throw new PlanNotFoundException();
        if (product.RequireCreditCard) throw new PlanRequiresPaymentException();
        var collectionMethod = CollectionMethod(await _maxio.GetSite(ct));
        var customer = await EnsureCustomer(user, ct);

        var attempt = await _db.SubscriptionAttempts.AsNoTracking().SingleOrDefaultAsync(x => x.UserId == user.Id && x.ProductHandle == handle, ct);
        var owner = false;
        if (attempt == null)
        {
            attempt = new SubscriptionAttempt { UserId = user.Id, ProductHandle = handle, Reference = "eshop-sub-" + Guid.NewGuid().ToString("N") };
            _db.SubscriptionAttempts.Add(attempt);
            try { await _db.SaveChangesAsync(ct); owner = true; }
            catch (Exception ex) when (ex is DbUpdateException || ex is ArgumentException)
            {
                _db.Entry(attempt).State = EntityState.Detached;
                attempt = await _db.SubscriptionAttempts.AsNoTracking().SingleOrDefaultAsync(x => x.UserId == user.Id && x.ProductHandle == handle, ct);
                if (attempt == null) throw;
            }
        }
        var existing = await _maxio.FindSubscription(attempt.Reference, ct);
        if (existing != null) return ValidateSubscription(existing, attempt.Reference, customer.Id, handle);
        if (!owner) throw new BillingPendingException();
        var created = await _maxio.CreateSubscription(handle, customer.Id, attempt.Reference, collectionMethod, ct);
        return ValidateSubscription(created, attempt.Reference, customer.Id, handle);
    }

    private static SubscriptionView ValidateSubscription(MaxioSubscription subscription, string reference, long customerId, string handle)
    {
        if (subscription.Reference != reference || subscription.Customer?.Id != customerId || subscription.Product?.Handle != handle)
            throw new MaxioException();
        return View(subscription);
    }

    private async Task<MaxioCustomer> EnsureCustomer(ApplicationUser user, CancellationToken ct)
    {
        var reference = CustomerReference(user.Id);
        var attempt = await _db.CustomerAttempts.AsNoTracking().SingleOrDefaultAsync(x => x.UserId == user.Id, ct);
        var owner = false;
        if (attempt == null)
        {
            attempt = new CustomerAttempt { UserId = user.Id, Reference = reference };
            _db.CustomerAttempts.Add(attempt);
            try { await _db.SaveChangesAsync(ct); owner = true; }
            catch (Exception ex) when (ex is DbUpdateException || ex is ArgumentException)
            {
                _db.Entry(attempt).State = EntityState.Detached;
                attempt = await _db.CustomerAttempts.AsNoTracking().SingleOrDefaultAsync(x => x.UserId == user.Id, ct);
                if (attempt == null) throw;
            }
        }
        if (attempt.Reference != reference) throw new MaxioException();
        var customer = await _maxio.FindCustomer(reference, ct);
        if (customer != null) return ValidateCustomer(customer, reference);
        if (!owner) throw new BillingPendingException();
        return ValidateCustomer(await _maxio.CreateCustomer(reference, user.Email!, ct), reference);
    }

    private static MaxioCustomer ValidateCustomer(MaxioCustomer customer, string reference)
    {
        if (customer.Id <= 0 || customer.Reference != reference) throw new MaxioException();
        return customer;
    }
}
