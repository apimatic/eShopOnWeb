using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

// EF InMemory does not enforce unique indexes; SQL Server additionally enforces the
// reservation across application instances with a unique database index.
public sealed class EnrollmentGate { public SemaphoreSlim Semaphore { get; } = new(1, 1); }

public class SubscriptionEndpoints
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans", Plans).RequireAuthorization().WithTags("Subscriptions");
        app.MapPost("api/subscriptions", Subscribe).RequireAuthorization().WithTags("Subscriptions");
        app.MapGet("api/my-subscriptions", Mine).RequireAuthorization().WithTags("Subscriptions");
    }

    private static async Task<ApplicationUser?> CurrentUser(ClaimsPrincipal principal, UserManager<ApplicationUser> users)
    {
        var name = principal.Identity?.Name;
        return string.IsNullOrWhiteSpace(name) ? null : await users.FindByNameAsync(name);
    }

    private static string CustomerReference(ApplicationUser user) => "eshop-user-" + user.Id;
    private static IResult Unavailable() => Results.Problem("Billing is temporarily unavailable. Please try again later.", statusCode: 503);
    private static IResult Pending() => Results.Problem("Enrollment is being processed or requires reconciliation. Do not submit a new enrollment; contact support if it remains pending.", statusCode: 409);

    private static async Task<IResult> Plans(MaxioClient maxio, ILogger<SubscriptionEndpoints> logger, CancellationToken ct)
    {
        try { return Results.Ok(await maxio.Plans(ct)); }
        catch (Exception e) when (e is MaxioException or HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning("Maxio plan lookup failed: {FailureType}", e.GetType().Name);
            return Unavailable();
        }
    }

    private static async Task<IResult> Mine(ClaimsPrincipal principal, UserManager<ApplicationUser> users, MaxioClient maxio, ILogger<SubscriptionEndpoints> logger, CancellationToken ct)
    {
        var user = await CurrentUser(principal, users);
        if (user == null) return Results.Unauthorized();
        try
        {
            var customer = await maxio.FindCustomer(CustomerReference(user), ct);
            if (customer == null) return Results.Ok(Array.Empty<SubscriptionDto>());
            var currency = await maxio.Currency(ct);
            var subscriptions = await maxio.CustomerSubscriptions(customer.Id, ct);
            return Results.Ok(subscriptions.Where(s => s.Customer?.Id == customer.Id && s.Product?.ProductFamily?.Handle == maxio.Family)
                .Select(s => MaxioClient.ToDto(s, currency)).ToArray());
        }
        catch (Exception e) when (e is MaxioException or HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning("Maxio subscription lookup failed: {FailureType}", e.GetType().Name);
            return Unavailable();
        }
    }

    private static async Task<IResult> Subscribe(SubscribeRequest request, ClaimsPrincipal principal, UserManager<ApplicationUser> users,
        CatalogContext db, MaxioClient maxio, EnrollmentGate gate, ILogger<SubscriptionEndpoints> logger, CancellationToken ct)
    {
        var user = await CurrentUser(principal, users);
        if (user == null) return Results.Unauthorized();
        if (string.IsNullOrWhiteSpace(request.ProductHandle) || request.ProductHandle.Length > 100 ||
            string.IsNullOrWhiteSpace(request.FirstName) || request.FirstName.Length > 100 ||
            string.IsNullOrWhiteSpace(request.LastName) || request.LastName.Length > 100 || string.IsNullOrWhiteSpace(user.Email))
            return Results.BadRequest(new { error = "A product handle, first name, last name, and account email are required." });

        await gate.Semaphore.WaitAsync(ct);
        try
        {
            var handle = request.ProductHandle.Trim();
            var existing = await db.SubscriptionEnrollments.SingleOrDefaultAsync(x => x.Site == maxio.SiteKey && x.Family == maxio.Family && x.UserId == user.Id && x.ProductHandle == handle, ct);
            if (existing != null)
            {
                var recovered = await maxio.FindSubscription(existing.Reference, ct);
                if (recovered == null) return Pending();
                if (recovered.Customer?.Reference != CustomerReference(user) || recovered.Product?.Handle != handle)
                {
                    logger.LogError("Subscription reference {Reference} does not match its enrollment", existing.Reference);
                    return Pending();
                }
                if (existing.SubscriptionId == null) { existing.SubscriptionId = recovered.Id; await db.SaveChangesAsync(ct); }
                return Results.Ok(MaxioClient.ToDto(recovered, await maxio.Currency(ct)));
            }

            var plans = await maxio.Plans(ct);
            var plan = plans.SingleOrDefault(p => p.Handle == handle);
            if (plan == null) return Results.BadRequest(new { error = "The selected plan is not available." });
            if (plan.RequiresPaymentMethod) return Results.BadRequest(new { error = "This plan requires a payment method, which is not supported by this signup flow." });

            var reference = CustomerReference(user);
            var customer = await maxio.FindCustomer(reference, ct) ?? await maxio.CreateCustomer(reference, user.Email, request.FirstName.Trim(), request.LastName.Trim(), ct);
            if (customer.Id <= 0 || customer.Reference != reference) throw new MaxioException(null);
            var enrollment = new SubscriptionEnrollment { Site = maxio.SiteKey, Family = maxio.Family, UserId = user.Id, ProductHandle = handle, Reference = Guid.NewGuid().ToString("N") };
            db.SubscriptionEnrollments.Add(enrollment);
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException)
            {
                // A different instance won the database reservation. Never send another POST.
                db.Entry(enrollment).State = EntityState.Detached;
                return Pending();
            }

            var subscription = await maxio.CreateSubscription(customer.Id, handle, enrollment.Reference, plan.PaymentCollectionMethod, ct);
            if (subscription.Id <= 0 || subscription.Customer?.Id != customer.Id || subscription.Product?.Handle != handle || string.IsNullOrWhiteSpace(subscription.State) || subscription.ProductPriceInCents == null)
                throw new MaxioException(null);
            enrollment.SubscriptionId = subscription.Id;
            await db.SaveChangesAsync(ct);
            return Results.Ok(MaxioClient.ToDto(subscription, plan.Currency));
        }
        catch (Exception e) when (e is MaxioException or HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning("Maxio enrollment failed or has an unknown outcome: {FailureType}, {Status}", e.GetType().Name, (e as MaxioException)?.StatusCode);
            return Unavailable();
        }
        finally { gate.Semaphore.Release(); }
    }
}
