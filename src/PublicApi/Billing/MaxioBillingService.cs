using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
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
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing on top of Maxio (the billing system of record). Every failure the app cannot recover from
/// is a <see cref="BillingException"/> carrying a status and a reason; the exception middleware writes it.
/// </summary>
public class MaxioBillingService
{
    private const int PageSize = 200;
    private const int MaxPages = 50;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly IRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBillingService> _log;

    public MaxioBillingService(MaxioAdvancedBillingClient client, CatalogContext db, IRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, ILogger<MaxioBillingService> log)
    {
        _client = client;
        _db = db;
        _brands = brands;
        _users = users;
        _log = log;
    }

    // ------------------------------------------------------------------ error translation

    private sealed class TransportException : BillingException
    {
        public TransportException(int status, string message, Exception inner) : base(status, message, inner) { }
    }

    private static bool IsNotFound(BillingException ex) => ex.StatusCode == 404 && ex is not TransportException;

    private static string? Trunc(string? s) => s is { Length: > 300 } ? s[..300] : s;

    private static string? Msg(bool ok, ErrorListResponse1? list, ApiError e) =>
        ok ? string.Join("; ", list!.Errors)
           : e.TryGetRawError(out var raw) ? Trunc(raw.ReadAsString()) : null;

    private static string? Body(object? body) => body is null ? null : Trunc(System.Text.Json.JsonSerializer.Serialize(body));

    private static string? RawMsg(ApiError e) => e.TryGetRawError(out var raw) ? Trunc(raw.ReadAsString()) : null;

    private async Task<T> Call<T>(Func<CancellationToken, Task<T>> op, CancellationToken ct) =>
        await Call<T, RawError>(op, r => Trunc(r.ReadAsString()), ct);

