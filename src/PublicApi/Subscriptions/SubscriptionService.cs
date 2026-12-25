using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionService
{
    private static readonly SemaphoreSlim[] Locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly MaxioClient _maxio;
    private readonly CatalogContext _db;
    private readonly MaxioOptions _options;
    public SubscriptionService(MaxioClient maxio, CatalogContext db, IOptions<MaxioOptions> options) { _maxio = maxio; _db = db; _options = options.Value; }

    private static string Reference(string prefix, string value) => prefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private static string CustomerReference(ApplicationUser user) => Reference("eshop-c-", user.Id);
    private string SubscriptionReference(ApplicationUser user, string handle, long siteId) => Reference("eshop-s-", string.Join("\n", siteId, _options.ProductFamilyHandle, user.Id, handle));

    public async Task<object> Plans(CancellationToken ct)
    {
        var (products, site) = await _maxio.Plans(ct);
        return products.Select(p => new { p.Handle, p.Name, p.Description, p.PriceInCents, site.Currency, p.Interval, p.IntervalUnit, p.RequireCreditCard, PaymentCollectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice" });
    }

    private static object View(Subscription s, string defaultCurrency) => new
    {
        s.Id, PlanHandle = s.Product?.Handle, PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents, Currency = s.Currency ?? defaultCurrency,
        Interval = s.Product?.Interval, IntervalUnit = s.Product?.IntervalUnit,
        s.State, s.PaymentCollectionMethod, NextBillingDate = s.CurrentPeriodEndsAt, s.NextAssessmentAt
    };

    public async Task<object> Mine(ApplicationUser user, CancellationToken ct)
    {
        var customer = await _maxio.FindCustomer(CustomerReference(user), ct);
        if (customer == null) return Array.Empty<object>();
        var subscriptions = await _maxio.CustomerSubscriptions(customer.Id, ct);
        var (_, site) = await _maxio.Plans(ct);
        return subscriptions.Select(s => View(s, site.Currency)).ToArray();
    }

    public async Task<(object? Result, string? Error)> Subscribe(ApplicationUser user, string handle, CancellationToken ct)
    {
        var (plans, site) = await _maxio.Plans(ct);
        var plan = plans.SingleOrDefault(p => p.Handle == handle);
        if (plan == null) return (null, "The selected plan is not available.");
        if (plan.RequireCreditCard) return (null, "The selected plan requires a payment method, which is not supported here.");
        if (string.IsNullOrWhiteSpace(user.Email)) return (null, "Your account needs an email address before subscribing.");

        var reference = SubscriptionReference(user, plan.Handle, site.Id);
        var gate = Locks[(int)((uint)StringComparer.Ordinal.GetHashCode(reference) % (uint)Locks.Length)];
        await gate.WaitAsync(ct);
        try
        {
            var customerReference = CustomerReference(user);
            var customer = await _maxio.FindCustomer(customerReference, ct) ?? await _maxio.CreateCustomer(customerReference, user.Email, ct);
            var existing = (await _maxio.CustomerSubscriptions(customer.Id, ct)).FirstOrDefault(s => s.Reference == reference);
            if (existing != null) return (View(existing, site.Currency), null);
            if (await _db.SubscriptionAttempts.AnyAsync(x => x.Reference == reference, ct)) return (null, "A previous signup is awaiting reconciliation. Contact support before retrying.");

            var attempt = new SubscriptionAttempt { Reference = reference, UserId = user.Id, SiteId = site.Id, ProductFamilyHandle = _options.ProductFamilyHandle!, PlanHandle = plan.Handle, CreatedAt = DateTimeOffset.UtcNow };
            _db.SubscriptionAttempts.Add(attempt);
            try { await _db.SaveChangesAsync(ct); }
            catch (DbUpdateException)
            {
                // Another host has already reserved this signup. Never issue a second POST.
                _db.ChangeTracker.Clear();
                if (await _db.SubscriptionAttempts.AnyAsync(x => x.Reference == reference, ct)) return (null, "A previous signup is awaiting reconciliation. Contact support before retrying.");
                throw;
            }
            // Even a 422 may be a post-authentication flow, so every failed POST stays reserved.
            var created = await _maxio.CreateSubscription(customer.Id, plan.Handle, reference, site.RelationshipInvoicingEnabled ? "remittance" : "invoice", ct);
            return (View(created, site.Currency), null);
        }
        finally { gate.Release(); }
    }
}
