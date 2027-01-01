using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class EnrollmentGate { public SemaphoreSlim Lock { get; } = new(1, 1); }
public record PlanDto(string Handle, string? Name, string? Description, long PriceInCents, string? Currency, int Interval, string? IntervalUnit, bool RequiresPaymentMethod, string PaymentCollectionMethod);
public record SubscriptionDto(long Id, string? PlanHandle, string? PlanName, long PriceInCents, string? Currency, int? Interval, string? IntervalUnit, string? State, DateTimeOffset? NextBillingDate, string? PaymentCollectionMethod);
public sealed class PlanUnavailableException : Exception { }
public sealed class EnrollmentPendingException : Exception { }

public sealed class SubscriptionService
{
    private readonly MaxioTransport _maxio;
    private readonly AppIdentityDbContext _db;
    private readonly EnrollmentGate _gate;
    public SubscriptionService(MaxioTransport maxio, AppIdentityDbContext db, EnrollmentGate gate) { _maxio = maxio; _db = db; _gate = gate; }

    private async Task<MaxioSite> Site(CancellationToken ct) => (await _maxio.Get<Envelope<MaxioSite>>("site.json", ct: ct))?.Site ?? throw new MaxioException();
    private static string CollectionMethod(MaxioSite site) => site.RelationshipInvoicingEnabled ? "remittance" : "invoice";