    private async Task<T> Call<T, TError>(Func<CancellationToken, Task<T>> op, Func<TError, string?> describe, CancellationToken ct)
    {
        try
        {
            return await op(ct);
        }
        catch (ApiException<TError> ex)
        {
            string? detail = null;
            try { detail = describe(ex.Error); } catch (Exception) { /* detail is best effort */ }
            throw Translate((int)ex.StatusCode, detail, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _log.LogError(ex, "Maxio answered with a body that could not be read");
            if ((int)ex.StatusCode is >= 200 and < 300)
                throw new TransportException(502, "Maxio answered, but the answer could not be read; the outcome is unknown.", ex);
            throw Translate((int)ex.StatusCode, null, ex);
        }
        catch (ApiException ex)
        {
            throw Translate((int)ex.StatusCode, null, ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw new TransportException(504, "Maxio did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new TransportException(502, "Maxio could not be reached.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "Maxio credentials are missing or were refused");
            throw new BillingException(502, "Billing provider is unavailable.", ex);
        }
    }

    private BillingException Translate(int status, string? detail, Exception inner)
    {
        _log.LogWarning("Maxio answered HTTP {Status}: {Detail}", status, detail);
        var reason = string.IsNullOrWhiteSpace(detail) ? $"Maxio refused the request (HTTP {status})." : $"Maxio refused the request: {detail}";
        return status switch
        {
            404 => new BillingException(404, "Not found at the billing provider.", inner),
            401 or 403 => new BillingException(502, "Billing provider is unavailable.", inner),
            429 => new BillingException(503, "Billing provider is busy; try again shortly.", inner),
            422 => new BillingException(422, reason, inner),
            >= 400 and < 500 => new BillingException(400, reason, inner),
            _ => new BillingException(502, "Billing provider failed to process the request.", inner),
        };
    }

    private static CancellationTokenSource Timebox(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return cts;
    }

    // ------------------------------------------------------------------ claims (duplicate prevention)

    private static string Hash(string s, int chars) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant()[..chars];

    /// <summary>
    /// claim -> SDK call -> record the result on the claim. The string primary key refuses the second identical request;
    /// that caller waits for the first one and gets the first one's result.
    /// <paramref name="settle"/> re-reads provider state when the connection failed after the write may have landed:
    /// it returns the result id when the write landed and null when it demonstrably did not.
    /// </summary>
    private async Task<int> Claimed(string key, Func<CancellationToken, Task<int>> action,
        Func<CancellationToken, Task<int?>> settle, CancellationToken ct)
    {
        while (true)
        {
            var claim = new MaxioClaim { Key = key };
            bool won;
            try
            {
                _db.MaxioClaims.Add(claim);
                await _db.SaveChangesAsync(ct);
                won = true;
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
            {
                _db.Entry(claim).State = EntityState.Detached;
                won = false;
            }

            if (!won)
            {
                var settled = await AwaitClaim(key, ct);
                if (settled is not null) return settled.Value;
                continue; // the first caller was refused and released its claim: take it
            }

            try
            {
                var id = await action(ct);
                claim.State = MaxioClaim.Settled;
                claim.ResultId = id;
                await _db.SaveChangesAsync(CancellationToken.None);
                return id;
            }
            catch (TransportException) // the write may have landed: settle it from what Maxio holds
            {
                int? landed;
                try { landed = await settle(ct); }
                catch (Exception)
                {
                    // Still unknown: keep the claim so a repeat waits instead of writing twice.
                    throw new BillingException(409, "The change may already be applied and is still in progress; check shortly.");
                }
                if (landed is null)
                {
                    await Release(claim);
                    throw new BillingException(502, "The billing provider could not be reached; nothing was changed. Try again.");
                }
                claim.State = MaxioClaim.Settled;
                claim.ResultId = landed;
                await _db.SaveChangesAsync(CancellationToken.None);
                return landed.Value;
            }
            catch
            {
                await Release(claim);
                throw;
            }
        }
    }

    private async Task Release(MaxioClaim claim)
    {
        _db.MaxioClaims.Remove(claim);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>Waits for another caller's claim: returns its result, or null when it was released.</summary>
    private async Task<int?> AwaitClaim(string key, CancellationToken ct)
    {
        while (true)
        {
            var row = await _db.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, CancellationToken.None);
            if (row is null) return null;
            if (row.State == MaxioClaim.Settled && row.ResultId is not null) return row.ResultId;
            try { await Task.Delay(200, ct); }
            catch (OperationCanceledException)
            {
                throw new BillingException(409, "An identical request is still in progress; try again shortly.");
            }
        }
    }

    // ------------------------------------------------------------------ plans

    private async Task<List<Product>> ListPlans(CancellationToken ct)
    {
        var result = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var p = page;
            var batch = await Call(t => _client.Products.ListProducts(new ListProductsRequest { Page = p, PerPage = PageSize }, cancellationToken: t), ct);
            result.AddRange(batch.Select(b => b.Product).Where(x => x is { ArchivedAt: null })!);
            if (batch.Count < PageSize) return result;
        }
        throw new BillingException(502, "The plan list is incomplete at the billing provider; try again later.");
    }

    private async Task<PlanDto> ToPlanDto(Product p, CancellationToken ct)
    {
        int? brandId = null; string? brandName = null;
        if (p.ProductFamily?.Id is int familyId)
        {
            var map = await _db.BrandProductFamilies.AsNoTracking().FirstOrDefaultAsync(b => b.MaxioProductFamilyId == familyId, ct);
            if (map is not null)
            {
                brandId = map.CatalogBrandId;
                brandName = (await _brands.GetByIdAsync(map.CatalogBrandId, ct))?.Brand;
            }
        }
        return new PlanDto
        {
            Id = p.Id ?? 0, Handle = p.Handle ?? "", Name = p.Name ?? "", Description = p.Description,
            PriceInCents = p.PriceInCents ?? 0, Interval = p.Interval, IntervalUnit = p.IntervalUnit?.ToString(),
            BrandId = brandId, Brand = brandName,
        };
    }

    public async Task<List<PlanDto>> GetPlans(CancellationToken requestCt)
    {
        using var cts = Timebox(requestCt);
        var plans = await ListPlans(cts.Token);
        var list = new List<PlanDto>();
        foreach (var p in plans) list.Add(await ToPlanDto(p, cts.Token));
        return list;
    }

    private async Task<Product> RequireListedPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "A plan handle is required.");
        var plan = (await ListPlans(ct)).FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        return plan ?? throw new BillingException(404, $"'{handle}' is not a plan you can subscribe to.");
    }

