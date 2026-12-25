using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionService
{
    // Fixed stripes also protect EF's in-memory provider, which does not enforce unique indexes.
    private static readonly SemaphoreSlim[] Locks = Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly MaxioClient _maxio;
    private readonly AppIdentityDbContext _db;
    public SubscriptionService(MaxioClient maxio, AppIdentityDbContext db) { _maxio = maxio; _db = db; }

    private static string CustomerReference(ApplicationUser user) => "eshop-user-" + user.Id;
    private static SubscriptionDetails Map(MaxioSubscription s) => new(s.Id, s.Product?.Handle, s.Product?.Name, s.ProductPriceInCents, s.Currency, s.State, s.CurrentPeriodEndsAt, s.Product?.Interval, s.Product?.IntervalUnit, s.PaymentCollectionMethod);
    private static string CollectionMethod(Site site) => site.RelationshipInvoicingEnabled switch
    {
        true => "remittance",
        false => "invoice",
        _ => throw new MaxioException("Maxio did not report the site's billing architecture.", 502)
    };

    public async Task<IReadOnlyList<SubscriptionPlan>> Plans(CancellationToken ct)
    {
        var products = await _maxio.GetProducts(ct);
        var site = await _maxio.GetSite(ct);
        var collectionMethod = CollectionMethod(site);
        return products.Select(p => new SubscriptionPlan(p.Handle!, p.Name, p.Description, p.PriceInCents, site.Currency, p.Interval, p.IntervalUnit, p.RequireCreditCard, collectionMethod)).ToArray();
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> Mine(ApplicationUser user, CancellationToken ct)
    {
        var customer = await _maxio.FindCustomer(CustomerReference(user), ct);
        if (customer == null) return Array.Empty<SubscriptionDetails>();
        var subscriptions = await _maxio.GetCustomerSubscriptions(customer.Id, ct);
        return subscriptions.Select(s => Map(s.Subscription)).ToArray();
    }

    // A null result means that an earlier create may still be in flight or needs reconciliation.
    public async Task<SubscriptionDetails?> Subscribe(ApplicationUser user, SubscribeRequest request, CancellationToken ct)
    {
        var handle = request.PlanHandle?.Trim();
        var first = request.FirstName?.Trim();
        var last = request.LastName?.Trim();
        if (string.IsNullOrEmpty(handle) || handle.Length > 200 || string.IsNullOrEmpty(first) || first.Length > 100 || string.IsNullOrEmpty(last) || last.Length > 100 || string.IsNullOrWhiteSpace(user.Email))
            throw new SubscriptionRequestException("A plan handle, first name, last name, and account email are required.", 400);

        var stripe = Locks[(int)((uint)HashCode.Combine(user.Id, handle) % (uint)Locks.Length)];
        await stripe.WaitAsync(ct);
        try
        {
            var existing = await _db.SubscriptionEnrollments.AsNoTracking().SingleOrDefaultAsync(x => x.UserId == user.Id && x.ProductHandle == handle, ct);
            if (existing != null) return await Reconcile(existing, user, ct);

            var product = (await _maxio.GetProducts(ct)).SingleOrDefault(p => p.Handle == handle);
            if (product == null) throw new SubscriptionRequestException("Plan was not found in the configured product family.", 404);
            if (product.RequireCreditCard) throw new SubscriptionRequestException("This plan requires a payment method and cannot be purchased here.", 422);
            var collectionMethod = CollectionMethod(await _maxio.GetSite(ct));

            var reference = CustomerReference(user);
            var customer = await _maxio.FindCustomer(reference, ct);
            if (customer == null)
            {
                try { customer = await _maxio.CreateCustomer(reference, user.Email!, first, last, ct); }
                catch (MaxioException e) when (e.StatusCode == 422)
                {
                    // Customer reference is unique at Maxio; another process may have won the race.
                    customer = await _maxio.FindCustomer(reference, ct);
                    if (customer == null) throw;
                }
            }

            var enrollment = new SubscriptionEnrollment { UserId = user.Id, ProductHandle = handle, Reference = "eshop-sub-" + Guid.NewGuid().ToString("N") };
            _db.SubscriptionEnrollments.Add(enrollment);
            try { await _db.SaveChangesAsync(ct); }
            catch (DbUpdateException)
            {
                _db.ChangeTracker.Clear();
                var winner = await _db.SubscriptionEnrollments.AsNoTracking().SingleOrDefaultAsync(x => x.UserId == user.Id && x.ProductHandle == handle, ct);
                if (winner == null) throw;
                return await Reconcile(winner, user, ct);
            }

            // Once reserved, never issue a second create: even a timeout can hide a successful charge.
            // Do not cancel the remote request when the shopper disconnects.
            var subscription = await _maxio.CreateSubscription(customer.Id, handle, enrollment.Reference, collectionMethod, CancellationToken.None);
            if (subscription == null || subscription.Customer?.Id != customer.Id || subscription.Reference != enrollment.Reference)
                throw new MaxioException("Maxio returned an unexpected subscription.", 502);
            return Map(subscription);
        }
        finally { stripe.Release(); }
    }

    private async Task<SubscriptionDetails?> Reconcile(SubscriptionEnrollment enrollment, ApplicationUser user, CancellationToken ct)
    {
        var subscription = await _maxio.FindSubscription(enrollment.Reference, ct);
        if (subscription == null) return null;
        if (subscription.Reference != enrollment.Reference || subscription.Customer?.Reference != CustomerReference(user))
            throw new MaxioException("Maxio returned an unexpected subscription.", 502);
        return Map(subscription);
    }
}

public sealed class SubscriptionRequestException : Exception
{
    public int StatusCode { get; }
    public SubscriptionRequestException(string message, int statusCode) : base(message) => StatusCode = statusCode;
}
