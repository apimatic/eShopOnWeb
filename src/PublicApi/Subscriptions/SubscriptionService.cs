using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscribeRequest(string ProductHandle, string FirstName, string LastName, bool AcceptRemittance,
    long? ExpectedPriceInCents, int? ExpectedInterval, string? ExpectedIntervalUnit);
public sealed record SubscribeResult(bool Pending, bool Created, SubscriptionDto? Subscription, string? PendingStage = null);
public sealed class SubscriptionInputException(string message) : Exception(message);
public sealed class SubscriptionTermsChangedException : Exception;
public sealed class BillingUnavailableException(string message) : Exception(message);

public sealed class SubscriptionService
{
    private readonly CatalogContext _db;
    private readonly MaxioGateway _gateway;
    private readonly MaxioSettings _settings;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(CatalogContext db, MaxioGateway gateway, MaxioSettings settings, ILogger<SubscriptionService> logger)
    {
        _db = db;
        _gateway = gateway;
        _settings = settings;
        _logger = logger;
    }

    private static int ValidatePage(int page) => page is >= 1 and <= 1000000
        ? page : throw new SubscriptionInputException("Page must be between 1 and 1000000.");

    public Task<PageResult<PlanDto>> PlansAsync(CancellationToken ct, int page = 1) => _gateway.ListPlansAsync(ct, ValidatePage(page));

    private string Reference(string kind, string userId, string? handle = null)
    {
        var site = _settings.Subdomain.ToLowerInvariant();
        var family = kind == "subscription" ? _settings.ProductFamilyHandle : string.Empty;
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{site.Length}:{site}:{family.Length}:{family}:{userId.Length}:{userId}:{handle?.Length ?? 0}:{handle}"));
        return $"eshop-{kind}-{Convert.ToHexString(bytes).ToLowerInvariant()}";
    }

    public async Task<PageResult<SubscriptionDto>> MySubscriptionsAsync(ApplicationUser user, CancellationToken ct, int page = 1)
    {
        ValidatePage(page);
        var customer = await _gateway.FindCustomerAsync(Reference("customer", user.Id), ct);
        return customer == null
            ? new PageResult<SubscriptionDto>(Array.Empty<SubscriptionDto>(), false, null)
            : await _gateway.ListSubscriptionsAsync(customer.Id!.Value, ct, page);
    }

    public async Task<SubscribeResult> SubscribeAsync(ApplicationUser user, SubscribeRequest request, CancellationToken ct)
    {
        if (!request.AcceptRemittance)
            throw new SubscriptionInputException("Accept remittance invoicing before subscribing; payment is not collected automatically.");
        if (string.IsNullOrWhiteSpace(request.ProductHandle) || request.ProductHandle.Length > 200 ||
            string.IsNullOrWhiteSpace(request.FirstName) || request.FirstName.Length > 100 ||
            string.IsNullOrWhiteSpace(request.LastName) || request.LastName.Length > 100 ||
            request.ExpectedPriceInCents is null || request.ExpectedInterval is null ||
            string.IsNullOrWhiteSpace(request.ExpectedIntervalUnit) || string.IsNullOrWhiteSpace(user.Email))
            throw new SubscriptionInputException("A plan, its displayed price and interval, first name, last name, and account email are required.");

        var plans = await _gateway.ListPlansAsync(ct);
        if (plans.IsPartial) throw new BillingUnavailableException("The plan catalog is incomplete; subscription was not created.");
        var plan = plans.Items.SingleOrDefault(p => string.Equals(p.Handle, request.ProductHandle, StringComparison.Ordinal));
        if (plan == null) throw new SubscriptionInputException("The selected plan is not available.");
        ValidateTerms(plan, request);

        var customer = await EnsureCustomerAsync(user, request, ct);
        if (customer == null) return new SubscribeResult(true, false, null, "customer");

        // The customer write may have taken time; re-read terms immediately before claiming the signup.
        var latest = await _gateway.ListPlansAsync(ct);
        if (latest.IsPartial) throw new BillingUnavailableException("The plan catalog is incomplete; subscription was not created.");
        plan = latest.Items.SingleOrDefault(p => string.Equals(p.Handle, request.ProductHandle, StringComparison.Ordinal));
        if (plan == null) throw new SubscriptionTermsChangedException();
        ValidateTerms(plan, request);
        var reference = Reference("subscription", user.Id, plan.Handle);
        var claim = NewClaim("subscription", user.Id, reference, plan.Handle, customer.Id!.Value);
        if (!await TryClaimAsync(claim, ct))
        {
            var existing = await _gateway.FindSubscriptionAsync(reference, ct);
            if (existing != null && MaxioGateway.Matches(existing, reference, customer.Id.Value, plan.Handle))
                return new SubscribeResult(false, false, MaxioGateway.ToDto(existing));
            return new SubscribeResult(true, false, null);
        }

        try
        {
            var created = await _gateway.CreateSubscriptionAsync(reference, plan.Handle, customer.Id.Value, ct);
            if (!MaxioGateway.Matches(created, reference, customer.Id.Value, plan.Handle))
                throw new InvalidOperationException("The provider response did not match the signup.");
            await CompleteAsync(claim, created.Id!.Value);
            return new SubscribeResult(false, true, MaxioGateway.ToDto(created));
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException or InvalidOperationException or DbUpdateException or WriteResendBlockedException)
        {
            // Once a request may have left this process its absence is never evidence to resend it.
            if (ex is ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> validation &&
                validation.Error.TryGetErrorListResponseModel(out var body))
            {
                var categories = new[] { "payment", "credit", "card", "customer", "product", "reference", "gateway", "billing", "required", "invalid", "profile", "currency" }
                    .Where(word => body.Errors.Any(message => message.Contains(word, StringComparison.OrdinalIgnoreCase)));
                _logger.LogWarning("Subscription validation categories: {Categories}.", string.Join(",", categories));
            }
            var found = await ReconcileSubscriptionAsync(claim);
            if (found != null) return new SubscribeResult(false, false, MaxioGateway.ToDto(found));
            // A 422 can also describe an authentication flow after the provider has acted.
            // Retain the claim unless the outcome is positively reconciled.
            _logger.LogWarning("Subscription creation remains pending reconciliation ({Kind}).", ex.GetType().Name);
            return new SubscribeResult(true, false, null);
        }
    }

