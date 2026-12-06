using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using ModelsSubscription = MaxioAdvancedBilling.Models.Subscription;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>All Maxio-facing billing logic. Maxio is the system of record; the only local state is the claim table.</summary>
public sealed class MaxioBillingService
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);
    private const int MaxProductPages = 25;
    private const int MaxUsagePages = 25;
    private const int MaxInvoicePages = 10;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBillingService> _log;

    public MaxioBillingService(MaxioAdvancedBillingClient client, IReadRepository<CatalogBrand> brands, CatalogContext db,
        UserManager<ApplicationUser> users, ILogger<MaxioBillingService> log)
    {
        _client = client; _brands = brands; _db = db; _users = users; _log = log;
    }

    // ---------------------------------------------------------------- SDK boundary

    private static string Text(string? s) => string.IsNullOrWhiteSpace(s) ? "no detail" : (s.Length > 500 ? s[..500] : s);
    private static string Json(object o) => Text(JsonSerializer.Serialize(o));

    /// <summary>One ladder for every Maxio call: refusal (status known), unknown outcome (no usable answer).</summary>
    private async Task<T> Sdk<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (ApiException<RawError> ex) { throw new MaxioRefusal((int)ex.StatusCode, Text(ex.Error.ReadAsString()), ex); }
        catch (ResponseDeserializationException ex) when ((int)ex.StatusCode is >= 200 and < 300)
        {
            throw new MaxioUnknownOutcome("Maxio answered with a response that could not be read; the outcome is unknown.", ex);
        }
        catch (ResponseDeserializationException ex) { throw new MaxioRefusal((int)ex.StatusCode, "Maxio refused the request (detail unreadable).", ex); }
        catch (SdkTimeoutException ex) { throw new MaxioUnknownOutcome("Maxio did not answer in time; the outcome is unknown.", ex); }
        catch (SdkConnectionException ex) { throw new MaxioUnknownOutcome("Maxio could not be reached; the outcome is unknown.", ex); }
        catch (AuthSchemeException ex) { throw new MaxioRefusal(401, "Billing credentials are not usable.", ex); }
    }

    private async Task<T> Sdk<T, TError>(Func<Task<T>> call, Func<TError, string> describe) where TError : ApiError
    {
        try { return await Sdk(call); }
        catch (ApiException<TError> ex) { throw new MaxioRefusal((int)ex.StatusCode, describe(ex.Error), ex); }
    }

    private static string Errs(ErrorListResponse1 e) => Text(string.Join("; ", e.Errors));

    // Describers for each typed error (one named arm per declared body).
    private static string D(CreateSubscriptionError e) => e.Match(onErrorListResponse1: Errs, otherwise: r => Text(r.ReadAsString()));
    private static string D(UpdateSubscriptionError e) => e.Match(onErrorListResponse1: Errs, otherwise: r => Text(r.ReadAsString()));
    private static string D(PauseSubscriptionError e) => e.Match(onErrorListResponse1: Errs, otherwise: r => Text(r.ReadAsString()));
    private static string D(ResumeSubscriptionError e) => e.Match(onErrorListResponse1: Errs, otherwise: r => Text(r.ReadAsString()));
    private static string D(ReactivateSubscriptionError e) => e.Match(onErrorListResponse1: Errs, otherwise: r => Text(r.ReadAsString()));
    private static string D(MigrateSubscriptionProductError e) => e.Match(onErrorListResponse1: Errs, otherwise: r => Text(r.ReadAsString()));
    private static string D(CreateProductError e) => e.Match(onErrorListResponse1: Errs, otherwise: r => Text(r.ReadAsString()));
    private static string D(CreateProductFamilyError e) => e.Match(onErrorListResponse1: Errs, otherwise: r => Text(r.ReadAsString()));
    private static string D(CreateCustomerError e) => e.Match(onCustomerErrorResponse1: b => Json(b), otherwise: r => Text(r.ReadAsString()));
    private static string D(CreateProductPricePointError e) => e.Match(onProductPricePointErrorResponse1: b => Json(b), otherwise: r => Text(r.ReadAsString()));
    private static string D(CreateProductCurrencyPricesError e) => e.Match(onErrorArrayMapResponse1: b => Json(b), otherwise: r => Text(r.ReadAsString()));
    private static string D(UpdateProductCurrencyPricesError e) => e.Match(onErrorArrayMapResponse1: b => Json(b), otherwise: r => Text(r.ReadAsString()));
    private static string D(FindSubscriptionError e) => e.Match(onNoContent: r => "not found", otherwise: r => Text(r.ReadAsString()));
    private static string D(CancelSubscriptionError e) => e.Match(
        onCancelSubscriptionErrorResponse: b => Json(b), onNoContent: r => "not found", otherwise: r => Text(r.ReadAsString()));

    // ---------------------------------------------------------------- identity & budget

    private static CancellationTokenSource Linked(ref CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        ct = cts.Token;
        return cts;
    }

    private static string RefOf(ClaimsPrincipal user)
    {
        var name = user.FindFirst(ClaimTypes.Name)?.Value;
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(401, "The token carries no user name.");
        return name.Trim().ToLowerInvariant();
    }

    private static string St(ModelsSubscription s) => s.State?.Value ?? "";
    private static bool IsLive(ModelsSubscription s) => St(s) is "active" or "trialing";

    // ---------------------------------------------------------------- plans

    private async Task<(List<Product> Plans, bool Truncated)> OfferedAsync(CancellationToken ct)
    {
        var brandNames = (await _brands.ListAsync(ct)).Select(b => b.Brand.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var plans = new List<Product>();
        bool truncated = false;
        for (int page = 1; page <= MaxProductPages; page++)
        {
            var batch = await Sdk(() => _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = 200 }, cancellationToken: ct));
            foreach (var pr in batch)
            {
                var p = pr.Product;
                if (p.ArchivedAt == null && !string.IsNullOrWhiteSpace(p.Handle) && p.ProductFamily?.Name is { } fam && brandNames.Contains(fam.Trim()))
                    plans.Add(p);
            }
            if (batch.Count < 200) break;
            if (page == MaxProductPages) truncated = true;
        }
        return (plans, truncated);
    }

    private static PlanDto ToPlan(Product p) => new(p.Id ?? 0, p.Handle, p.Name, p.Description, p.PriceInCents, p.Interval, p.IntervalUnit?.Value, p.ProductFamily?.Name);

    public async Task<PlansResponse> ListPlansAsync(CancellationToken ct)
    {
        using var _ = Linked(ref ct);
        var (plans, truncated) = await OfferedAsync(ct);
        return new PlansResponse(plans.Select(ToPlan).ToList(), truncated);
    }

    private async Task<Product> OfferedByHandleAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var (plans, truncated) = await OfferedAsync(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (plan != null) return plan;
        if (truncated) throw new BillingException(502, "The plan list is too long to check the plan against; try again later.");
        throw new BillingException(400, $"'{handle}' is not a plan on offer. Use GET /api/plans for the plans you can subscribe to.");
    }

    // ---------------------------------------------------------------- claims (own store, before the Maxio write)

    private async Task<bool> TryClaimAsync(SubscriptionClaim claim, CancellationToken ct)
    {
        _db.SubscriptionClaims.Add(claim);
        try { await _db.SaveChangesAsync(ct); return true; }
        catch (Exception e) when (e is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;   // the store refused the second claimant
            return false;
        }
    }

    private async Task ReleaseClaimAsync(string owner, string kind, string target, CancellationToken ct)
    {
        var existing = await _db.SubscriptionClaims.FirstOrDefaultAsync(c => c.OwnerKey == owner && c.Kind == kind && c.TargetKey == target, ct);
        if (existing != null) { _db.SubscriptionClaims.Remove(existing); await _db.SaveChangesAsync(ct); }
    }

    private async Task SetClaimMaxioIdAsync(string owner, string kind, string target, int id, CancellationToken ct)
    {
        var existing = await _db.SubscriptionClaims.FirstOrDefaultAsync(c => c.OwnerKey == owner && c.Kind == kind && c.TargetKey == target, ct);
        if (existing != null) { existing.MaxioId = id; await _db.SaveChangesAsync(ct); }
    }

    // ---------------------------------------------------------------- customers

    private async Task<int> EnsureCustomerAsync(string reference, ClaimsPrincipal user, CancellationToken ct)
    {
        var found = await FindCustomerAsync(reference, ct);
        if (found != null) return found.Value;

        var name = user.FindFirst(ClaimTypes.Name)!.Value.Trim();
        var email = name.Contains('@') ? name : (await _users.FindByNameAsync(name))?.Email;
        if (string.IsNullOrWhiteSpace(email)) throw new BillingException(400, "Your account has no e-mail address, which billing needs.");
        var first = email.Split('@')[0];
        try
        {
            var created = await Sdk<CustomerResponse, CreateCustomerError>(() => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest { Customer = new CreateCustomer { FirstName = first, LastName = "Shopper", Email = email, Reference = reference } }
            }, cancellationToken: ct), D);
            return created.Customer.Id ?? throw new MaxioUnknownOutcome("Maxio created a customer without an id.");
        }
        catch (MaxioRefusal r) when (r.MaxioStatus == 422)
        {
            // R1: the customer with this reference already exists (earlier or concurrent request): answer with what the re-read finds.
            var again = await FindCustomerAsync(reference, ct);
            if (again != null) return again.Value;
            throw;
        }
        catch (MaxioUnknownOutcome)
        {
            // Unknown outcome of CreateCustomer: settle by re-reading by the reference we sent.
            var again = await FindCustomerAsync(reference, CancellationToken.None);
            if (again != null) return again.Value;
            throw;
        }
    }

    private async Task<int?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await Sdk(() => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct));
            return r.Customer.Id;
        }
        catch (MaxioRefusal r) when (r.MaxioStatus == 404) { return null; }
    }

    // ---------------------------------------------------------------- subscriptions

    private async Task<ModelsSubscription> ReadAsync(int id, CancellationToken ct)
    {
        try { return (await Sdk(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct))).Subscription; }
        catch (MaxioRefusal r) when (r.MaxioStatus == 404) { throw new BillingException(404, "Subscription not found."); }
    }

    private async Task<ModelsSubscription> OwnedAsync(int id, ClaimsPrincipal user, CancellationToken ct)
    {
        var reference = RefOf(user);
        var sub = await ReadAsync(id, ct);
        if (!string.Equals(sub.Customer?.Reference, reference, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<SubscriptionDto> ToDtoAsync(ModelsSubscription s, CancellationToken ct, string? note = null)
    {
        var (paid, basis) = await PaidAsync(s, ct);
        return new SubscriptionDto(s.Id ?? 0, St(s), s.Product?.Handle, s.Product?.Name, paid, basis, s.BalanceInCents,
            s.NextAssessmentAt, s.CurrentPeriodEndsAt, s.CanceledAt, note);
    }

    private async Task<(bool Paid, string Basis)> PaidAsync(ModelsSubscription s, CancellationToken ct)
    {
        if (St(s) is "past_due" or "unpaid" or "soft_failure") return (false, $"state {St(s)}");
        if (s.BalanceInCents is null) throw new BillingException(502, "Maxio did not report this subscription's balance, so whether you owe money cannot be told.");
        if (s.BalanceInCents > 0) return (false, "balance owed");
        for (int page = 1; page <= MaxInvoicePages; page++)
        {
            var r = await Sdk(() => _client.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = s.Id, Status = InvoiceStatus.Open, Page = page, PerPage = 200
            }, cancellationToken: ct));
            foreach (var inv in r.Invoices)
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var due) && due > 0)
                    return (false, "open invoice");
            if (r.Invoices.Count < 200) return (true, "balance and invoices");
        }
        return (false, "invoices truncated");   // an unexamined open invoice cannot be assumed paid
    }

    public async Task<SubscriptionDto> SubscribeAsync(ClaimsPrincipal user, string? planHandle, CancellationToken ct)
    {
        using var _ = Linked(ref ct);
        var reference = RefOf(user);
        var plan = await OfferedByHandleAsync(planHandle, ct);
        var handle = plan.Handle!;

        var claim = new SubscriptionClaim { OwnerKey = reference, Kind = "sub", TargetKey = handle };
        if (!await TryClaimAsync(claim, ct))
        {
            var existing = await _db.SubscriptionClaims.AsNoTracking().FirstOrDefaultAsync(c => c.OwnerKey == reference && c.Kind == "sub" && c.TargetKey == handle, ct);
            if (existing is { MaxioId: null })
            {
                // An earlier attempt may have reached Maxio: settle it by the reference it sent.
                var found = await FindByReferenceAsync(existing.ClaimId, ct);
                if (found?.Id != null) await SetClaimMaxioIdAsync(reference, "sub", handle, found.Id.Value, ct);
                else if (existing.CreatedAtUtc < DateTime.UtcNow.AddMinutes(-2))
                {
                    await ReleaseClaimAsync(reference, "sub", handle, ct);   // stale claim: nothing reached Maxio
                    return await SubscribeAsync(user, planHandle, ct);
                }
            }
            throw new BillingException(409, "You already hold (or are already creating) a subscription to this plan.");
        }

        try
        {
            var customerId = await EnsureCustomerAsync(reference, user, ct);
            var site = await Sdk(() => _client.Sites.ReadSite(cancellationToken: ct));
            var method = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            ModelsSubscription sub;
            try
            {
                sub = (await Sdk<SubscriptionResponse, CreateSubscriptionError>(() => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = handle, CustomerId = customerId, PaymentCollectionMethod = method, Reference = claim.ClaimId
                        }
                    }
                }, cancellationToken: ct), D)).Subscription;
            }
            catch (MaxioUnknownOutcome)
            {
                // Unknown outcome: re-read by the reference we sent before answering.
                var found = await FindByReferenceAsync(claim.ClaimId, CancellationToken.None);
                if (found == null) throw;   // claim stays: it is settled by the next attempt through FindSubscription
                sub = found;
            }
            await SetClaimMaxioIdAsync(reference, "sub", handle, sub.Id ?? 0, ct);
            _log.LogInformation("Subscribed {Ref} to {Plan}: subscription {Id} state {State}", reference, handle, sub.Id, St(sub));
            return await ToDtoAsync(sub, ct);
        }
        catch (Exception e) when (e is MaxioRefusal or BillingException)
        {
            await ReleaseClaimAsync(reference, "sub", handle, CancellationToken.None);   // Maxio refused: release the claim
            throw;
        }
    }

    private async Task<ModelsSubscription?> FindByReferenceAsync(string reference, CancellationToken ct)
    {
        try { return (await Sdk<SubscriptionResponse, FindSubscriptionError>(() => _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct), D)).Subscription; }
        catch (MaxioRefusal r) when (r.MaxioStatus == 404) { return null; }
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        using var _ = Linked(ref ct);
        return await ToDtoAsync(await OwnedAsync(id, user, ct), ct);
    }

    // Shared shape of the state-convergent writes: send; on a stated 422 re-read (remedy); on unknown outcome re-read.
    private async Task<SubscriptionDto> ConvergeAsync(int id, Func<Task<ModelsSubscription>> write, Func<ModelsSubscription, bool> reached,
        Func<ModelsSubscription, string> conflict, CancellationToken ct)
    {
        try { return await ToDtoAsync(await write(), ct); }
        catch (MaxioRefusal r) when (r.MaxioStatus == 422)
        {
            var now = await ReadAsync(id, ct);            // the remedy: re-read what the subscription is now
            if (reached(now)) return await ToDtoAsync(now, ct, "already in the requested state");
            throw new BillingException(409, $"{conflict(now)} (Maxio: {r.Message})");
        }
        catch (MaxioUnknownOutcome u)
        {
            var now = await ReadAsync(id, CancellationToken.None);
            if (reached(now)) return await ToDtoAsync(now, ct);
            throw new MaxioUnknownOutcome("The request may or may not have been applied; read the subscription to see.", u);
        }
    }

    public async Task<SubscriptionDto> PauseAsync(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        using var _ = Linked(ref ct);
        await OwnedAsync(id, user, ct);
        var token = ct;
        return await ConvergeAsync(id,
            async () => (await Sdk<SubscriptionResponse, PauseSubscriptionError>(() => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: token), D)).Subscription,
            s => St(s) == "on_hold", s => $"This subscription is {St(s)} and cannot be paused now", ct);
    }

    public async Task<SubscriptionDto> ResumeAsync(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        using var _ = Linked(ref ct);
        await OwnedAsync(id, user, ct);
        var token = ct;
        return await ConvergeAsync(id,
            async () => (await Sdk<SubscriptionResponse, ResumeSubscriptionError>(() => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: token), D)).Subscription,
            IsLive, s => St(s) == "canceled" ? "This subscription is canceled; use restart" : $"This subscription is {St(s)}; only a paused one can be resumed", ct);
    }

    public async Task<SubscriptionDto> CancelAsync(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        using var _ = Linked(ref ct);
        var before = await OwnedAsync(id, user, ct);
        var token = ct;
        var dto = await ConvergeAsync(id,
            async () => (await Sdk<SubscriptionResponse, CancelSubscriptionError>(() => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: token), D)).Subscription,
            s => St(s) == "canceled", s => $"This subscription is {St(s)} and cannot be canceled now", ct);
        if (before.Product?.Handle != null) await ReleaseClaimAsync(RefOf(user), "sub", before.Product.Handle, CancellationToken.None);
        return dto;
    }

    public async Task<SubscriptionDto> RestartAsync(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        using var _ = Linked(ref ct);
        var reference = RefOf(user);
        var before = await OwnedAsync(id, user, ct);
        var handle = before.Product?.Handle ?? throw new BillingException(502, "Maxio did not report this subscription's plan.");

        bool created = await TryClaimAsync(new SubscriptionClaim { OwnerKey = reference, Kind = "sub", TargetKey = handle, MaxioId = id }, ct);
        if (!created)
        {
            var existing = await _db.SubscriptionClaims.AsNoTracking().FirstOrDefaultAsync(c => c.OwnerKey == reference && c.Kind == "sub" && c.TargetKey == handle, ct);
            if (existing?.MaxioId != id)
                throw new BillingException(409, "You already hold another subscription to this plan.");
        }
        var token = ct;
        try
        {
            return await ConvergeAsync(id,
                async () => (await Sdk<SubscriptionResponse, ReactivateSubscriptionError>(() => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
                    { SubscriptionId = id, Body = new ReactivateSubscriptionRequest() }, cancellationToken: token), D)).Subscription,
                IsLive, s => St(s) == "on_hold" ? "This subscription is paused; use resume" : $"This subscription is {St(s)} and cannot be restarted", ct);
        }
        catch (Exception e) when (e is MaxioRefusal or BillingException)
        {
            if (created) await ReleaseClaimAsync(reference, "sub", handle, CancellationToken.None);
            throw;
        }
    }

    public async Task<SubscriptionDto> SwitchAsync(ClaimsPrincipal user, int id, string? planHandle, CancellationToken ct)
    {
        using var _ = Linked(ref ct);
        var reference = RefOf(user);
        var before = await OwnedAsync(id, user, ct);
        var plan = await OfferedByHandleAsync(planHandle, ct);
        var newHandle = plan.Handle!;
        var oldHandle = before.Product?.Handle;
        if (string.Equals(oldHandle, newHandle, StringComparison.Ordinal))
            throw new BillingException(409, "The subscription is already on that plan.");

        bool created = await TryClaimAsync(new SubscriptionClaim { OwnerKey = reference, Kind = "sub", TargetKey = newHandle, MaxioId = id }, ct);
        if (!created) throw new BillingException(409, "You already hold a subscription to that plan.");

        try
        {
            bool onNew(ModelsSubscription s) => string.Equals(s.Product?.Handle, newHandle, StringComparison.Ordinal);
            ModelsSubscription result;
            try
            {
                result = IsLive(before) ? await MigrateAsync(id, newHandle, true, ct) : await UpdateProductAsync(id, newHandle, ct);
            }
            catch (MaxioRefusal r) when (r.MaxioStatus == 422)
            {
                var now = await ReadAsync(id, ct);                      // R6/R7: re-read what the subscription is now
                if (onNew(now)) result = now;                           // R7: lost a race, it is already on the plan
                else if (IsLive(now) && IsLive(before))
                    result = await MigrateAsync(id, newHandle, false, ct);   // R6: prorated migration refused; once more without preserving the period
                else if (!IsLive(now) && IsLive(before))
                    result = await UpdateProductAsync(id, newHandle, ct);
                else throw new BillingException(422, $"Maxio refused the switch: {r.Message}");
            }
            catch (MaxioUnknownOutcome u)
            {
                var now = await ReadAsync(id, CancellationToken.None);
                if (!onNew(now)) throw new MaxioUnknownOutcome("The switch may or may not have been applied; read the subscription to see.", u);
                result = now;
            }
            if (oldHandle != null) await ReleaseClaimAsync(reference, "sub", oldHandle, CancellationToken.None);
            return await ToDtoAsync(result, ct, IsLive(result) ? null : $"Switched while {St(result)}; the subscription keeps that state until restarted.");
        }
        catch (Exception e) when (e is MaxioRefusal or BillingException)
        {
            await ReleaseClaimAsync(reference, "sub", newHandle, CancellationToken.None);
            throw;
        }
    }

    private async Task<ModelsSubscription> MigrateAsync(int id, string handle, bool preservePeriod, CancellationToken ct) =>
        (await Sdk<SubscriptionResponse, MigrateSubscriptionProductError>(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
        {
            SubscriptionId = id,
            Body = new SubscriptionProductMigrationRequest
            {
                Migration = new SubscriptionProductMigration { ProductHandle = handle, PreservePeriod = preservePeriod ? true : null }
            }
        }, cancellationToken: ct), D)).Subscription;

    private async Task<ModelsSubscription> UpdateProductAsync(int id, string handle, CancellationToken ct) =>
        (await Sdk<SubscriptionResponse, UpdateSubscriptionError>(() => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new UpdateSubscriptionRequest { Subscription = new MaxioAdvancedBilling.Models.UpdateSubscription { ProductHandle = handle } }
        }, cancellationToken: ct), D)).Subscription;

    // ---------------------------------------------------------------- usage for a day

    public async Task<UsageForDayResponse> UsageAsync(ClaimsPrincipal user, int id, string? date, CancellationToken ct)
    {
        using var _ = Linked(ref ct);
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required, as YYYY-MM-DD.");
        await OwnedAsync(id, user, ct);

        var token = ct;
        var comps = await Sdk(() => _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: token));
        var metered = comps.Select(c => c.Component).Where(c => c.Kind == ComponentKind.MeteredComponent && c.ComponentId != null).ToList();
        var result = new List<UsageComponentDto>();
        bool anyTruncated = false;
        foreach (var comp in metered)
        {
            var entries = new List<UsageEntryDto>();
            bool truncated = false;
            decimal total = 0;
            for (int page = 1; page <= MaxUsagePages; page++)
            {
                var pg = page;
                var batch = await Sdk(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(comp.ComponentId!.Value),
                    SinceDate = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                    UntilDate = new DateTimeOffset(day.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                    Page = pg, PerPage = 200
                }, cancellationToken: token));
                foreach (var ur in batch)
                {
                    var u = ur.Usage;
                    // until_date is midnight of its date: keep only usage stamped on the requested (site-local) day.
                    if (u.CreatedAt is { } at && DateOnly.FromDateTime(at.DateTime) != day) continue;
                    var q = QuantityText(u.Quantity);
                    if (decimal.TryParse(q, NumberStyles.Any, CultureInfo.InvariantCulture, out var qd)) total += qd;
                    entries.Add(new UsageEntryDto(u.Id, u.CreatedAt, q, u.Memo));
                }
                if (batch.Count < 200) break;
                if (page == MaxUsagePages) truncated = true;
            }
            anyTruncated |= truncated;
            result.Add(new UsageComponentDto(comp.ComponentId!.Value, comp.ComponentHandle, comp.Name, comp.UnitName, total, entries, truncated));
        }
        return new UsageForDayResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, anyTruncated);
    }

    private static string QuantityText(Quantity1? q)
    {
        if (q == null) return "0";
        if (q.TryGetString(out var s)) return s;
        if (q.TryGetInt(out var i)) return i.ToString(CultureInfo.InvariantCulture);
        return "0";
    }

    // ---------------------------------------------------------------- staff: plans

    public async Task<PlanDto> CreatePlanAsync(CreatePlanBody body, CancellationToken ct)
    {
        using var _ = Linked(ref ct);
        if (string.IsNullOrWhiteSpace(body.Name)) throw new BillingException(400, "name is required.");
        if (body.Price is null || body.Price < 0 || decimal.Round(body.Price.Value, 2) != body.Price)
            throw new BillingException(400, "price is required: a monthly amount of zero or more with at most 2 decimals.");

        var all = await _brands.ListAsync(ct);
        CatalogBrand? brand = body.CatalogBrandId is { } bid
            ? all.FirstOrDefault(b => b.Id == bid)
            : all.FirstOrDefault(b => string.Equals(b.Brand.Trim(), body.Brand?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brand == null)
            throw new BillingException(400, $"brand must be one of the catalog brands: {string.Join(", ", all.Select(b => b.Brand))}.");

        var name = body.Name.Trim();
        var claim = new SubscriptionClaim { OwnerKey = brand.Id.ToString(CultureInfo.InvariantCulture), Kind = "plan", TargetKey = name.ToLowerInvariant() };
        if (!await TryClaimAsync(claim, ct))
            throw new DuplicateException($"A plan named '{name}' already exists for brand {brand.Brand}.");

        var handle = Slug(name) + "-" + claim.ClaimId[..8];
        try
        {
            var familyId = await EnsureFamilyAsync(brand.Brand.Trim(), ct);
            Product product;
            try { product = await CreateProductAsync(familyId, name, body, handle, ct); }
            catch (MaxioRefusal r) when (r.MaxioStatus == 404)
            {
                familyId = await EnsureFamilyAsync(brand.Brand.Trim(), ct);   // R8: the family is missing: create/re-read it, then once more
                product = await CreateProductAsync(familyId, name, body, handle, ct);
            }
            catch (MaxioUnknownOutcome u)
            {
                try { product = (await Sdk(() => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: CancellationToken.None))).Product; }
                catch (MaxioRefusal) { throw new MaxioUnknownOutcome("The plan may or may not have been created; list plans to see.", u); }
            }
            await SetClaimMaxioIdAsync(claim.OwnerKey, "plan", claim.TargetKey, product.Id ?? 0, ct);
            _log.LogInformation("Created plan {Handle} ({Id}) in brand {Brand}", product.Handle, product.Id, brand.Brand);
            return ToPlan(product);
        }
        catch (Exception e) when (e is MaxioRefusal or BillingException)
        {
            await ReleaseClaimAsync(claim.OwnerKey, "plan", claim.TargetKey, CancellationToken.None);
            throw;
        }
    }

    private async Task<Product> CreateProductAsync(int familyId, string name, CreatePlanBody body, string handle, CancellationToken ct) =>
        (await Sdk<ProductResponse, CreateProductError>(() => _client.Products.CreateProduct(new CreateProductRequest
        {
            ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
            Body = new CreateOrUpdateProductRequest
            {
                Product = new CreateOrUpdateProduct
                {
                    Name = name, Description = string.IsNullOrWhiteSpace(body.Description) ? name : body.Description!,
                    PriceInCents = (long)decimal.Round(body.Price!.Value * 100m), Interval = 1, IntervalUnit = IntervalUnit.Month, Handle = handle
                }
            }
        }, cancellationToken: ct), D)).Product;

    private async Task<int> EnsureFamilyAsync(string brandName, CancellationToken ct)
    {
        async Task<int?> Find()
        {
            var fams = await Sdk(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
            return fams.Select(f => f.ProductFamily).FirstOrDefault(f => f?.ArchivedAt == null && string.Equals(f?.Name?.Trim(), brandName, StringComparison.OrdinalIgnoreCase))?.Id;
        }
        var found = await Find();
        if (found != null) return found.Value;
        try
        {
            var created = await Sdk<ProductFamilyResponse, CreateProductFamilyError>(() => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brandName } }
            }, cancellationToken: ct), D);
            return created.ProductFamily?.Id ?? throw new MaxioUnknownOutcome("Maxio created a product family without an id.");
        }
        catch (Exception e) when (e is MaxioRefusal { MaxioStatus: 422 } or MaxioUnknownOutcome)
        {
            // R9 / unknown outcome: the family may exist now (made by another request): re-read by name.
            var again = await Find();
            if (again != null) return again.Value;
            throw;
        }
    }

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.ToLowerInvariant()) sb.Append(char.IsAsciiLetterOrDigit(ch) ? ch : '-');
        var s = string.Join('-', sb.ToString().Split('-', StringSplitOptions.RemoveEmptyEntries));
        return s.Length == 0 ? "plan" : (s.Length > 40 ? s[..40] : s);
    }

    // ---------------------------------------------------------------- staff: currency prices

    public async Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, CurrencyPriceBody body, CancellationToken ct)
    {
        using var _ = Linked(ref ct);
        if (string.IsNullOrWhiteSpace(body.Currency)) throw new BillingException(400, "currency is required.");
        if (body.Price is null || body.Price < 0 || decimal.Round(body.Price.Value, 2) != body.Price)
            throw new BillingException(400, "price is required: an amount of zero or more with at most 2 decimals.");
        var currency = body.Currency.Trim().ToUpperInvariant();

        var (plans, truncated) = await OfferedAsync(ct);
        var plan = plans.FirstOrDefault(p => p.Id == planId);
        if (plan == null)
            throw truncated ? new BillingException(502, "The plan list is too long to check the plan against; try again later.")
                            : new BillingException(404, "No plan on offer has that id.");

        var token = ct;
        var site = await Sdk(() => _client.Sites.ReadSite(cancellationToken: token));
        if (currency.Length != 3 || !currency.All(char.IsAsciiLetterUpper))
            throw new BillingException(400, "currency must be a 3-letter ISO code such as EUR.");
        if (string.Equals(site.Site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(400, $"{currency} is the site's own currency: it is the plan's price, not an additional currency price.");

        int ppId = plan.DefaultProductPricePointId ?? throw new BillingException(502, "The plan has no default price point.");
        var pp = await ReadPricePointAsync(planId, ppId, ct);
        if (pp.UseSiteExchangeRate == true)
        {
            // Currency prices of a price point that follows the exchange rate are computed, so a fixed one would not hold.
            var fixedPp = (await Sdk<ProductPricePointResponse, CreateProductPricePointError>(() => _client.ProductPricePoints.CreateProductPricePoint(new CreateProductPricePointOperationRequest
            {
                ProductId = ProductIdModel.Int(planId),
                Body = new CreateProductPricePointRequest
                {
                    PricePoint = new CreateProductPricePoint
                    {
                        Name = "Fixed currency prices", PriceInCents = pp.PriceInCents ?? plan.PriceInCents ?? 0,
                        Interval = pp.Interval ?? 1, IntervalUnit = pp.IntervalUnit ?? IntervalUnit.Month, UseSiteExchangeRate = false
                    }
                }
            }, cancellationToken: token), D)).PricePoint;
            ppId = fixedPp.Id ?? throw new MaxioUnknownOutcome("Maxio created a price point without an id.");
            var newDefault = ppId;
            await Sdk(() => _client.ProductPricePoints.PromoteProductPricePointToDefault(new PromoteProductPricePointToDefaultRequest { ProductId = planId, PricePointId = newDefault }, cancellationToken: token));
            pp = await ReadPricePointAsync(planId, ppId, ct);
        }

        double price = (double)body.Price.Value;
        var pricePointId = ppId;
        CurrencyPrice? Existing(ProductPricePoint p) => p.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
        async Task UpdateAsync(int curId) =>
            await Sdk<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(() => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
            {
                ProductPricePointId = pricePointId,
                Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = curId, Price = price }] }
            }, cancellationToken: token), D);
        async Task CreateAsync() =>
            await Sdk<CurrencyPricesResponse, CreateProductCurrencyPricesError>(() => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
            {
                ProductPricePointId = pricePointId,
                Body = new CreateProductCurrencyPricesRequest
                {
                    CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = (int)Math.Round(price), Role = CurrencyPriceRole.Baseline }]
                }
            }, cancellationToken: token), D);

        try
        {
            var ex = Existing(pp);
            if (ex?.Id is { } existingId)
            {
                try { await UpdateAsync(existingId); }
                catch (MaxioRefusal r) when (r.MaxioStatus == 422)
                {
                    await CreateAsync();   // R10: no currency price to update: create it
                }
            }
            else
            {
                try { await CreateAsync(); }
                catch (MaxioRefusal r) when (r.MaxioStatus == 422)
                {
                    // R11: the currency may be defined already (concurrent request): re-read, then update once.
                    var again = Existing(await ReadPricePointAsync(planId, ppId, ct));
                    if (again?.Id is { } aid) await UpdateAsync(aid); else throw;
                }
            }
            // The create call takes whole units: read back and correct with the exact price.
            var back = Existing(await ReadPricePointAsync(planId, ppId, ct));
            if (back?.Id is { } bid && back.Price != price) await UpdateAsync(bid);
            back = Existing(await ReadPricePointAsync(planId, ppId, ct));
            if (back?.Price != price) throw new MaxioUnknownOutcome("The currency price could not be confirmed at Maxio.");
            return new CurrencyPriceDto(planId, ppId, currency, back.Price!.Value);
        }
        catch (MaxioUnknownOutcome u)
        {
            var back = Existing(await ReadPricePointAsync(planId, ppId, CancellationToken.None));
            if (back?.Price == price) return new CurrencyPriceDto(planId, ppId, currency, price);
            throw new MaxioUnknownOutcome("The currency price may or may not have been set; read the plan's price point to see.", u);
        }
    }

    private async Task<ProductPricePoint> ReadPricePointAsync(int planId, int ppId, CancellationToken ct) =>
        (await Sdk(() => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
        {
            ProductId = ProductIdModel.Int(planId), PricePointId = PricePointIdModel.Int(ppId), CurrencyPrices = true
        }, cancellationToken: ct))).PricePoint;

    // ---------------------------------------------------------------- staff: next billing date

    public async Task<NextBillingDateDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct)
    {
        using var _ = Linked(ref ct);
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required, as a real calendar date YYYY-MM-DD.");
        if (day <= DateOnly.FromDateTime(DateTime.UtcNow))
            throw new BillingException(400, "date must be in the future.");
        var sub = await ReadAsync(id, ct);
        if (St(sub) is not ("active" or "trialing" or "past_due"))
            throw new BillingException(409, $"This subscription is {St(sub)}; it is not billed, so a next billing date cannot be set.");

        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
        var token = ct;
        async Task WriteAsync() =>
            await Sdk<SubscriptionResponse, UpdateSubscriptionError>(() => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new MaxioAdvancedBilling.Models.UpdateSubscription { NextBillingAt = at } }
            }, cancellationToken: token), D);
        bool Matches(ModelsSubscription s) =>
            (s.NextAssessmentAt is { } a && DateOnly.FromDateTime(a.UtcDateTime) == day) || (s.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.UtcDateTime) == day);
        try { await WriteAsync(); }
        catch (MaxioUnknownOutcome u)
        {
            if (!Matches(await ReadAsync(id, CancellationToken.None))) throw new MaxioUnknownOutcome("The date may or may not have been applied; read the subscription to see.", u);
        }
        var after = await ReadAsync(id, ct);
        return new NextBillingDateDto(id, St(after), day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), after.NextAssessmentAt, after.CurrentPeriodEndsAt);
    }
}