    private async Task<List<MaxioProduct>> Products(CancellationToken ct)
    {
        var result = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var items = await _maxio.Get<List<Envelope<MaxioProduct>>>($"product_families/handle:{MaxioTransport.Encode(_maxio.Family)}/products.json?per_page=200&page={page}", ct: ct) ?? throw new MaxioException();
            result.AddRange(items.Where(x => x.Product != null).Select(x => x.Product!));
            if (items.Count == 0) return result;
        }
    }

    public async Task<IReadOnlyList<PlanDto>> Plans(CancellationToken ct)
    {
        var products = await Products(ct);
        var site = await Site(ct);
        return products.Where(p => p.ArchivedAt == null && !string.IsNullOrWhiteSpace(p.Handle))
            .Select(p => new PlanDto(p.Handle!, p.Name, p.Description, p.PriceInCents, site.Currency, p.Interval, p.IntervalUnit, p.RequireCreditCard, CollectionMethod(site))).ToList();
    }

    private static string CustomerReference(ApplicationUser user) => "eshop-user-" + user.Id;

    private async Task<MaxioCustomer?> FindCustomer(ApplicationUser user, CancellationToken ct)
        => (await _maxio.Get<Envelope<MaxioCustomer>>("customers/lookup.json?reference=" + MaxioTransport.Encode(CustomerReference(user)), true, ct))?.Customer;

    private async Task<MaxioCustomer> EnsureCustomer(ApplicationUser user, CancellationToken ct)
    {
        var customer = await FindCustomer(user, ct);
        if (customer != null) return customer;
        if (string.IsNullOrWhiteSpace(user.Email)) throw new InvalidOperationException("The account must have an email address.");
        try
        {
            var body = new { customer = new { first_name = user.Email.Split('@')[0], last_name = "Customer", email = user.Email, reference = CustomerReference(user) }, uniqueness_token = Guid.NewGuid().ToString() };
            return (await _maxio.Post<Envelope<MaxioCustomer>>("customers.json", body, ct))?.Customer ?? throw new MaxioException();
        }
        catch (MaxioException)
        {
            // Customer references are unique at Maxio, so a competing or timed-out
            // create can be safely resolved through the documented lookup.
            var existing = await FindCustomer(user, ct);
            if (existing != null) return existing;
            throw;
        }
    }

    private async Task<MaxioSubscription?> Lookup(SubscriptionEnrollment record, CancellationToken ct)
    {
        var result = await _maxio.Get<Envelope<MaxioSubscription>>("subscriptions/lookup.json?reference=" + MaxioTransport.Encode(record.Reference), true, ct);
        var subscription = result?.Subscription;
        if (subscription != null && (subscription.Customer?.Reference != "eshop-user-" + record.UserId || subscription.Product?.Handle != record.ProductHandle))
            throw new MaxioException();
        return subscription;
    }

    private async Task<SubscriptionDto> ToDto(MaxioSubscription subscription, CancellationToken ct)
        => new(subscription.Id, subscription.Product?.Handle, subscription.Product?.Name, subscription.ProductPriceInCents, (await Site(ct)).Currency, subscription.Product?.Interval, subscription.Product?.IntervalUnit, subscription.State, subscription.CurrentPeriodEndsAt, subscription.PaymentCollectionMethod);

    public async Task<SubscriptionDto> Subscribe(ApplicationUser user, string handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle) || handle.Length > 100 || user.Id.Length > 100) throw new PlanUnavailableException();
        await _gate.Lock.WaitAsync(ct);
        try
        {
            var record = await _db.SubscriptionEnrollments.FindAsync(new object[] { _maxio.SiteKey, user.Id, handle }, ct);
            if (record != null) return await Resolve(record, ct);
            var product = (await Products(ct)).SingleOrDefault(p => p.Handle == handle && p.ArchivedAt == null);
            if (product == null) throw new PlanUnavailableException();
            var collectionMethod = CollectionMethod(await Site(ct));
            var customer = await EnsureCustomer(user, ct);
            record = new SubscriptionEnrollment { Site = _maxio.SiteKey, UserId = user.Id, ProductHandle = handle, Reference = Guid.NewGuid().ToString(), UniquenessToken = Guid.NewGuid().ToString() };
            _db.SubscriptionEnrollments.Add(record);
            try { await _db.SaveChangesAsync(ct); }
            catch (DbUpdateException)
            {
                // Another host acquired the same reservation. Never submit from the loser.
                _db.Entry(record).State = EntityState.Detached;
                record = await _db.SubscriptionEnrollments.FindAsync(new object[] { _maxio.SiteKey, user.Id, handle }, ct);
                if (record == null) throw;
                return await Resolve(record, ct);
            }

            // Once reserved, finish or reconcile even if the caller disconnects.
            var committedCt = CancellationToken.None;
            try
            {
                var body = new { subscription = new { product_handle = handle, customer_id = customer.Id, reference = record.Reference, payment_collection_method = collectionMethod }, uniqueness_token = record.UniquenessToken };
                var created = (await _maxio.Post<Envelope<MaxioSubscription>>("subscriptions.json", body, committedCt))?.Subscription ?? throw new MaxioException();
                record.SubscriptionId = created.Id;
                await _db.SaveChangesAsync(committedCt);
            }
            catch (MaxioException ex) when (ex.Status is HttpStatusCode.UnprocessableEntity or HttpStatusCode.TooManyRequests or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                // These responses reject the submission; there is no ambiguous outcome.
                _db.SubscriptionEnrollments.Remove(record);
                await _db.SaveChangesAsync(committedCt);
                throw;
            }
            catch (MaxioException)
            {
                // A timeout/409 does not reveal whether the first submission succeeded.
                // Leave the reservation in place even if lookup cannot yet find it.
                return await Resolve(record, committedCt);
            }
            return await Resolve(record, committedCt);
        }
        finally { _gate.Lock.Release(); }
    }

    private async Task<SubscriptionDto> Resolve(SubscriptionEnrollment record, CancellationToken ct)
    {
        var subscription = record.SubscriptionId.HasValue
            ? (await _maxio.Get<Envelope<MaxioSubscription>>($"subscriptions/{record.SubscriptionId}.json", ct: ct))?.Subscription
            : await Lookup(record, ct);
        if (subscription == null) throw new EnrollmentPendingException();
        if (subscription.Customer?.Reference != "eshop-user-" + record.UserId || subscription.Product?.Handle != record.ProductHandle) throw new MaxioException();
        if (!record.SubscriptionId.HasValue) { record.SubscriptionId = subscription.Id; await _db.SaveChangesAsync(ct); }
        return await ToDto(subscription, ct);
    }

    public async Task<IReadOnlyList<SubscriptionDto>> MySubscriptions(ApplicationUser user, CancellationToken ct)
    {
        var customer = await FindCustomer(user, ct);
        if (customer == null) return Array.Empty<SubscriptionDto>();
        var result = await _maxio.Get<List<Envelope<MaxioSubscription>>>($"customers/{customer.Id}/subscriptions.json", ct: ct) ?? throw new MaxioException();
        var currency = (await Site(ct)).Currency;
        return result.Where(x => x.Subscription != null).Select(x => x.Subscription!).Select(s =>
            new SubscriptionDto(s.Id, s.Product?.Handle, s.Product?.Name, s.ProductPriceInCents, currency, s.Product?.Interval, s.Product?.IntervalUnit, s.State, s.CurrentPeriodEndsAt, s.PaymentCollectionMethod)).ToList();
    }
}