    // ------------------------------------------------------------------ customer link

    private static string UserKey(string userName) => userName.Trim().ToUpperInvariant();
    private static string CustomerReference(string userName) => "eshop-" + Hash(UserKey(userName), 32);

    private async Task<int> EnsureCustomer(string userName, CancellationToken ct)
    {
        var key = UserKey(userName);
        var link = await _db.MaxioCustomerLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserName == key, ct);
        if (link is not null) return link.MaxioCustomerId;

        var reference = CustomerReference(userName);
        var id = await Claimed($"customer:{key}", async t =>
        {
            var found = await FindCustomer(reference, t);
            if (found is not null) return found.Value;

            var user = await _users.FindByNameAsync(userName);
            var email = !string.IsNullOrWhiteSpace(user?.Email) ? user!.Email!
                : userName.Contains('@') ? userName : $"{userName}@eshop.invalid";
            var first = userName.Split('@')[0];
            try
            {
                var created = await Call<CustomerResponse, CreateCustomerError>(c => _client.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer { FirstName = first, LastName = "Shopper", Email = email, Reference = reference }
                        }
                    }, cancellationToken: c), e => e.TryGetCustomerErrorResponse1(out var b) ? Body(b.Errors) : RawMsg(e), t);
                return created.Customer.Id ?? throw new BillingException(502, "Billing provider returned a customer without an id.");
            }
            catch (BillingException ex) when (ex.StatusCode is 422 or 400 && ex is not TransportException)
            {
                // The create lost a race (or the reference exists): what the caller wanted exists. Re-read by reference.
                var winner = await FindCustomer(reference, t);
                if (winner is null) throw;
                return winner.Value;
            }
        }, t => FindCustomer(reference, t), ct);

        if (!await _db.MaxioCustomerLinks.AnyAsync(l => l.UserName == key, ct))
        {
            try
            {
                _db.MaxioCustomerLinks.Add(new MaxioCustomerLink { UserName = key, Reference = reference, MaxioCustomerId = id });
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException) { /* another request linked it first */ }
        }
        return id;
    }

    private async Task<int?> FindCustomer(string reference, CancellationToken ct)
    {
        try
        {
            var r = await Call(t => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: t), ct);
            return r.Customer.Id;
        }
        catch (BillingException ex) when (IsNotFound(ex))
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ subscriptions

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        Id = s.Id ?? 0,
        State = s.State?.ToString(),
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        CancelAtEndOfPeriod = s.CancelAtEndOfPeriod ?? false,
        NextBillingAt = s.NextAssessmentAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
    };

    private async Task<Subscription> ReadSub(int id, CancellationToken ct) =>
        (await Call(t => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), ct)).Subscription;

    /// <summary>The caller's own subscription; anything else (not theirs, unknown) is a 404 so ids cannot be probed.</summary>
    private async Task<Subscription> Owned(string userName, int id, CancellationToken ct)
    {
        var key = UserKey(userName);
        var link = await _db.MaxioCustomerLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserName == key, ct);
        if (link is null) throw new BillingException(404, "Subscription not found.");
        Subscription sub;
        try { sub = await ReadSub(id, ct); }
        catch (BillingException ex) when (IsNotFound(ex)) { throw new BillingException(404, "Subscription not found."); }
        if (sub.Customer?.Id != link.MaxioCustomerId) throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private static bool Is(Subscription s, params SubscriptionState[] states) => s.State is not null && states.Any(x => x.Equals(s.State));

    public async Task<SubscriptionDto> Subscribe(string userName, string? planHandle, CancellationToken requestCt)
    {
        using var cts = Timebox(requestCt);
        var ct = cts.Token;
        var plan = await RequireListedPlan(planHandle, ct);
        var customerId = await EnsureCustomer(userName, ct);

        // A shopper may hold several plans; the same user asking for the same plan again is the same request
        // while that subscription is still on the plan and has not ended.
        var scope = $"subscribe:{UserKey(userName)}:{plan.Handle}:";
        var prior = await _db.MaxioClaims.AsNoTracking().Where(c => c.Key.StartsWith(scope) && c.State == MaxioClaim.Settled).ToListAsync(ct);
        var generation = 0;
        if (prior.Count > 0)
        {
            var latest = prior.OrderBy(c => int.Parse(c.Key[scope.Length..], CultureInfo.InvariantCulture)).Last();
            generation = int.Parse(latest.Key[scope.Length..], CultureInfo.InvariantCulture);
            var existing = await ReadSub(latest.ResultId!.Value, ct);
            if (Is(existing, SubscriptionState.Canceled, SubscriptionState.Expired) || existing.Product?.Handle != plan.Handle)
                generation++;
        }

        var key = scope + generation.ToString(CultureInfo.InvariantCulture);
        var reference = "eshop-sub-" + Hash(key, 24);
        var handle = plan.Handle!;

        var id = await Claimed(key, async t =>
        {
            // No card details are collected, so the subscription is billed by remittance, never "automatic".
            var created = await Call<SubscriptionResponse, CreateSubscriptionError>(c => _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = handle, CustomerId = customerId,
                            PaymentCollectionMethod = CollectionMethod.Remittance, Reference = reference
                        }
                    }
                }, cancellationToken: c), e => Msg(e.TryGetErrorListResponse1(out var l), l, e), t);
            return created.Subscription.Id ?? throw new BillingException(502, "Billing provider returned a subscription without an id.");
        }, async t =>
        {
            try { return (await Call(c => _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: c), t)).Subscription.Id; }
            catch (BillingException ex) when (IsNotFound(ex)) { return null; }
        }, ct);
        return ToDto(await ReadSub(id, ct));
    }

    public async Task<SubscriptionDto> GetSubscription(string userName, int id, CancellationToken requestCt)
    {
        using var cts = Timebox(requestCt);
        var ct = cts.Token;
        var sub = await Owned(userName, id, ct);
        var dto = ToDto(sub);
        dto.Paid = await IsPaid(sub, ct);
        return dto;
    }

    private async Task<bool> IsPaid(Subscription sub, CancellationToken ct)
    {
        // The shopper owes nothing only when the balance is zero AND no open invoice of the subscription has an amount due.
        if (sub.BalanceInCents is null) throw new BillingException(502, "The billing provider did not report the subscription balance.");
        if (sub.BalanceInCents.Value != 0) return false;
        for (var page = 1; page <= MaxPages; page++)
        {
            var p = page;
            var r = await Call(t => _client.Invoices.ListInvoices(new ListInvoicesRequest
            { SubscriptionId = sub.Id, Status = InvoiceStatus.Open, Page = p, PerPage = PageSize }, cancellationToken: t), ct);
            foreach (var inv in r.Invoices)
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var due) && due > 0) return false;
            if (r.Invoices.Count < PageSize) return true;
        }
        throw new BillingException(502, "The invoice list is incomplete at the billing provider; try again later.");
    }

    private static string StateKey(string op, Subscription s) =>
        $"{op}:{s.Id}:{s.State}:{(s.UpdatedAt ?? DateTimeOffset.MinValue).UtcTicks}";

    public async Task<SubscriptionDto> Pause(string userName, int id, CancellationToken requestCt)
    {
        using var cts = Timebox(requestCt); var ct = cts.Token;
        var sub = await Owned(userName, id, ct);
        if (Is(sub, SubscriptionState.OnHold)) return ToDto(sub);
        if (!Is(sub, SubscriptionState.Active, SubscriptionState.Trialing))
            throw new BillingException(409, $"A subscription that is {sub.State} cannot be paused.");
        await Claimed(StateKey("pause", sub), async t =>
        {
            await Call<SubscriptionResponse, PauseSubscriptionError>(c => _client.SubscriptionStatus.PauseSubscription(
                new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
                e => Msg(e.TryGetErrorListResponse1(out var l), l, e), t);
            return id;
        }, async t => Is(await ReadSub(id, t), SubscriptionState.OnHold) ? id : null, ct);
        return ToDto(await ReadSub(id, ct));
    }

    public async Task<SubscriptionDto> Resume(string userName, int id, CancellationToken requestCt)
    {
        using var cts = Timebox(requestCt); var ct = cts.Token;
        var sub = await Owned(userName, id, ct);
        if (Is(sub, SubscriptionState.Active, SubscriptionState.Trialing)) return ToDto(sub);
        if (!Is(sub, SubscriptionState.OnHold))
            throw new BillingException(409, $"A subscription that is {sub.State} cannot be resumed" + (Is(sub, SubscriptionState.Canceled) ? "; restart it instead." : "."));
        await Claimed(StateKey("resume", sub), async t =>
        {
            await Call<SubscriptionResponse, ResumeSubscriptionError>(c => _client.SubscriptionStatus.ResumeSubscription(
                new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
                e => Msg(e.TryGetErrorListResponse1(out var l), l, e), t);
            return id;
        }, async t => Is(await ReadSub(id, t), SubscriptionState.Active, SubscriptionState.Trialing) ? id : null, ct);
        return ToDto(await ReadSub(id, ct));
    }

    public async Task<SubscriptionDto> Cancel(string userName, int id, CancellationToken requestCt)
    {
        using var cts = Timebox(requestCt); var ct = cts.Token;
        var sub = await Owned(userName, id, ct);
        if (Is(sub, SubscriptionState.Canceled)) return ToDto(sub);
        if (Is(sub, SubscriptionState.Expired))
            throw new BillingException(409, "This subscription has already ended.");
        await Claimed(StateKey("cancel", sub), async t =>
        {
            await Call<SubscriptionResponse, CancelSubscriptionError>(c => _client.SubscriptionStatus.CancelSubscription(
                new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: c),
                e => e.TryGetCancelSubscriptionErrorResponse(out var b) ? Body(b) : RawMsg(e), t);
            return id;
        }, async t => Is(await ReadSub(id, t), SubscriptionState.Canceled) ? id : null, ct);
        return ToDto(await ReadSub(id, ct));
    }

    public async Task<SubscriptionDto> Restart(string userName, int id, CancellationToken requestCt)
    {
        using var cts = Timebox(requestCt); var ct = cts.Token;
        var sub = await Owned(userName, id, ct);
        var running = Is(sub, SubscriptionState.Active, SubscriptionState.Trialing);
        if (running && sub.CancelAtEndOfPeriod != true) return ToDto(sub);

        if (running) // cancellation scheduled for the end of the period: withdraw it
        {
            await Claimed(StateKey("restart", sub), async t =>
            {
                await Call<DelayedCancellationResponse, CancelDelayedCancellationError>(c => _client.SubscriptionStatus.CancelDelayedCancellation(
                    new CancelDelayedCancellationRequest { SubscriptionId = id }, cancellationToken: c), RawMsg, t);
                return id;
            }, async t => (await ReadSub(id, t)).CancelAtEndOfPeriod != true ? id : null, ct);
            return ToDto(await ReadSub(id, ct));
        }

        if (!Is(sub, SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded))
            throw new BillingException(409, $"A subscription that is {sub.State} cannot be restarted.");
        await Claimed(StateKey("restart", sub), async t =>
        {
            await Call<SubscriptionResponse, ReactivateSubscriptionError>(c => _client.SubscriptionStatus.ReactivateSubscription(
                new ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    // Keep what the shopper owes: the default would forgive it and make `paid` lie.
                    Body = new ReactivateSubscriptionRequest { PreserveBalance = true, Resume = new ResumeOptions { RequireResume = false } }
                }, cancellationToken: c), e => Msg(e.TryGetErrorListResponse1(out var l), l, e), t);
            return id;
        }, async t => !Is(await ReadSub(id, t), SubscriptionState.Canceled) ? id : null, ct);
        return ToDto(await ReadSub(id, ct));
    }

    public async Task<SubscriptionDto> Switch(string userName, int id, string? planHandle, CancellationToken requestCt)
    {
        using var cts = Timebox(requestCt); var ct = cts.Token;
        var sub = await Owned(userName, id, ct);
        var plan = await RequireListedPlan(planHandle, ct);
        if (sub.Product?.Handle == plan.Handle) throw new BillingException(409, "The subscription is already on that plan.");
        var handle = plan.Handle!;

        await Claimed(StateKey($"switch-{handle}", sub), async t =>
        {
            if (Is(sub, SubscriptionState.Active, SubscriptionState.Trialing))
            {
                await Call<SubscriptionResponse, MigrateSubscriptionProductError>(c => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = handle } }
                    }, cancellationToken: c), e => Msg(e.TryGetErrorListResponse1(out var l), l, e), t);
            }
            else
            {
                // Canceled (and other non-running) subscriptions: change the product directly; the state is left as it is.
                await Call<SubscriptionResponse, UpdateSubscriptionError>(c => _client.Subscriptions.UpdateSubscription(
                    new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } }
                    }, cancellationToken: c), e => Msg(e.TryGetErrorListResponse1(out var l), l, e), t);
            }
            return id;
        }, async t => (await ReadSub(id, t)).Product?.Handle == handle ? id : null, ct);
        return ToDto(await ReadSub(id, ct));
    }

    // ------------------------------------------------------------------ usage

    public async Task<UsageDto> GetUsage(string userName, int id, DateOnly day, CancellationToken requestCt)
    {
        using var cts = Timebox(requestCt); var ct = cts.Token;
        await Owned(userName, id, ct);
        var components = await Call(t => _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t), ct);
        var result = new UsageDto { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };

        // The site's time zone is not exposed by the SDK, so ask for a window a day either side (in UTC) and keep the
        // entries whose own local calendar date (the offset Maxio stamped on them) is the requested day.
        var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        foreach (var component in components.Select(c => c.Component).Where(c => c is { ComponentId: not null } && MeteredKind(c)))
        {
            var row = new ComponentUsageDto { ComponentId = component!.ComponentId!.Value, Name = component.Name, UnitName = component.UnitName };
            var complete = false;
            for (var page = 1; page <= MaxPages && !complete; page++)
            {
                var p = page;
                var batch = await Call(t => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id, ComponentId = row.ComponentId,
                    SinceDate = since, UntilDate = until, Page = p, PerPage = PageSize,
                }, cancellationToken: t), ct);
                foreach (var u in batch.Select(b => b.Usage))
                {
                    if (u.CreatedAt is null || DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day) continue;
                    var q = ReadQuantity(u.Quantity);
                    row.Entries.Add(new UsageEntryDto { Id = u.Id, Quantity = q, Memo = u.Memo, CreatedAt = u.CreatedAt });
                    row.Total += q;
                }
                complete = batch.Count < PageSize;
            }
            if (!complete) throw new BillingException(502, "The usage list is incomplete at the billing provider; try again later.");
            result.Components.Add(row);
        }
        return result;
    }

    private static bool MeteredKind(SubscriptionComponent? c) => c?.Kind is not null && ComponentKind.MeteredComponent.Equals(c.Kind);

    private static decimal ReadQuantity(Quantity1? q)
    {
        if (q is null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ------------------------------------------------------------------ staff: plans

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.Trim().ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch)) sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        return sb.ToString().Trim('-');
    }

    public async Task<PlanDto> CreatePlan(string? name, decimal? monthlyPrice, int? brandId, CancellationToken requestCt)
    {
        using var cts = Timebox(requestCt); var ct = cts.Token;
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "A plan name is required.");
        if (monthlyPrice is null or < 0) throw new BillingException(400, "A monthly price of zero or more is required.");
        if (brandId is null) throw new BillingException(400, "A brand is required.");
        var brand = await _brands.GetByIdAsync(brandId.Value, ct)
            ?? throw new BillingException(400, $"Brand {brandId} is not one of the catalog brands.");
        var slug = Slug(name);
        if (slug.Length == 0) throw new BillingException(400, "The plan name must contain letters or digits.");
        var cents = (long)Math.Round(monthlyPrice.Value * 100m, MidpointRounding.AwayFromZero);
        var planName = name.Trim();

        var familyId = await EnsureFamily(brand, ct);
        var handle = $"{slug}-b{brand.Id}";
        var productId = await Claimed($"plan:{handle}", async t =>
        {
            try
            {
                var existing = await Call(c => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: c), t);
                if (existing.Product.Id is int eid) return eid;
            }
            catch (BillingException ex) when (IsNotFound(ex)) { }

            var created = await Call<ProductResponse, CreateProductError>(c => _client.Products.CreateProduct(new CreateProductRequest
            {
                ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = planName, Description = planName, PriceInCents = cents,
                        Interval = 1, IntervalUnit = IntervalUnit.Month, Handle = handle, RequireCreditCard = false,
                    }
                }
            }, cancellationToken: c), e => Msg(e.TryGetErrorListResponse1(out var l), l, e), t);
            return created.Product.Id ?? throw new BillingException(502, "Billing provider returned a plan without an id.");
        }, async t =>
        {
            try { return (await Call(c => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: c), t)).Product.Id; }
            catch (BillingException ex) when (IsNotFound(ex)) { return null; }
        }, ct);

        var product = (await Call(t => _client.Products.ReadProduct(new ReadProductRequest { ProductId = productId }, cancellationToken: t), ct)).Product;
        if (product.PriceInCents != cents || product.ProductFamily?.Id != familyId)
            throw new BillingException(409, $"A plan '{planName}' for this brand already exists with a different price.");
        return await ToPlanDto(product, ct);
    }

    private async Task<int> EnsureFamily(CatalogBrand brand, CancellationToken ct)
    {
        var mapped = await _db.BrandProductFamilies.AsNoTracking().FirstOrDefaultAsync(b => b.CatalogBrandId == brand.Id, ct);
        if (mapped is not null) return mapped.MaxioProductFamilyId;

        var handle = $"eshop-brand-{brand.Id}";
        var id = await Claimed($"family:{brand.Id}", async t =>
        {
            var found = await FindFamily(handle, t);
            if (found is not null) return found.Value;
            try
            {
                var created = await Call<ProductFamilyResponse, CreateProductFamilyError>(c => _client.ProductFamilies.CreateProductFamily(
                    new CreateProductFamilyOperationRequest
                    { Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle } } }, cancellationToken: c),
                    e => Msg(e.TryGetErrorListResponse1(out var l), l, e), t);
                return created.ProductFamily?.Id ?? throw new BillingException(502, "Billing provider returned a family without an id.");
            }
            catch (BillingException ex) when (ex.StatusCode is 422 or 400 && ex is not TransportException)
            {
                var winner = await FindFamily(handle, t); // handle already taken: it exists now
                if (winner is null) throw;
                return winner.Value;
            }
        }, t => FindFamily(handle, t), ct);

        try
        {
            _db.BrandProductFamilies.Add(new BrandProductFamily { CatalogBrandId = brand.Id, MaxioProductFamilyId = id });
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException) { }
        return id;
    }

    private async Task<int?> FindFamily(string handle, CancellationToken ct)
    {
        var all = await Call(t => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t), ct);
        return all.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == handle)?.Id;
    }

    // ------------------------------------------------------------------ staff: currency prices

    public async Task<CurrencyPriceDto> SetCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken requestCt)
    {
        using var cts = Timebox(requestCt); var ct = cts.Token;
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3) throw new BillingException(400, "A three-letter currency code is required.");
        if (price is null or <= 0) throw new BillingException(400, "A price greater than zero is required.");
        var code = currency.Trim().ToUpperInvariant();

        Product product;
        try { product = (await Call(t => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: t), ct)).Product; }
        catch (BillingException ex) when (IsNotFound(ex)) { throw new BillingException(404, "Plan not found."); }
        if (product.ArchivedAt is not null) throw new BillingException(404, "That plan is not available.");
        var site = (await Call(t => _client.Sites.ReadSite(cancellationToken: t), ct)).Site;
        if (string.Equals(site.Currency, code, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(409, $"{code} is the shop's main currency; the plan's monthly price already is in it.");
        if (site.NonPrimaryCurrencies is null || !site.NonPrimaryCurrencies.Contains(code, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(409, $"{code} is not one of the currencies the shop is set up to price in.");
        var pricePointId = product.DefaultProductPricePointId ?? throw new BillingException(409, "The plan has no default price to add a currency price to.");

        var amount = price.Value;
        var priceKey = amount.ToString("0.########", CultureInfo.InvariantCulture);
        await Claimed($"currency:{planId}:{code}:{priceKey}", async t =>
        {
            var current = await ReadCurrencyPrices(planId, pricePointId, t);
            var existing = current.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
            if (existing?.Id is int existingId)
            {
                await Call<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(c => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                    new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = existingId, Price = (double)amount }] }
                    }, cancellationToken: c), e => e.TryGetErrorArrayMapResponse1(out var b) ? Body(b.Errors) : RawMsg(e), t);
            }
            else
            {
                await Call<CurrencyPricesResponse, CreateProductCurrencyPricesError>(c => _client.ProductPricePoints.CreateProductCurrencyPrices(
                    new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = [new CreateProductCurrencyPrice { Currency = code, Price = (int)Math.Round(amount), Role = CurrencyPriceRole.Baseline }]
                        }
                    }, cancellationToken: c), e => e.TryGetErrorArrayMapResponse1(out var b) ? Body(b.Errors) : RawMsg(e), t);
            }
            return planId;
        }, async t => (await ReadCurrencyPrices(planId, pricePointId, t)).Any(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase)) ? planId : null, ct);

        var stored = (await ReadCurrencyPrices(planId, pricePointId, ct)).FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
        return new CurrencyPriceDto { PlanId = planId, Currency = code, Price = stored?.Price };
    }

    private async Task<IReadOnlyList<CurrencyPrice>> ReadCurrencyPrices(int productId, int pricePointId, CancellationToken ct)
    {
        var r = await Call(t => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
        { ProductId = productId, PricePointId = pricePointId, CurrencyPrices = true }, cancellationToken: t), ct);
        return r.PricePoint.CurrencyPrices ?? [];
    }

    // ------------------------------------------------------------------ staff: next billing date

    public async Task<NextBillingDateDto> SetNextBillingDate(int id, DateOnly? date, CancellationToken requestCt)
    {
        using var cts = Timebox(requestCt); var ct = cts.Token;
        if (date is null) throw new BillingException(400, "A date (YYYY-MM-DD) is required.");
        if (date.Value <= DateOnly.FromDateTime(DateTime.UtcNow)) throw new BillingException(400, "The next billing date must be in the future.");
        Subscription sub;
        try { sub = await ReadSub(id, ct); }
        catch (BillingException ex) when (IsNotFound(ex)) { throw new BillingException(404, "Subscription not found."); }
        if (!Is(sub, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue, SubscriptionState.SoftFailure, SubscriptionState.Unpaid))
            throw new BillingException(409, $"A subscription that is {sub.State} is not billed, so it has no next billing date to set.");

        // 12:00 UTC: a full timestamp with an explicit offset, so Maxio does not guess the time zone.
        var at = new DateTimeOffset(date.Value.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
        await Claimed($"nextbilling:{id}:{date.Value:yyyy-MM-dd}", async t =>
        {
            await Call<SubscriptionResponse, UpdateSubscriptionError>(c => _client.Subscriptions.UpdateSubscription(
                new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
                }, cancellationToken: c), e => Msg(e.TryGetErrorListResponse1(out var l), l, e), t);
            return id;
        }, async t => (await ReadSub(id, t)).NextAssessmentAt is { } n && DateOnly.FromDateTime(n.UtcDateTime) == date ? id : null, ct);

        var after = await ReadSub(id, ct);
        return new NextBillingDateDto { SubscriptionId = id, NextBillingAt = after.NextAssessmentAt, CurrentPeriodEndsAt = after.CurrentPeriodEndsAt };
    }
}
