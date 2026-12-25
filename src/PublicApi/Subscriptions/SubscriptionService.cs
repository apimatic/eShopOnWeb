using System;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscriptionPlan(string Handle, string? Name, long PriceInCents, string? Currency, int Interval, string? IntervalUnit, bool? RequiresPaymentMethod);
public sealed record SubscriptionView(int Id, string? ProductHandle, string? ProductName, long? PriceInCents, string? Currency, string? State, DateTimeOffset? NextBillingAt, DateTimeOffset? NextAssessmentAt);

public sealed class SubscriptionService
{
    // The database key protects multiple hosts. Stripes also serialize in-memory
    // provider operations, which do not offer relational transaction guarantees.
    private static readonly SemaphoreSlim[] Locks = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IMaxioClient _maxio;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(CatalogContext db, UserManager<ApplicationUser> users, IMaxioClient maxio, ILogger<SubscriptionService> logger)
    {
        _db = db;
        _users = users;
        _maxio = maxio;
        _logger = logger;
    }

    public async Task<IResult> GetPlansAsync(CancellationToken ct)
    {
        try
        {
            var plans = await _maxio.GetProductsAsync(ct);
            return Results.Ok(plans.Where(p => p.ArchivedAt == null && !string.IsNullOrWhiteSpace(p.Handle))
                .Select(p => new SubscriptionPlan(p.Handle!, p.Name, p.PriceInCents, p.Currency, p.Interval, p.IntervalUnit, p.RequireCreditCard)));
        }
        catch (MaxioException ex) { return UpstreamError(ex); }
    }

    public async Task<IResult> GetMySubscriptionsAsync(ClaimsPrincipal principal, CancellationToken ct)
    {
        var user = await ResolveUserAsync(principal);
        if (user == null) return Results.Unauthorized();
        try
        {
            var customer = await _maxio.FindCustomerAsync(CustomerReference(user.Id), ct);
            if (customer == null) return Results.Ok(Array.Empty<SubscriptionView>());
            var subscriptions = await _maxio.GetSubscriptionsAsync(customer.Id, ct);
            // Do not trust an upstream filter to establish ownership by itself.
            return Results.Ok(subscriptions.Where(s => s.Customer?.Id == customer.Id).Select(ToView));
        }
        catch (MaxioException ex) { return UpstreamError(ex); }
    }

    public async Task<IResult> SubscribeAsync(ClaimsPrincipal principal, SubscribeRequest request, CancellationToken ct)
    {
        var user = await ResolveUserAsync(principal);
        if (user == null) return Results.Unauthorized();
        var handle = request.ProductHandle?.Trim();
        if (string.IsNullOrEmpty(handle) || handle.Length > 255)
            return Results.BadRequest(new { error = "A valid productHandle is required." });
        if (string.IsNullOrWhiteSpace(user.Email))
            return Results.BadRequest(new { error = "Your account must have an email address." });

        try
        {
            var product = (await _maxio.GetProductsAsync(ct)).FirstOrDefault(p =>
                p.ArchivedAt == null && string.Equals(p.Handle, handle, StringComparison.Ordinal));
            if (product == null) return Results.NotFound(new { error = "The requested plan is not available." });
            if (product.RequireCreditCard != false)
                return Results.BadRequest(new { error = "This plan requires a payment method or its payment requirement is unknown." });

            var intentId = Hash("eshop-subscription-v1\n" + user.Id + "\n" + handle);
            var reference = "eshop-sub-" + intentId;
            var gate = Locks[Convert.ToInt32(intentId[..2], 16) % Locks.Length];
            await gate.WaitAsync(ct);
            try { return await EnrollAsync(user, handle, intentId, reference, ct); }
            finally { gate.Release(); }
        }
        catch (MaxioException ex) { return UpstreamError(ex); }
    }

    private async Task<IResult> EnrollAsync(ApplicationUser user, string handle, string intentId, string reference, CancellationToken ct)
    {
        var existing = await _db.SubscriptionEnrollments.FindAsync(new object[] { intentId }, ct);
        if (existing != null) return await ReconcileAsync(existing, user, ct);

        var reservation = new SubscriptionEnrollment { Id = intentId, UserId = user.Id, ProductHandle = handle, Reference = reference };
        _db.SubscriptionEnrollments.Add(reservation);
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateException)
        {
            _db.Entry(reservation).State = EntityState.Detached;
            existing = await _db.SubscriptionEnrollments.FindAsync(new object[] { intentId }, ct);
            if (existing == null) throw;
            return await ReconcileAsync(existing, user, ct);
        }

