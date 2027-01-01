using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class EnrollmentPendingException : Exception { }
public sealed class UnknownPlanException : Exception { }

public sealed class SubscriptionService
{
    private readonly MaxioClient _maxio;
    private readonly AppIdentityDbContext _db;
    private readonly MaxioOptions _options;
    public SubscriptionService(MaxioClient maxio, AppIdentityDbContext db, IOptions<MaxioOptions> options) { _maxio = maxio; _db = db; _options = options.Value; }
    private static string CustomerReference(string userId) => "eshop-user-" + userId;
    private string ClaimId(string userId, string handle) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", _options.BaseUrl ?? _options.Subdomain, _options.ProductFamilyHandle, userId, handle))));
    private static Subscription ToSubscription(SubscriptionData s, string currency) => new(s.Id, s.Product?.Handle, s.Product?.Name, s.ProductPriceInCents, currency, s.State ?? "unknown", s.CurrentPeriodEndsAt, s.PaymentCollectionMethod);

    public Task<System.Collections.Generic.IReadOnlyList<Plan>> Plans(CancellationToken ct) => _maxio.Plans(ct);

    public async Task<Subscription> Subscribe(ApplicationUser user, string handle, CancellationToken ct)
    {
        var plans = await _maxio.Plans(ct);
        var plan = plans.FirstOrDefault(x => x.Handle == handle) ?? throw new UnknownPlanException();
        var site = await _maxio.Site(ct);
        if (string.IsNullOrWhiteSpace(user.Email)) throw new InvalidOperationException("An email address is required for billing.");
        var customer = await _maxio.EnsureCustomer(CustomerReference(user.Id), user.Email, ct);
        if (customer.Reference != CustomerReference(user.Id)) throw new MaxioException();
        var id = ClaimId(user.Id, handle);
        var claim = await _db.SubscriptionEnrollments.FindAsync(new object[] { id }, ct);
        bool created = false;
        if (claim == null)
        {
            claim = new SubscriptionEnrollment { Id = id, UserId = user.Id, ProductHandle = handle, Reference = Guid.NewGuid().ToString("N") };
            _db.SubscriptionEnrollments.Add(claim);
            try { await _db.SaveChangesAsync(ct); created = true; }
            catch (Exception e) when (e is DbUpdateException || e is ArgumentException)
            {
                _db.Entry(claim).State = EntityState.Detached;
                claim = await _db.SubscriptionEnrollments.FindAsync(new object[] { id }, ct);
                if (claim == null) throw;
            }
        }
        SubscriptionData? subscription;
        if (created)
            subscription = await _maxio.CreateSubscription(handle, customer.Id, claim.Reference, site.RelationshipInvoicingEnabled ? "remittance" : "invoice", ct);
        else
            subscription = await _maxio.FindSubscription(claim.Reference, ct);
        if (subscription == null) throw new EnrollmentPendingException();
        if (subscription.Customer?.Id != customer.Id || subscription.Product?.Handle != handle) throw new MaxioException();
        return ToSubscription(subscription, plan.Currency);
    }

    public async Task<Subscription[]> Mine(ApplicationUser user, CancellationToken ct)
    {
        var customer = await _maxio.FindCustomer(CustomerReference(user.Id), ct);
        if (customer == null) return Array.Empty<Subscription>();
        if (customer.Reference != CustomerReference(user.Id)) throw new MaxioException();
        var currency = (await _maxio.Site(ct)).Currency ?? throw new MaxioException();
        return (await _maxio.CustomerSubscriptions(customer.Id, ct)).Select(s => ToSubscription(s, currency)).ToArray();
    }
}
