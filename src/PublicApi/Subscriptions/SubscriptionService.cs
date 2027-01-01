using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class EnrollmentLock { public SemaphoreSlim Gate { get; } = new(1, 1); }
public sealed record SubscribeRequest(string ProductHandle, string FirstName, string LastName);
public sealed record Plan(string Handle, string Name, long PriceInCents, string Currency, int Interval, string IntervalUnit, bool RequiresPaymentMethod);
public sealed record Subscription(long Id, string? ProductHandle, string? ProductName, long PriceInCents, string Currency, string? State, string? NextBillingDate, string? PaymentCollectionMethod);

public sealed class SubscriptionService
{
    private readonly MaxioClient _maxio;
    private readonly AppIdentityDbContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly EnrollmentLock _lock;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioClient maxio, AppIdentityDbContext db, UserManager<ApplicationUser> users, EnrollmentLock enrollmentLock, ILogger<SubscriptionService> logger)
        => (_maxio, _db, _users, _lock, _logger) = (maxio, db, users, enrollmentLock, logger);

    private static string? Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static long Number(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n)
        ? n : throw new JsonException("Missing or invalid billing amount or identifier.");
    private static bool Flag(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
    private static string CustomerReference(ApplicationUser user) => "eshop-user-" + user.Id;
    private Task<ApplicationUser?> User(ClaimsPrincipal principal) => _users.GetUserAsync(principal);
    private async Task<JsonElement> Site(CancellationToken ct) => (await _maxio.Site(ct))!.Value.GetProperty("site");
    private static Subscription MapSubscription(JsonElement sub, string currency)
    {
        var product = sub.TryGetProperty("product", out var p) && p.ValueKind == JsonValueKind.Object ? p : default;
        return new(Number(sub, "id"), product.ValueKind == JsonValueKind.Object ? Text(product, "handle") : null,
            product.ValueKind == JsonValueKind.Object ? Text(product, "name") : null, Number(sub, "product_price_in_cents"),
            currency, Text(sub, "state"), Text(sub, "current_period_ends_at"), Text(sub, "payment_collection_method"));
    }
    private static bool BelongsTo(JsonElement sub, string customerReference, string productHandle)
        => sub.TryGetProperty("customer", out var customer) && Text(customer, "reference") == customerReference &&
           sub.TryGetProperty("product", out var product) && product.ValueKind == JsonValueKind.Object && Text(product, "handle") == productHandle;

    private async Task<IResult> Guard(Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (MaxioException ex)
        {
            _logger.LogWarning("Maxio request failed with HTTP status {Status}.", (int)ex.Status);
            return Results.Problem(statusCode: ex.Status == HttpStatusCode.TooManyRequests ? 503 : 502, title: "Billing service is temporarily unavailable.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or System.Collections.Generic.KeyNotFoundException)
        {
            _logger.LogWarning("Billing request failed ({FailureType}).", ex.GetType().Name);
            return Results.Problem(statusCode: 503, title: "Billing service is temporarily unavailable.");
        }
    }

    public Task<IResult> Plans(ClaimsPrincipal principal, CancellationToken ct) => Guard(async () =>
    {
        if (await User(principal) == null) return Results.Unauthorized();
        var site = await Site(ct);
        var currency = Text(site, "currency") ?? throw new JsonException("Missing site currency.");
        var plans = (await _maxio.Products(ct)).Where(p => Text(p, "handle") != null && Text(p, "archived_at") == null)
            .Select(p => new Plan(Text(p, "handle")!, Text(p, "name") ?? "", Number(p, "price_in_cents"), currency,
                (int)Number(p, "interval"), Text(p, "interval_unit") ?? "", Flag(p, "require_credit_card"))).ToArray();
        return Results.Ok(plans);
    });

    public Task<IResult> Mine(ClaimsPrincipal principal, CancellationToken ct) => Guard(async () =>
    {
        var user = await User(principal);
        if (user == null) return Results.Unauthorized();
        var customer = await _maxio.Customer(CustomerReference(user), ct);
        if (customer == null) return Results.Ok(Array.Empty<Subscription>());
        var id = Number(customer.Value.GetProperty("customer"), "id");
        var site = await Site(ct);
        var currency = Text(site, "currency") ?? throw new JsonException("Missing site currency.");
        var subscriptions = (await _maxio.CustomerSubscriptions(id, ct))!.Value;
        return Results.Ok(subscriptions.EnumerateArray().Select(x => MapSubscription(x.GetProperty("subscription"), currency)).ToArray());
    });

    public Task<IResult> Subscribe(ClaimsPrincipal principal, SubscribeRequest request, CancellationToken ct) => Guard(async () =>
    {
        var user = await User(principal);
        if (user == null || string.IsNullOrWhiteSpace(user.Email)) return Results.Unauthorized();
        if (request == null || string.IsNullOrWhiteSpace(request.ProductHandle) || request.ProductHandle.Length > 200 ||
            string.IsNullOrWhiteSpace(request.FirstName) || request.FirstName.Length > 100 ||
            string.IsNullOrWhiteSpace(request.LastName) || request.LastName.Length > 100)
            return Results.BadRequest(new { error = "Product handle, first name and last name are required." });

        await _lock.Gate.WaitAsync(ct);
        try
        {
            var site = await Site(ct);
            var currency = Text(site, "currency") ?? throw new JsonException("Missing site currency.");
            var product = (await _maxio.Products(ct)).FirstOrDefault(p => Text(p, "handle") == request.ProductHandle && Text(p, "archived_at") == null);
            if (product.ValueKind == JsonValueKind.Undefined) return Results.BadRequest(new { error = "Plan is not available." });
            if (Flag(product, "require_credit_card")) return Results.UnprocessableEntity(new { error = "This plan requires a payment method." });

            var customerReference = CustomerReference(user);
            var customer = await _maxio.Customer(customerReference, ct);
            if (customer == null)
            {
                try
                {
                    customer = await _maxio.CreateCustomer(new { customer = new { first_name = request.FirstName.Trim(), last_name = request.LastName.Trim(), email = user.Email, reference = customerReference }, uniqueness_token = Guid.NewGuid().ToString() }, ct);
                }
                catch (MaxioException ex) when (ex.Status == HttpStatusCode.UnprocessableEntity || ex.Status == HttpStatusCode.Conflict)
                {
                    customer = await _maxio.Customer(customerReference, ct);
                    if (customer == null) throw;
                }
            }

            var enrollment = await _db.SubscriptionEnrollments.FindAsync(new object[] { user.Id, request.ProductHandle }, ct);
            var createdClaim = false;
            if (enrollment == null)
            {
                enrollment = new SubscriptionEnrollment { UserId = user.Id, ProductHandle = request.ProductHandle, Reference = "eshop-" + Guid.NewGuid().ToString("N") };
                _db.SubscriptionEnrollments.Add(enrollment);
                try { await _db.SaveChangesAsync(ct); createdClaim = true; }
                catch (DbUpdateException)
                {
                    _db.Entry(enrollment).State = EntityState.Detached;
                    enrollment = await _db.SubscriptionEnrollments.FindAsync(new object[] { user.Id, request.ProductHandle }, ct);
                    if (enrollment == null) throw;
                }
            }
            if (!createdClaim) return await Reconcile(enrollment, customerReference, currency, ct);

            // Once the claim is committed, a disconnect or timeout must not trigger another create.
            var createSucceeded = false;
            try
            {
                var response = await _maxio.CreateSubscription(new
                {
                    subscription = new { product_handle = request.ProductHandle, customer_reference = customerReference,
                        reference = enrollment.Reference, payment_collection_method = Flag(site, "relationship_invoicing_enabled") ? "remittance" : "invoice" },
                    uniqueness_token = enrollment.Reference
                }, CancellationToken.None);
                createSucceeded = true;
                var id = Number(response!.Value.GetProperty("subscription"), "id");
                var read = (await _maxio.ReadSubscription(id, CancellationToken.None))!.Value.GetProperty("subscription");
                if (!BelongsTo(read, customerReference, request.ProductHandle)) throw new JsonException("Unexpected subscription owner.");
                return Results.Ok(MapSubscription(read, currency));
            }
            catch (MaxioException ex) when (!createSucceeded && ex.Status == HttpStatusCode.UnprocessableEntity)
            {
                _db.SubscriptionEnrollments.Remove(enrollment);
                await _db.SaveChangesAsync(CancellationToken.None);
                return Results.UnprocessableEntity(new { error = "Maxio rejected this enrollment. Check the plan and billing configuration." });
            }
            catch (Exception ex) when (ex is MaxioException or HttpRequestException or TaskCanceledException or JsonException or System.Collections.Generic.KeyNotFoundException)
            {
                _logger.LogWarning("Enrollment outcome is uncertain ({FailureType}); reconciling by reference.", ex.GetType().Name);
                return await Reconcile(enrollment, customerReference, currency, CancellationToken.None);
            }
        }
        finally { _lock.Gate.Release(); }
    });

    private async Task<IResult> Reconcile(SubscriptionEnrollment enrollment, string customerReference, string currency, CancellationToken ct)
    {
        var match = await _maxio.FindSubscription(enrollment.Reference, ct);
        if (match == null) return Results.Accepted(value: new { status = "pending", message = "Enrollment is being reconciled. Check your subscriptions before retrying." });
        var sub = match.Value.GetProperty("subscription");
        if (!BelongsTo(sub, customerReference, enrollment.ProductHandle)) throw new JsonException("Unexpected subscription owner.");
        return Results.Ok(MapSubscription(sub, currency));
    }
}
