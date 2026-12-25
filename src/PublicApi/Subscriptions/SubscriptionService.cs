using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record PlanDto(string Handle, string Name, string? Description, long PriceInCents, string Currency, int Interval, string IntervalUnit);
public record SubscriptionDto(long Id, string? PlanHandle, string? PlanName, long PriceInCents, string? Currency, string? State, DateTimeOffset? NextBillingDate);
public record EnrollmentResult(SubscriptionDto? Subscription, bool Pending);

public sealed class SubscriptionService
{
    private readonly MaxioClient _maxio;
    private readonly AppIdentityDbContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionService> _logger;
    public SubscriptionService(MaxioClient maxio, AppIdentityDbContext db, UserManager<ApplicationUser> users, ILogger<SubscriptionService> logger) { _maxio = maxio; _db = db; _users = users; _logger = logger; }

    private static string? Str(JsonNode? n, string name) => n?[name]?.GetValue<string>();
    private static long Number(JsonNode? n, string name) => n?[name]?.GetValue<long>() ?? throw new MaxioException("Maxio response is missing a required number.");
    private static JsonNode Required(JsonNode? n, string name) => n?[name] ?? throw new MaxioException("Maxio response is missing required data.");
    private static string CustomerRef(ApplicationUser user) => "eshop-user-" + user.Id;
    private static SubscriptionDto MapSubscription(JsonNode n) => new(Number(n, "id"), Str(n["product"], "handle"), Str(n["product"], "name"), Number(n, "product_price_in_cents"), Str(n, "currency"), Str(n, "state"), DateTimeOffset.TryParse(Str(n, "current_period_ends_at"), out var date) ? date : null);

    private async Task<ApplicationUser> User(string? name)
    {
        var user = name == null ? null : await _users.FindByNameAsync(name);
        return user ?? throw new UnauthorizedAccessException();
    }

    public async Task<IReadOnlyList<PlanDto>> Plans(CancellationToken ct)
    {
        var site = Required(await _maxio.Site(ct), "site");
        var currency = Str(site, "currency") ?? throw new MaxioException("Maxio site currency is missing.");
        var products = await _maxio.Products(ct);
        return products.Where(p => p["archived_at"] == null && Str(p, "handle") != null)
            .Select(p => new PlanDto(Str(p, "handle")!, Str(p, "name") ?? "", Str(p, "description"), Number(p, "price_in_cents"), currency, (int)Number(p, "interval"), Str(p, "interval_unit") ?? "")).ToList();
    }

    public async Task<IReadOnlyList<SubscriptionDto>> Mine(string? name, CancellationToken ct)
    {
        var user = await User(name);
        var customer = await _maxio.Customer(CustomerRef(user), ct);
        if (customer == null) return Array.Empty<SubscriptionDto>();
        var id = Number(Required(customer, "customer"), "id");
        if (await _maxio.CustomerSubscriptions(id, ct) is not JsonArray subscriptions) throw new MaxioException("Maxio returned an invalid subscription list.");
        return subscriptions.Select(s => MapSubscription(Required(s, "subscription"))).ToList();
    }

    public async Task<EnrollmentResult> Subscribe(string? name, string handle, CancellationToken ct)
    {
        var user = await User(name);
        if (string.IsNullOrWhiteSpace(user.Email)) throw new ArgumentException("The account needs an email address.");
        var product = (await _maxio.Products(ct)).SingleOrDefault(p => p["archived_at"] == null && string.Equals(Str(p, "handle"), handle, StringComparison.Ordinal));
        if (product == null) throw new ArgumentException("The selected plan is not available.");
        var siteDetails = Required(await _maxio.Site(ct), "site");
        var collectionMethod = siteDetails["relationship_invoicing_enabled"]?.GetValue<bool>() == true ? "remittance" : "invoice";
        var customerReference = CustomerRef(user);
        var customer = await _maxio.Customer(customerReference, ct);
        if (customer == null)
        {
            try { customer = await _maxio.CreateCustomer(customerReference, user.Email, ct); }
            catch (MaxioException ex) when (ex.Status == HttpStatusCode.UnprocessableEntity)
            {
                customer = await _maxio.Customer(customerReference, ct);
                if (customer == null) throw;
            }
        }
        var customerId = Number(Required(customer, "customer"), "id");
        // Include the target site and Maxio product ID in the reservation key. The primary key
        // arbitrates concurrent requests across application instances sharing the identity DB.
        var site = new Uri(string.IsNullOrWhiteSpace(_maxio.Options.BaseUrl) ? $"https://{_maxio.Options.Subdomain}.chargify.com" : _maxio.Options.BaseUrl).GetLeftPart(UriPartial.Path).TrimEnd('/').ToLowerInvariant();
        var key = $"{site}:{user.Id}:{Number(product, "id")}";
        if (key.Length > 450) throw new MaxioException("Enrollment key is too long.");
        var existing = await _db.SubscriptionEnrollments.AsNoTracking().SingleOrDefaultAsync(x => x.Key == key, ct);
        if (existing != null) return await Resolve(existing.Reference, customerId, handle, ct);

        var reservation = new SubscriptionEnrollment { Key = key, Reference = "eshop-sub-" + Guid.NewGuid().ToString("N") };
        _db.SubscriptionEnrollments.Add(reservation);
        try { await _db.SaveChangesAsync(ct); }
        catch (Exception ex) when (ex is DbUpdateException || ex is ArgumentException)
        {
            _db.Entry(reservation).State = EntityState.Detached;
            existing = await _db.SubscriptionEnrollments.AsNoTracking().SingleOrDefaultAsync(x => x.Key == key, ct);
            if (existing == null) throw;
            return await Resolve(existing.Reference, customerId, handle, ct);
        }

        // Once reserved, a lost response is ambiguous. Never automatically repeat the POST.
        // A later request can reconcile by reference without risking a second charge.
        try
        {
            var result = await _maxio.CreateSubscription(customerId, handle, reservation.Reference, collectionMethod, CancellationToken.None);
            return new EnrollmentResult(MapSubscription(Required(result, "subscription")), false);
        }
        catch (Exception ex) when (ex is MaxioException || ex is HttpRequestException || ex is TaskCanceledException)
        {
            _logger.LogWarning("Enrollment {Reference} needs reconciliation after {ErrorType}; Maxio status {Status}.", reservation.Reference, ex.GetType().Name, (ex as MaxioException)?.Status);
            return new EnrollmentResult(null, true);
        }
    }

    private async Task<EnrollmentResult> Resolve(string reference, long customerId, string handle, CancellationToken ct)
    {
        var result = await _maxio.Subscription(reference, ct);
        if (result == null) return new EnrollmentResult(null, true);
        var subscription = Required(result, "subscription");
        if (Number(subscription["customer"], "id") != customerId || Str(subscription["product"], "handle") != handle)
            throw new MaxioException("Maxio subscription does not match the enrollment.");
        return new EnrollmentResult(MapSubscription(subscription), false);
    }
}
