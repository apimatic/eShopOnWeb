using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record PlanDto(string Handle, string Name, string? Description, long PriceInCents, string Currency, int Interval, string IntervalUnit, bool RequiresPaymentMethod);
public record SubscriptionDto(long Id, string? PlanHandle, string? PlanName, long PriceInCents, string Currency, string State, DateTimeOffset? NextBillingDate, string? PaymentCollectionMethod);
public sealed class SubscribeRequest { public string? ProductHandle { get; set; } }
public sealed class EnrollmentPendingException : Exception { }
public sealed class InvalidPlanException : Exception { }
public sealed class SubscriptionConcurrency { public SemaphoreSlim Gate { get; } = new(1, 1); }

public sealed class SubscriptionService
{
    private readonly MaxioClient _maxio;
    private readonly AppIdentityDbContext _db;
    private readonly SubscriptionConcurrency _concurrency;
    private readonly string _scope;

    public SubscriptionService(MaxioClient maxio, AppIdentityDbContext db, SubscriptionConcurrency concurrency, IOptions<MaxioOptions> options)
    {
        _maxio = maxio;
        _db = db;
        _concurrency = concurrency;
        var settings = options.Value;
        var site = string.IsNullOrWhiteSpace(settings.BaseUrl) ? $"https://{settings.Subdomain}.chargify.com" : settings.BaseUrl.TrimEnd('/');
        _scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(site + "|" + settings.ProductFamilyHandle)));
    }

    private static string CustomerReference(ApplicationUser user) => "eshop-" + user.Id;
    private static SubscriptionDto Dto(MaxioSubscription subscription, string currency) => new(
        subscription.Id, subscription.Product?.Handle, subscription.Product?.Name, subscription.ProductPriceInCents,
        currency, subscription.State, subscription.CurrentPeriodEndsAt, subscription.PaymentCollectionMethod);

    public async Task<IReadOnlyList<PlanDto>> Plans(CancellationToken ct)
    {
        var products = await _maxio.Products(ct);
        var currency = await _maxio.Currency(ct);
        return products.Select(p => new PlanDto(p.Handle, p.Name, p.Description, p.PriceInCents, currency, p.Interval, p.IntervalUnit, p.RequireCreditCard)).ToList();
    }

    public async Task<IReadOnlyList<SubscriptionDto>> MySubscriptions(ApplicationUser user, CancellationToken ct)
    {
        var customer = await _maxio.Customer(CustomerReference(user), ct);
        if (customer == null) return Array.Empty<SubscriptionDto>();
        var subscriptions = await _maxio.CustomerSubscriptions(customer.Id, ct);
        var currency = await _maxio.Currency(ct);
        return subscriptions.Select(s => Dto(s, currency)).ToList();
    }

    public async Task<SubscriptionDto> Subscribe(ApplicationUser user, string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle) || handle.Length > 200) throw new InvalidPlanException();
        // This lock also makes reservations atomic with the EF in-memory provider.
        // The database primary key is the cross-process authority with SQL Server.
        await _concurrency.Gate.WaitAsync(ct);
        try
        {
            var reservation = await _db.SubscriptionEnrollments.FindAsync(new object[] { _scope, user.Id, handle }, ct);
            if (reservation != null) return await Reconcile(user, reservation, ct);

            var product = (await _maxio.Products(ct)).SingleOrDefault(p => p.Handle == handle);
            if (product == null || product.RequireCreditCard) throw new InvalidPlanException();
            if (string.IsNullOrWhiteSpace(user.Email)) throw new InvalidPlanException();
            var customerReference = CustomerReference(user);
            var customer = await _maxio.Customer(customerReference, ct);
            if (customer == null)
            {
                try { customer = await _maxio.CreateCustomer(customerReference, user.Email, ct); }
                catch (MaxioUnavailableException)
                {
                    // Customer references are unique at Maxio, including across app instances.
                    customer = await _maxio.Customer(customerReference, ct);
                    if (customer == null) throw;
                }
            }

            reservation = new SubscriptionEnrollment { Scope = _scope, UserId = user.Id, ProductHandle = handle, Reference = Guid.NewGuid().ToString(), UniquenessToken = Guid.NewGuid().ToString() };
            _db.SubscriptionEnrollments.Add(reservation);
            try { await _db.SaveChangesAsync(ct); }
            catch (DbUpdateException)
            {
                _db.Entry(reservation).State = EntityState.Detached;
                reservation = await _db.SubscriptionEnrollments.FindAsync(new object[] { _scope, user.Id, handle }, ct);
                if (reservation == null) throw;
                return await Reconcile(user, reservation, ct);
            }

            // From this point, any failure can mean Maxio accepted the request. Never
            // submit a second create; future calls reconcile using the saved reference.
            var created = await _maxio.CreateSubscription(customer.Id, handle, reservation.Reference, reservation.UniquenessToken, ct);
            var subscription = await _maxio.Subscription(created.Id, ct);
            return await Confirm(user, handle, subscription, ct);
        }
        finally { _concurrency.Gate.Release(); }
    }

    private async Task<SubscriptionDto> Reconcile(ApplicationUser user, SubscriptionEnrollment reservation, CancellationToken ct)
    {
        var subscription = await _maxio.SubscriptionByReference(reservation.Reference, ct);
        if (subscription == null) throw new EnrollmentPendingException();
        return await Confirm(user, reservation.ProductHandle, subscription, ct);
    }

    private async Task<SubscriptionDto> Confirm(ApplicationUser user, string handle, MaxioSubscription subscription, CancellationToken ct)
    {
        if (subscription.Customer?.Reference != CustomerReference(user) || subscription.Product?.Handle != handle) throw new MaxioUnavailableException();
        return Dto(subscription, await _maxio.Currency(ct));
    }
}
