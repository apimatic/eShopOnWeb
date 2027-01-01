using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record Plan(string Handle, string Name, string? Description, long PriceInCents, string Currency, int Interval, string IntervalUnit, bool RequiresPaymentMethod, string PaymentCollectionMethod);
public record Subscription(long Id, string? PlanHandle, string? PlanName, long? PriceInCents, string? Currency, string State, string? NextBillingDate, string? PaymentCollectionMethod);

public sealed class EnrollmentPendingException : Exception { }
public sealed class InvalidPlanException : Exception { }

public class SubscriptionService
{
    private readonly MaxioClient _maxio;
    private readonly AppIdentityDbContext _db;
    public SubscriptionService(MaxioClient maxio, AppIdentityDbContext db) { _maxio = maxio; _db = db; }

    public async Task<List<Plan>> Plans()
    {
        var (products, currency, collectionMethod) = await _maxio.Plans();
        return products.Select(x => x["product"]!)
            .Where(x => x["archived_at"] is null && x["handle"] is not null)
            .Select(x => new Plan(x["handle"]!.GetValue<string>(), x["name"]!.GetValue<string>(),
                x["description"]?.GetValue<string>(), x["price_in_cents"]!.GetValue<long>(), currency,
                x["interval"]!.GetValue<int>(), x["interval_unit"]!.GetValue<string>(), x["require_credit_card"]!.GetValue<bool>(), collectionMethod))
            .ToList();
    }

    private static string CustomerReference(ApplicationUser user) => "eshop-" + user.Id;
    private static Subscription Map(JsonNode s) => new(
        s["id"]!.GetValue<long>(), s["product"]?["handle"]?.GetValue<string>(), s["product"]?["name"]?.GetValue<string>(),
        s["product_price_in_cents"]?.GetValue<long>(), s["currency"]?.GetValue<string>(), s["state"]!.GetValue<string>(),
        s["current_period_ends_at"]?.GetValue<string>(), s["payment_collection_method"]?.GetValue<string>());

    private async Task<JsonNode> EnsureCustomer(ApplicationUser user)
    {
        var reference = CustomerReference(user);
        var customer = await _maxio.Customer(reference);
        if (customer != null) return customer;
        if (string.IsNullOrWhiteSpace(user.Email)) throw new InvalidOperationException("Account has no email address.");
        var firstName = user.Email.Split('@')[0];
        try { await _maxio.CreateCustomer(reference, user.Email, firstName, "Shopper"); }
        catch (Exception ex) when (ex is MaxioException || ex is System.Net.Http.HttpRequestException || ex is TaskCanceledException)
        {
            // The customer reference is unique at Maxio; a concurrent create or a
            // timed-out create can be resolved by looking up that reference.
            customer = await _maxio.Customer(reference);
            if (customer == null) throw;
        }
        return customer ?? await _maxio.Customer(reference) ?? throw new InvalidOperationException("Customer could not be read back.");
    }

    public async Task<Subscription> Subscribe(ApplicationUser user, string handle)
    {
        var plan = (await Plans()).SingleOrDefault(p => p.Handle == handle);
        if (plan == null || plan.RequiresPaymentMethod) throw new InvalidPlanException();
        await EnsureCustomer(user);

        var input = $"{_maxio.SiteKey.Length}:{_maxio.SiteKey}{user.Id.Length}:{user.Id}{handle.Length}:{handle}";
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
        var reservation = new SubscriptionEnrollment { Key = key, Reference = Guid.NewGuid().ToString(), UserId = user.Id, ProductHandle = handle, Site = _maxio.SiteKey, CreatedAtUtc = DateTime.UtcNow };
        var created = false;
        _db.SubscriptionEnrollments.Add(reservation);
        try { await _db.SaveChangesAsync(); created = true; }
        catch (Exception ex) when (ex is DbUpdateException || ex is ArgumentException)
        {
            _db.Entry(reservation).State = EntityState.Detached;
            reservation = (await _db.SubscriptionEnrollments.FindAsync(key))!;
            if (reservation == null) throw;
        }

        JsonNode? subscription;
        if (created)
        {
            try { subscription = await _maxio.CreateSubscription(CustomerReference(user), handle, reservation.Reference, plan.PaymentCollectionMethod); }
            catch (Exception ex) when (ex is MaxioException || ex is System.Net.Http.HttpRequestException || ex is TaskCanceledException)
            {
                // A failed response is not proof the operation failed. Never submit
                // a new enrollment for this reservation without reconciliation.
                subscription = await _maxio.FindSubscription(reservation.Reference);
                if (subscription == null) throw new EnrollmentPendingException();
            }
        }
        else
        {
            subscription = reservation.SubscriptionId is long id
                ? await _maxio.ReadSubscription(id)
                : await _maxio.FindSubscription(reservation.Reference);
            if (subscription == null) throw new EnrollmentPendingException();
        }
        if (subscription["customer"]?["reference"]?.GetValue<string>() != CustomerReference(user) ||
            subscription["product"]?["handle"]?.GetValue<string>() != handle)
            throw new InvalidOperationException("Billing subscription ownership does not match the enrollment.");
        var subscriptionId = subscription["id"]!.GetValue<long>();
        reservation.SubscriptionId = subscriptionId;
        await _db.SaveChangesAsync();
        return Map(await _maxio.ReadSubscription(subscriptionId));
    }

    public async Task<List<Subscription>> Mine(ApplicationUser user)
    {
        var customer = await _maxio.Customer(CustomerReference(user));
        if (customer == null) return new List<Subscription>();
        var rows = await _maxio.CustomerSubscriptions(customer["id"]!.GetValue<long>());
        return rows.Select(x => Map(x["subscription"]!)).ToList();
    }
}