        var dispatched = false;
        try
        {
            var customerReference = CustomerReference(user.Id);
            var customer = await _maxio.FindCustomerAsync(customerReference, ct);
            if (customer == null)
            {
                try
                {
                    // The reference app stores an email, not a first/last name.
                    customer = await _maxio.CreateCustomerAsync(user.Email!, "Customer", user.Email!, customerReference, ct);
                }
                catch (MaxioException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
                {
                    // Another request may have created the same unique customer reference.
                    customer = await _maxio.FindCustomerAsync(customerReference, ct);
                    if (customer == null) throw;
                }
            }
            if (!string.Equals(customer.Reference, customerReference, StringComparison.Ordinal))
                throw new InvalidOperationException("The customer reference returned by Maxio does not match the account.");

            // Recover an existing matching intent if local storage was restored independently.
            var subscription = await _maxio.FindSubscriptionAsync(reference, ct);
            if (subscription == null)
            {
                // The reservation is committed before dispatch. Never issue a second POST
                // after this point, even if the connection fails or the caller disconnects.
                dispatched = true;
                subscription = await _maxio.CreateSubscriptionAsync(customer.Id, handle, reference, ct);
            }
            // An existing subscription is also a side effect that must not be forgotten
            // if persisting the local confirmation fails.
            dispatched = true;
            if (subscription.Customer?.Id != customer.Id || !string.Equals(subscription.Product?.Handle, handle, StringComparison.Ordinal))
                throw new InvalidOperationException("The subscription returned by Maxio does not match the enrollment.");
            reservation.Status = "Complete";
            reservation.SubscriptionId = subscription.Id;
            await _db.SaveChangesAsync(ct);
            return Results.Ok(ToView(subscription));
        }
        catch
        {
            if (!dispatched)
            {
                // No subscription request left this process; retrying this intent is safe.
                _db.SubscriptionEnrollments.Remove(reservation);
                try { await _db.SaveChangesAsync(CancellationToken.None); }
                catch (Exception ex) { _logger.LogWarning(ex, "Could not clear an undispatched subscription reservation."); }
            }
            throw;
        }
    }

    private async Task<IResult> ReconcileAsync(SubscriptionEnrollment reservation, ApplicationUser user, CancellationToken ct)
    {
        if (!string.Equals(reservation.UserId, user.Id, StringComparison.Ordinal)) return Results.Unauthorized();
        var subscription = await _maxio.FindSubscriptionAsync(reservation.Reference, ct);
        if (subscription == null) return Pending();
        var customer = await _maxio.FindCustomerAsync(CustomerReference(user.Id), ct);
        if (customer == null || subscription.Customer?.Id != customer.Id ||
            !string.Equals(subscription.Product?.Handle, reservation.ProductHandle, StringComparison.Ordinal)) return Pending();
        reservation.Status = "Complete";
        reservation.SubscriptionId = subscription.Id;
        await _db.SaveChangesAsync(ct);
        return Results.Ok(ToView(subscription));
    }

    private async Task<ApplicationUser?> ResolveUserAsync(ClaimsPrincipal principal) =>
        principal.Identity?.IsAuthenticated == true && !string.IsNullOrWhiteSpace(principal.Identity.Name)
            ? await _users.FindByNameAsync(principal.Identity.Name) : null;

    private IResult UpstreamError(MaxioException ex)
    {
        _logger.LogWarning("Maxio operation {Operation} failed with status {Status}.", ex.Operation, ex.StatusCode);
        return Results.Json(new { error = "The billing service is unavailable or rejected the request." }, statusCode: StatusCodes.Status502BadGateway);
    }

    private static IResult Pending() => Results.Json(new { status = "pending", message = "The enrollment is being reconciled; it will not be submitted again automatically." }, statusCode: StatusCodes.Status202Accepted);
    private static SubscriptionView ToView(MaxioSubscription s) => new(s.Id, s.Product?.Handle, s.Product?.Name,
        s.ProductPriceInCents, s.Currency, s.State, s.CurrentPeriodEndsAt, s.NextAssessmentAt);
    private static string CustomerReference(string userId) => "eshop-user-" + Hash("eshop-customer-v1\n" + userId);
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
