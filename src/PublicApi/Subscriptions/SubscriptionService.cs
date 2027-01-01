using System;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public class SubscriptionService
{
    private readonly MaxioClient _maxio;
    private readonly AppIdentityDbContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioClient maxio, AppIdentityDbContext db, UserManager<ApplicationUser> users, ILogger<SubscriptionService> logger)
    {
        _maxio = maxio;
        _db = db;
        _users = users;
        _logger = logger;
    }

    private async Task<ApplicationUser?> CurrentUser(ClaimsPrincipal principal)
    {
        var id = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        return string.IsNullOrEmpty(id) ? null : await _users.FindByIdAsync(id);
    }

    private static string CustomerReference(ApplicationUser user) => "eshop-user-" + user.Id;
    private static SubscriptionDto ToDto(MaxioSubscription s, string currency) => new(s.Id, s.Product?.Handle,
        s.Product?.Name, s.PriceInCents, currency, s.State, s.CurrentPeriodEndsAt,
        s.Product?.Interval, s.Product?.IntervalUnit, s.PaymentCollectionMethod);
    private IResult Unavailable(MaxioException ex)
    {
        _logger.LogWarning("Maxio request failed with status {Status}", ex.StatusCode);
        return Results.Problem(statusCode: StatusCodes.Status502BadGateway, title: "Billing service unavailable");
    }

    public async Task<IResult> Plans(ClaimsPrincipal principal, CancellationToken ct)
    {
        if (await CurrentUser(principal) == null) return Results.Unauthorized();
        try
        {
            var site = await _maxio.Site(ct);
            var products = await _maxio.Products(ct);
            return Results.Ok(products.Select(p => new PlanDto(p.Handle!, p.Name, p.Description, p.PriceInCents,
                site.Currency, p.Interval, p.IntervalUnit, p.RequiresPaymentMethod, p.InitialChargeInCents,
                p.TrialPriceInCents, p.TrialInterval, p.TrialIntervalUnit, p.Taxable, site.InvoiceMethod)));
        }
        catch (MaxioException ex) { return Unavailable(ex); }
    }

    public async Task<IResult> Mine(ClaimsPrincipal principal, CancellationToken ct)
    {
        var user = await CurrentUser(principal);
        if (user == null) return Results.Unauthorized();
        try
        {
            var customer = await _maxio.FindCustomer(CustomerReference(user), ct);
            if (customer == null) return Results.Ok(Array.Empty<SubscriptionDto>());
            var site = await _maxio.Site(ct);
            var subscriptions = await _maxio.CustomerSubscriptions(customer.Id, ct);
            return Results.Ok(subscriptions.Where(s => s.Customer?.Id == customer.Id &&
                s.Product?.ProductFamily?.Handle == _maxio.Family).Select(s => ToDto(s, site.Currency)));
        }
        catch (MaxioException ex) { return Unavailable(ex); }
    }

    public async Task<IResult> Subscribe(ClaimsPrincipal principal, SubscribeRequest request, CancellationToken ct)
    {
        var user = await CurrentUser(principal);
        if (user == null) return Results.Unauthorized();
        if (string.IsNullOrWhiteSpace(user.Email)) return Results.BadRequest(new { error = "Your account requires an email address." });
        if (!request.AcceptInvoiceBilling) return Results.BadRequest(new { error = "Confirm invoice billing to subscribe; payments will not be collected automatically." });
        if (string.IsNullOrWhiteSpace(request.PlanHandle) || request.PlanHandle.Length > 255 ||
            string.IsNullOrWhiteSpace(request.FirstName) || request.FirstName.Length > 255 ||
            string.IsNullOrWhiteSpace(request.LastName) || request.LastName.Length > 255)
            return Results.BadRequest(new { error = "A plan handle, first name and last name are required (maximum 255 characters each)." });

        try
        {
            var products = await _maxio.Products(ct);
            var product = products.SingleOrDefault(p => p.Handle == request.PlanHandle);
            if (product == null) return Results.BadRequest(new { error = "The selected plan is not available." });
            if (product.RequiresPaymentMethod) return Results.BadRequest(new { error = "This plan requires a payment method; payment collection is not available here." });
            var site = await _maxio.Site(ct);
            var customer = await _maxio.EnsureCustomer(CustomerReference(user), user.Email,
                request.FirstName.Trim(), request.LastName.Trim(), ct);

            // A durable unique reservation prevents two processes from submitting the same enrollment.
            var keyMaterial = string.Join("\n", _maxio.Scope, _maxio.Family, user.Id, product.Handle);
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(keyMaterial)));
            var existing = await _db.SubscriptionEnrollments.AsNoTracking().SingleOrDefaultAsync(x => x.Key == key, ct);
            if (existing != null) return await Existing(existing.Reference, customer.Id, product.Handle!, site.Currency, ct);
            var enrollment = new SubscriptionEnrollment { Key = key, Reference = Guid.NewGuid().ToString(), CreatedAtUtc = DateTime.UtcNow };
            _db.SubscriptionEnrollments.Add(enrollment);
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is DbUpdateException || ex is ArgumentException)
            {
                _db.Entry(enrollment).State = EntityState.Detached;
                enrollment = await _db.SubscriptionEnrollments.AsNoTracking().SingleOrDefaultAsync(x => x.Key == key, ct);
                if (enrollment == null) throw;
                return await Existing(enrollment.Reference, customer.Id, product.Handle!, site.Currency, ct);
            }

            // Once reserved, finish independently of a disconnected shopper; never repeat an uncertain POST.
            try
            {
                var subscription = await _maxio.CreateSubscription(customer.Id, product.Handle!, enrollment.Reference, site.InvoiceMethod, CancellationToken.None);
                if (subscription.Customer?.Id != customer.Id || subscription.Product?.Handle != product.Handle)
                    return Pending(enrollment.Reference);
                if (subscription.State == "pending" || subscription.State == "assessing") return Pending(enrollment.Reference);
                return Results.Ok(ToDto(subscription, site.Currency));
            }
            catch (MaxioException ex)
            {
                _logger.LogWarning("Maxio enrollment outcome is uncertain; status {Status}", ex.StatusCode);
                return await Existing(enrollment.Reference, customer.Id, product.Handle!, site.Currency, CancellationToken.None);
            }
        }
        catch (MaxioException ex) { return Unavailable(ex); }
    }

    private async Task<IResult> Existing(string reference, long customerId, string productHandle, string currency, CancellationToken ct)
    {
        try
        {
            var subscription = await _maxio.FindSubscription(reference, ct);
            if (subscription?.Customer?.Id == customerId && subscription.Product?.Handle == productHandle &&
                subscription.State != "pending" && subscription.State != "assessing")
                return Results.Ok(ToDto(subscription, currency));
        }
        catch (MaxioException ex) { _logger.LogWarning("Maxio enrollment lookup failed with status {Status}", ex.StatusCode); }
        return Pending(reference);
    }

    private static IResult Pending(string reference) => Results.Json(new { status = "pending", operationId = reference, message = "The subscription outcome is being checked. Retry this request or contact support if it remains pending." }, statusCode: StatusCodes.Status202Accepted);
}