    private async Task<Customer?> EnsureCustomerAsync(ApplicationUser user, SubscribeRequest request, CancellationToken ct)
    {
        var reference = Reference("customer", user.Id);
        var existing = await _gateway.FindCustomerAsync(reference, ct);
        if (existing != null) return existing;
        var claim = NewClaim("customer", user.Id, reference, null, null);
        if (!await TryClaimAsync(claim, ct)) return await _gateway.FindCustomerAsync(reference, ct);
        try
        {
            var created = await _gateway.CreateCustomerAsync(reference, request.FirstName.Trim(), request.LastName.Trim(), user.Email!, ct);
            await CompleteAsync(claim, created.Id!.Value);
            return created;
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException or InvalidOperationException or DbUpdateException or WriteResendBlockedException)
        {
            var found = await ReconcileCustomerAsync(claim);
            if (found != null) return found;
            if (IsDefiniteRejection(ex)) await ReleaseAsync(claim);
            else _logger.LogWarning("Customer creation remains pending reconciliation ({Kind}).", ex.GetType().Name);
            if (IsDefiniteRejection(ex)) throw new SubscriptionInputException("The billing system rejected the customer information.");
            return null;
        }
    }

    private static void ValidateTerms(PlanDto plan, SubscribeRequest request)
    {
        if (request.ExpectedPriceInCents != plan.PriceInCents || request.ExpectedInterval != plan.Interval ||
            !string.Equals(request.ExpectedIntervalUnit, plan.IntervalUnit, StringComparison.Ordinal))
            throw new SubscriptionTermsChangedException();
    }

    private static bool IsDefiniteRejection(Exception ex) => ex is ApiException api &&
        ex is not ResponseDeserializationException && (int)api.StatusCode == 422;

    private static Claim NewClaim(string kind, string userId, string reference, string? productHandle, int? customerId) => new()
    {
        Id = reference, Kind = kind, UserId = userId, Reference = reference, ProductHandle = productHandle,
        CustomerId = customerId, State = "Pending", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
    };

    private async Task<bool> TryClaimAsync(Claim claim, CancellationToken ct)
    {
        _db.Claims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException sql && (sql.Number == 2601 || sql.Number == 2627))
        {
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
        catch (ArgumentException) when (_db.Database.IsInMemory())
        {
            _db.Entry(claim).State = EntityState.Detached;
            if (await _db.Claims.AsNoTracking().AnyAsync(x => x.Id == claim.Id, ct)) return false;
            throw;
        }
    }

    private async Task CompleteAsync(Claim claim, int providerId)
    {
        claim.ProviderId = providerId;
        claim.State = "Completed";
        claim.UpdatedAt = DateTimeOffset.UtcNow;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await _db.SaveChangesAsync(timeout.Token);
    }

    private async Task ReleaseAsync(Claim claim)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        _db.Claims.Remove(claim);
        await _db.SaveChangesAsync(timeout.Token);
    }

    private async Task<Customer?> ReconcileCustomerAsync(Claim claim)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var customer = await _gateway.FindCustomerAsync(claim.Reference, timeout.Token);
            if (customer?.Id is int id) await CompleteAsync(claim, id);
            return customer;
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException or InvalidOperationException or DbUpdateException or WriteResendBlockedException)
        {
            _logger.LogWarning("Customer reconciliation remains pending ({Kind}).", ex.GetType().Name);
            return null;
        }
    }

    private async Task<Subscription?> ReconcileSubscriptionAsync(Claim claim)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var subscription = await _gateway.FindSubscriptionAsync(claim.Reference, timeout.Token);
            if (subscription != null && claim.CustomerId.HasValue && claim.ProductHandle != null &&
                MaxioGateway.Matches(subscription, claim.Reference, claim.CustomerId.Value, claim.ProductHandle))
            {
                await CompleteAsync(claim, subscription.Id!.Value);
                return subscription;
            }
        }
        catch (Exception ex) when (ex is SdkException or OperationCanceledException or InvalidOperationException or DbUpdateException or WriteResendBlockedException)
        {
            _logger.LogWarning("Subscription reconciliation remains pending ({Kind}).", ex.GetType().Name);
        }
        return null;
    }

    public async Task ReconcilePendingAsync(CancellationToken ct)
    {
        var cutoff = DateTimeOffset.UtcNow.AddSeconds(-10);
        var pending = await _db.Claims.Where(x => x.State == "Pending" && x.CreatedAt < cutoff)
            .OrderBy(x => x.UpdatedAt).ThenBy(x => x.Id).Take(100).ToListAsync(ct);
        foreach (var claim in pending)
        {
            if (ct.IsCancellationRequested) break;
            if (claim.Kind == "customer") await ReconcileCustomerAsync(claim);
            else if (claim.Kind == "subscription") await ReconcileSubscriptionAsync(claim);
            if (claim.State == "Pending")
            {
                // Rotate unresolved claims so a permanently ambiguous row cannot starve later work.
                claim.UpdatedAt = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(ct);
            }
        }
    }
}
