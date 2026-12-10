using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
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
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Req = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

/// <summary>
/// All Maxio calls of the billing endpoints. Maxio is the system of record: nothing about
/// plans, subscriptions or usage is stored locally except short-lived write claims.
/// </summary>
public class MaxioBillingService
{
    private const int PER_PAGE = 200;
    private const int MAX_PAGES = 500;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(3);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, CatalogContext db,
        UserManager<ApplicationUser> users, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _db = db;
        _users = users;
        _logger = logger;
    }

    // ------------------------------------------------------------------ budget & error translation

    /// <summary>Bounds the whole flow of one endpoint (every SDK call inside shares the token).</summary>
    public async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> flow, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(CallBudget);
        try
        {
            return await flow(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new MaxioApiException((int)HttpStatusCode.GatewayTimeout, "The billing system did not answer in time.");
        }
    }

    private static (int Status, string Reason) Map(HttpStatusCode status, string? reason)
    {
        var code = (int)status;
        reason = string.IsNullOrWhiteSpace(reason) ? null : reason;
        return code switch
        {
            404 => (404, reason ?? "Not found."),
            409 => (409, reason ?? "Conflict."),
            401 or 403 => (502, "The billing system is unavailable."),
            429 => (503, "The billing system is busy, try again later."),
            >= 400 and < 500 => (422, reason ?? "The billing system refused the request."),
            _ => (502, "The billing system failed to process the request."),
        };
    }

    private static Func<ApiException, string?> ReasonOf<TErr>(Func<TErr, string?> typed) where TErr : ApiError => ex =>
    {
        if (ex is ApiException<TErr> t)
        {
            return typed(t.Error) ?? (t.Error.TryGetRawError(out var raw) ? Trim(raw.ReadAsString()) : null);
        }
        if (ex is ApiException<RawError> r) return Trim(r.Error.ReadAsString());
        return null;
    };

    private static readonly Func<ApiException, string?> RawReason =
        ex => ex is ApiException<RawError> r ? Trim(r.Error.ReadAsString()) : null;

    private static string? Trim(string? s) => s is { Length: > 300 } ? s[..300] : s;

    private static string? Errs(ErrorListResponse1? e) => e is null ? null : string.Join("; ", e.Errors);
    private static string? Json(object? o) => o is null ? null : Trim(JsonSerializer.Serialize(o));

    /// <summary>
    /// Runs one SDK call and translates failures. <paramref name="settle"/> (writes only) re-reads Maxio
    /// when the connection failed after the write may have landed and returns the settled result, or null
    /// when the write demonstrably did not happen.
    /// </summary>
    private async Task<T> Run<T>(string op, Func<Task<T>> call, Func<ApiException, string?> reason,
        Func<Task<T?>>? settle = null) where T : class
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var result = await call();
            _logger.LogInformation("Maxio {Operation} ok in {Elapsed} ms", op, sw.ElapsedMilliseconds);
            return result;
        }
        catch (ApiException ex) when (ex is not ResponseDeserializationException)
        {
            var (status, text) = Map(ex.StatusCode, reason(ex));
            _logger.Log(status >= 500 ? LogLevel.Error : LogLevel.Warning,
                "Maxio {Operation} answered {Status}: {Reason}", op, (int)ex.StatusCode, text);
            throw new MaxioApiException(status, text, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} returned an unreadable body ({Status})", op, (int)ex.StatusCode);
            if ((int)ex.StatusCode is >= 200 and < 300 && settle is not null)
            {
                var settled = await TrySettle(op, settle);
                if (settled is not null) return settled;
                throw new MaxioApiException(502, "The billing system answered but the outcome is unknown.", ex) { OutcomeUnknown = true };
            }
            throw new MaxioApiException(502, "The billing system returned a response that could not be processed.", ex);
        }
        catch (SdkConnectionException ex)
        {
            var timeout = ex is SdkTimeoutException;
            _logger.LogError(ex, "Maxio {Operation} {Kind}", op, timeout ? "timed out" : "was unreachable");
            if (settle is not null)
            {
                var settled = await TrySettle(op, settle);
                if (settled is not null) return settled;
                throw new MaxioApiException(timeout ? 504 : 502,
                    "The billing system did not confirm the change; its outcome is unknown, check again before retrying.", ex)
                { OutcomeUnknown = true };
            }
            throw new MaxioApiException(timeout ? 504 : 502, timeout
                ? "The billing system did not answer in time."
                : "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or were rejected");
            throw new MaxioApiException(502, "The billing system is unavailable.", ex);
        }
    }

    private async Task<T?> TrySettle<T>(string op, Func<Task<T?>> settle) where T : class
    {
        try
        {
            return await settle();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Maxio {Operation}: re-reading to settle the outcome failed too", op);
            return null;
        }
    }

    // ------------------------------------------------------------------ claims

    private async Task<string> ClaimAsync(string key, CancellationToken ct)
    {
        var claim = new MaxioWriteClaim { Key = key, Reference = Guid.NewGuid().ToString("N"), ClaimedAt = DateTimeOffset.UtcNow };
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                _db.MaxioWriteClaims.Add(claim);
                await _db.SaveChangesAsync(ct);
                return claim.Reference;
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
            {
                _db.Entry(claim).State = EntityState.Detached;
                if (attempt > 0) throw ClaimConflict();
                // A claim nobody settled (crashed process, unknown outcome) expires: remove it, claim again once.
                var existing = await _db.MaxioWriteClaims.FirstOrDefaultAsync(c => c.Key == key, ct);
                if (existing is null || DateTimeOffset.UtcNow - existing.ClaimedAt < StaleClaim) throw ClaimConflict();
                try
                {
                    _db.MaxioWriteClaims.Remove(existing);
                    await _db.SaveChangesAsync(ct);
                }
                catch (Exception e2) when (e2 is DbUpdateException or InvalidOperationException)
                {
                    _db.Entry(existing).State = EntityState.Detached;
                    throw ClaimConflict();
                }
                claim = new MaxioWriteClaim { Key = key, Reference = Guid.NewGuid().ToString("N"), ClaimedAt = DateTimeOffset.UtcNow };
            }
        }
    }

    private static MaxioApiException ClaimConflict() =>
        MaxioApiException.Conflict("The same request is already in progress, try again shortly.");

    private async Task ReleaseAsync(string key, string reference)
    {
        try
        {
            var existing = await _db.MaxioWriteClaims.FirstOrDefaultAsync(c => c.Key == key && c.Reference == reference);
            if (existing is null) return;
            _db.MaxioWriteClaims.Remove(existing);
            await _db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release the write claim {Key}; it expires on its own", key);
        }
    }

    /// <summary>claim, SDK call, release. An unsettled unknown outcome keeps the claim until it goes stale.</summary>
    private async Task<T> Claimed<T>(string key, Func<Task<T>> write, CancellationToken ct)
    {
        var reference = await ClaimAsync(key, ct);
        var keep = false;
        try
        {
            return await write();
        }
        catch (MaxioApiException ex) when (ex.OutcomeUnknown)
        {
            keep = true;
            throw;
        }
        finally
        {
            if (!keep) await ReleaseAsync(key, reference);
        }
    }

    // ------------------------------------------------------------------ plans (products)

    private async Task<List<Product>> AllProducts(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; ; page++)
        {
            if (page > MAX_PAGES)
                throw MaxioApiException.Upstream("The plan list is too long to read completely.");
            var batch = await Run("ListProducts",
                () => _client.Products.ListProducts(new Req.Products.ListProductsRequest { Page = page, PerPage = PER_PAGE }, cancellationToken: ct),
                RawReason);
            if (batch.Count == 0) break;
            all.AddRange(batch.Select(b => b.Product).Where(p => p is not null)!);
        }
        return all;
    }

    private static PlanDto ToPlan(Product p) => new()
    {
        PlanId = p.Id ?? 0,
        Handle = p.Handle ?? string.Empty,
        Name = p.Name ?? string.Empty,
        Description = p.Description,
        PriceInCents = p.PriceInCents,
        Price = p.PriceInCents is { } c ? c / 100m : null,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value,
        Brand = p.ProductFamily?.Name,
        BrandHandle = p.ProductFamily?.Handle,
    };

    public async Task<IReadOnlyList<PlanDto>> ListPlans(CancellationToken ct)
    {
        var products = await AllProducts(ct);
        return products
            .Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle))
            .Select(ToPlan).ToList();
    }

    private async Task<Product> RequirePlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw MaxioApiException.BadRequest("The plan handle is required.");
        handle = handle.Trim();
        var products = await AllProducts(ct);
        var plan = products.FirstOrDefault(p => p.ArchivedAt is null && string.Equals(p.Handle, handle, StringComparison.Ordinal));
        return plan ?? throw MaxioApiException.NotFound($"There is no plan with handle '{handle}'.");
    }

    // ------------------------------------------------------------------ shopper <-> customer

    private async Task<int> ResolveCustomer(string userName, CancellationToken ct)
    {
        var existing = await FindCustomer(userName, ct);
        if (existing is not null) return existing.Value;

        var user = await _users.FindByNameAsync(userName);
        var email = !string.IsNullOrWhiteSpace(user?.Email) ? user!.Email!
            : userName.Contains('@') ? userName : $"{userName}@users.eshop.invalid";
        var local = email.Split('@')[0];
        var body = new CreateCustomerRequest
        {
            Customer = new CreateCustomer
            {
                FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                LastName = "Shopper",
                Email = email,
                Reference = userName,
            }
        };
        var response = await Claimed("customer:" + userName.ToLowerInvariant(), () => Run("CreateCustomer",
            () => _client.Customers.CreateCustomer(new Req.Customers.CreateCustomerOperationRequest { Body = body }, cancellationToken: ct),
            ReasonOf<CreateCustomerError>(e => e.TryGetCustomerErrorResponse1(out var b) ? Json(b.Errors) : null),
            async () => await FindCustomerResponse(userName, ct)), ct);
        return response.Customer.Id ?? throw MaxioApiException.Upstream("The billing system returned a customer without an id.");
    }

    private async Task<int?> FindCustomer(string userName, CancellationToken ct) =>
        (await FindCustomerResponse(userName, ct))?.Customer.Id;

    private async Task<CustomerResponse?> FindCustomerResponse(string userName, CancellationToken ct)
    {
        try
        {
            return await Run("ReadCustomerByReference",
                () => _client.Customers.ReadCustomerByReference(new Req.Customers.ReadCustomerByReferenceRequest { Reference = userName }, cancellationToken: ct),
                RawReason);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ subscriptions

    private static bool Owns(Subscription s, string userName) =>
        !string.IsNullOrWhiteSpace(s.Customer?.Reference) &&
        string.Equals(s.Customer!.Reference, userName, StringComparison.OrdinalIgnoreCase);

    private async Task<Subscription> ReadSub(int id, CancellationToken ct)
    {
        var response = await Run("ReadSubscription",
            () => _client.Subscriptions.ReadSubscription(new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            RawReason);
        return response.Subscription ?? throw MaxioApiException.Upstream("The billing system returned no subscription.");
    }

    private async Task<Subscription> Owned(int id, string userName, CancellationToken ct)
    {
        Subscription sub;
        try
        {
            sub = await ReadSub(id, ct);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == 404)
        {
            throw MaxioApiException.NotFound("Subscription not found.");
        }
        if (!Owns(sub, userName)) throw MaxioApiException.NotFound("Subscription not found.");
        return sub;
    }

    private static SubscriptionDto ToDto(Subscription s)
    {
        if (s.BalanceInCents is null)
            throw MaxioApiException.Upstream("The billing system did not say what is owed on the subscription.");
        return new SubscriptionDto
        {
            SubscriptionId = s.Id ?? 0,
            State = s.State?.Value,
            Paid = s.BalanceInCents <= 0,
            BalanceInCents = s.BalanceInCents,
            PlanId = s.Product?.Id,
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            NextPlanHandle = s.NextProductHandle,
            CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
            NextAssessmentAt = s.NextAssessmentAt,
            CanceledAt = s.CanceledAt,
        };
    }

    public async Task<SubscriptionDto> Subscribe(string userName, string? planHandle, CancellationToken ct)
    {
        var plan = await RequirePlan(planHandle, ct);
        var site = (await Run("ReadSite", () => _client.Sites.ReadSite(cancellationToken: ct), RawReason)).Site;
        if (site.RelationshipInvoicingEnabled is null)
            throw MaxioApiException.Upstream("The billing system did not say how the site collects payment.");
        var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        var customerId = await ResolveCustomer(userName, ct);
        var reference = Guid.NewGuid().ToString("N");
        var body = new CreateSubscriptionRequest
        {
            Subscription = new CreateSubscription
            {
                ProductHandle = plan.Handle,
                CustomerId = customerId,
                PaymentCollectionMethod = method,
                Reference = reference,
            }
        };
        var created = await Claimed("subscribe:" + userName.ToLowerInvariant() + ":" + plan.Handle, () => Run("CreateSubscription",
            () => _client.Subscriptions.CreateSubscription(new Req.Subscriptions.CreateSubscriptionOperationRequest { Body = body }, cancellationToken: ct),
            ReasonOf<CreateSubscriptionError>(e => e.TryGetErrorListResponse1(out var b) ? Errs(b) : null),
            async () =>
            {
                try
                {
                    return await _client.Subscriptions.FindSubscription(new Req.Subscriptions.FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
                }
                catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    return null; // it was not created
                }
            }), ct);
        var sub = created.Subscription ?? throw MaxioApiException.Upstream("The billing system returned no subscription.");
        return ToDto(sub);
    }

    public async Task<SubscriptionDto> GetSubscription(string userName, int id, CancellationToken ct) =>
        ToDto(await Owned(id, userName, ct));

    public async Task<SubscriptionDto> Pause(string userName, int id, CancellationToken ct)
    {
        var sub = await Owned(id, userName, ct);
        if (sub.State == SubscriptionState.OnHold) throw MaxioApiException.Conflict("The subscription is already paused.");
        if (sub.State == SubscriptionState.Canceled || sub.State == SubscriptionState.Expired)
            throw MaxioApiException.Conflict($"A {sub.State?.Value} subscription cannot be paused.");
        var response = await Run("PauseSubscription",
            () => _client.SubscriptionStatus.PauseSubscription(new Req.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            ReasonOf<PauseSubscriptionError>(e => e.TryGetErrorListResponse1(out var b) ? Errs(b) : null),
            () => SettleState(id, ct, SubscriptionState.OnHold));
        return ToDto(response.Subscription ?? await ReadSub(id, ct));
    }

    public async Task<SubscriptionDto> Resume(string userName, int id, CancellationToken ct)
    {
        var sub = await Owned(id, userName, ct);
        if (sub.State != SubscriptionState.OnHold) throw MaxioApiException.Conflict("Only a paused subscription can be resumed.");
        var response = await Run("ResumeSubscription",
            () => _client.SubscriptionStatus.ResumeSubscription(new Req.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            ReasonOf<ResumeSubscriptionError>(e => e.TryGetErrorListResponse1(out var b) ? Errs(b) : null),
            () => SettleState(id, ct, SubscriptionState.Active, SubscriptionState.Trialing));
        return ToDto(response.Subscription ?? await ReadSub(id, ct));
    }

    public async Task<SubscriptionDto> Cancel(string userName, int id, CancellationToken ct)
    {
        var sub = await Owned(id, userName, ct);
        if (sub.State == SubscriptionState.Canceled) throw MaxioApiException.Conflict("The subscription is already canceled.");
        var response = await Run("CancelSubscription",
            () => _client.SubscriptionStatus.CancelSubscription(new Req.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            ReasonOf<CancelSubscriptionError>(e => e.TryGetCancelSubscriptionErrorResponse(out var b)
                ? b.Match(l => Errs(l), s => Json(s), raw => Json(raw)) : null),
            () => SettleState(id, ct, SubscriptionState.Canceled));
        return ToDto(response.Subscription ?? await ReadSub(id, ct));
    }

    public async Task<SubscriptionDto> Restart(string userName, int id, CancellationToken ct)
    {
        var sub = await Owned(id, userName, ct);
        if (sub.State != SubscriptionState.Canceled) throw MaxioApiException.Conflict("Only a canceled subscription can be restarted.");
        var response = await Claimed("restart:" + id, () => Run("ReactivateSubscription",
            () => _client.SubscriptionStatus.ReactivateSubscription(new Req.SubscriptionStatus.ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true },
            }, cancellationToken: ct),
            ReasonOf<ReactivateSubscriptionError>(e => e.TryGetErrorListResponse1(out var b) ? Errs(b) : null),
            () => SettleState(id, ct, SubscriptionState.Active, SubscriptionState.Trialing)), ct);
        return ToDto(response.Subscription ?? await ReadSub(id, ct));
    }

    private async Task<SubscriptionResponse?> SettleState(int id, CancellationToken ct, params SubscriptionState[] wanted)
    {
        var response = await _client.Subscriptions.ReadSubscription(new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
        return response.Subscription?.State is { } st && wanted.Any(w => w == st) ? response : null;
    }

    public async Task<SubscriptionDto> Switch(string userName, int id, string? planHandle, CancellationToken ct)
    {
        var sub = await Owned(id, userName, ct);
        var plan = await RequirePlan(planHandle, ct);
        if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.Ordinal))
            throw MaxioApiException.Conflict("The subscription is already on that plan.");
        await Run("UpdateSubscription",
            () => _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } },
            }, cancellationToken: ct),
            ReasonOf<UpdateSubscriptionError>(e => e.TryGetErrorListResponse1(out var b) ? Errs(b) : null),
            async () =>
            {
                var r = await _client.Subscriptions.ReadSubscription(new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
                return r.Subscription?.Product?.Handle == plan.Handle ? r : null;
            });
        var after = await ReadSub(id, ct);
        if (!string.Equals(after.Product?.Handle, plan.Handle, StringComparison.Ordinal))
            throw MaxioApiException.Conflict("The billing system did not move the subscription to the new plan.");
        return ToDto(after);
    }

    // ------------------------------------------------------------------ usage

    public async Task<UsageDayDto> Usage(string userName, int id, DateOnly day, CancellationToken ct)
    {
        await Owned(id, userName, ct);
        var components = await Run("ListSubscriptionComponents",
            () => _client.SubscriptionComponents.ListSubscriptionComponents(new Req.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct),
            RawReason);

        var result = new UsageDayDto { Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), SubscriptionId = id };
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);

        foreach (var c in components.Select(x => x.Component).Where(x => x is not null))
        {
            if (c!.ComponentId is null) continue;
            var kind = c.Kind;
            if (kind != ComponentKind.MeteredComponent && kind != ComponentKind.PrepaidUsageComponent)
            {
                result.NotMetered.Add(new NotMeteredDto { ComponentId = c.ComponentId, Name = c.Name, Kind = kind?.Value });
                continue;
            }
            var componentId = c.ComponentId.Value;
            var rows = new List<UsageRowDto>();
            decimal total = 0;
            for (var page = 1; ; page++)
            {
                if (page > MAX_PAGES) throw MaxioApiException.Upstream("The usage list is too long to read completely.");
                var batch = await Run("ListUsages",
                    () => _client.SubscriptionComponents.ListUsages(new Req.SubscriptionComponents.ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = componentId,
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PER_PAGE,
                    }, cancellationToken: ct), RawReason);
                if (batch.Count == 0) break;
                foreach (var u in batch.Select(b => b.Usage))
                {
                    if (u?.CreatedAt is not { } created || DateOnly.FromDateTime(created.DateTime) != day) continue;
                    var q = ReadQuantity(u.Quantity);
                    total += q;
                    rows.Add(new UsageRowDto { UsageId = u.Id, Quantity = q, Memo = u.Memo, CreatedAt = created });
                }
            }
            result.Components.Add(new UsageComponentDto
            {
                ComponentId = componentId,
                ComponentHandle = c.ComponentHandle,
                Name = c.Name,
                UnitName = c.UnitName,
                TotalQuantity = total,
                Usages = rows,
            });
        }
        result.TotalQuantity = result.Components.Sum(x => x.TotalQuantity);
        return result;
    }

    private static decimal ReadQuantity(Quantity1? q)
    {
        if (q is null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        throw MaxioApiException.Upstream("The billing system returned a usage quantity that could not be read.");
    }

    // ------------------------------------------------------------------ staff: plans

    private static string FamilyHandle(string name)
    {
        var chars = new List<char>();
        var lastDash = true;
        foreach (var ch in name.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch)) { chars.Add(ch); lastDash = false; }
            else if (!lastDash) { chars.Add('-'); lastDash = true; }
        }
        return new string(chars.ToArray()).Trim('-');
    }

    public async Task<PlanDto> CreatePlan(string? name, decimal? monthlyPrice, string? brand, int? brandId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw MaxioApiException.BadRequest("The plan name is required.");
        if (monthlyPrice is null || monthlyPrice <= 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice)
            throw MaxioApiException.BadRequest("The monthly price must be greater than zero, with at most two decimals.");
        if (brandId is null && string.IsNullOrWhiteSpace(brand))
            throw MaxioApiException.BadRequest("The brand is required.");
        name = name.Trim();

        // The brand must be one of the shop's catalog brands.
        var brands = await _db.CatalogBrands.AsNoTracking().ToListAsync(ct);
        var catalogBrand = brandId is not null
            ? brands.FirstOrDefault(b => b.Id == brandId)
            : brands.FirstOrDefault(b => string.Equals(b.Brand.Trim(), brand!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (catalogBrand is null) throw MaxioApiException.Invalid("The brand is not one of the catalog brands.");

        var familyId = await ResolveFamily(catalogBrand.Brand, ct);

        var products = await AllProducts(ct);
        var existing = products.FirstOrDefault(p =>
            p.ProductFamily?.Id == familyId && p.ArchivedAt is null &&
            string.Equals(p.Name?.Trim(), name, StringComparison.OrdinalIgnoreCase));
        if (existing is not null) throw MaxioApiException.Conflict($"The brand already has a plan named '{name}'.");

        // Maxio does not derive a handle for us here, and a plan without one cannot be subscribed to.
        var handle = FamilyHandle(name);
        if (handle.Length == 0) handle = "plan";
        if (products.Any(p => string.Equals(p.Handle, handle, StringComparison.OrdinalIgnoreCase)))
            handle += "-" + Guid.NewGuid().ToString("N")[..6];

        var cents = (long)(monthlyPrice.Value * 100m);
        var body = new CreateOrUpdateProductRequest
        {
            Product = new CreateOrUpdateProduct
            {
                Name = name,
                Description = name,
                Handle = handle,
                PriceInCents = cents,
                Interval = 1,
                IntervalUnit = IntervalUnit.Month,
                RequireCreditCard = false,
            }
        };
        var created = await Claimed("plan:" + familyId + ":" + name.ToLowerInvariant(), () => Run("CreateProduct",
            () => _client.Products.CreateProduct(new Req.Products.CreateProductRequest { ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture), Body = body }, cancellationToken: ct),
            ReasonOf<CreateProductError>(e => e.TryGetErrorListResponse1(out var b) ? Errs(b) : null),
            async () =>
            {
                var found = (await AllProducts(ct)).FirstOrDefault(p => p.ProductFamily?.Id == familyId && p.Name == name);
                return found is null ? null : new ProductResponse { Product = found };
            }), ct);
        return ToPlan(created.Product ?? throw MaxioApiException.Upstream("The billing system returned no product."));
    }

    private async Task<int> ResolveFamily(string brand, CancellationToken ct)
    {
        var handle = FamilyHandle(brand);
        async Task<List<ProductFamily>> Families() =>
            (await Run("ListProductFamilies",
                () => _client.ProductFamilies.ListProductFamilies(new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct),
                RawReason)).Select(f => f.ProductFamily).Where(f => f is not null).ToList()!;

        List<ProductFamily> Matches(List<ProductFamily> all) => all.Where(f =>
            string.Equals(f.Name?.Trim(), brand.Trim(), StringComparison.OrdinalIgnoreCase) ||
            string.Equals(f.Handle, handle, StringComparison.OrdinalIgnoreCase)).ToList();

        var matches = Matches(await Families());
        var live = matches.FirstOrDefault(f => f.ArchivedAt is null);
        if (live?.Id is { } id) return id;
        if (matches.Count > 0) throw MaxioApiException.Conflict($"The product family for brand '{brand}' is archived in the billing system.");

        var created = await Claimed("family:" + handle, () => Run("CreateProductFamily",
            () => _client.ProductFamilies.CreateProductFamily(new Req.ProductFamilies.CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Trim() } }
            }, cancellationToken: ct),
            ReasonOf<CreateProductFamilyError>(e => e.TryGetErrorListResponse1(out var b) ? Errs(b) : null),
            async () =>
            {
                var f = Matches(await Families()).FirstOrDefault(x => x.ArchivedAt is null);
                return f is null ? null : new ProductFamilyResponse { ProductFamily = f };
            }), ct);
        return created.ProductFamily?.Id ?? throw MaxioApiException.Upstream("The billing system returned no product family.");
    }

    public async Task<CurrencyPriceDto> AddCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency)) throw MaxioApiException.BadRequest("The currency is required.");
        if (price is null || price <= 0) throw MaxioApiException.BadRequest("The price must be greater than zero.");
        if (decimal.Round(price.Value, 2) != price) throw MaxioApiException.BadRequest("The price can have at most two decimals.");
        currency = currency.Trim().ToUpperInvariant();

        Product product;
        try
        {
            product = (await Run("ReadProduct",
                () => _client.Products.ReadProduct(new Req.Products.ReadProductRequest { ProductId = planId }, cancellationToken: ct),
                RawReason)).Product ?? throw MaxioApiException.NotFound("Plan not found.");
        }
        catch (MaxioApiException ex) when (ex.StatusCode == 404)
        {
            throw MaxioApiException.NotFound("Plan not found.");
        }
        if (product.ArchivedAt is not null) throw MaxioApiException.NotFound("Plan not found.");

        var site = (await Run("ReadSite", () => _client.Sites.ReadSite(cancellationToken: ct), RawReason)).Site;
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw MaxioApiException.Invalid($"{currency} is the plan's own currency.");
        if (site.NonPrimaryCurrencies is null || !site.NonPrimaryCurrencies.Any(c => string.Equals(c, currency, StringComparison.OrdinalIgnoreCase)))
            throw MaxioApiException.Invalid($"The shop does not use the currency {currency}.");

        var pricePointId = product.DefaultProductPricePointId
            ?? throw MaxioApiException.Upstream("The plan has no default price point.");
        var points = await Run("ListProductPricePoints",
            () => _client.ProductPricePoints.ListProductPricePoints(new Req.ProductPricePoints.ListProductPricePointsRequest
            {
                ProductId = planId,
                CurrencyPrices = true,
                PerPage = PER_PAGE,
            }, cancellationToken: ct), RawReason);
        var point = points.PricePoints.FirstOrDefault(p => p.Id == pricePointId)
            ?? throw MaxioApiException.Upstream("The plan's default price point was not found.");
        if (point.TrialPriceInCents > 0 || point.InitialChargeInCents > 0)
            throw MaxioApiException.Invalid("The plan has a trial or setup price; its currency prices cannot be set with a single price.");

        var current = point.CurrencyPrices?.FirstOrDefault(c =>
            string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase) && c.Role == CurrencyPriceRole.Baseline);

        IReadOnlyList<CurrencyPrice> saved;
        if (current?.Id is { } currencyPriceId)
        {
            saved = await UpdatePrice(pricePointId, currencyPriceId, price.Value, ct);
        }
        else
        {
            var whole = (int)decimal.Ceiling(price.Value);
            var created = await Claimed("currency:" + planId + ":" + currency, () => Run("CreateProductCurrencyPrices",
                () => _client.ProductPricePoints.CreateProductCurrencyPrices(new Req.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = whole, Role = CurrencyPriceRole.Baseline }],
                    },
                }, cancellationToken: ct),
                ReasonOf<CreateProductCurrencyPricesError>(e => e.TryGetErrorArrayMapResponse1(out var b) ? Json(b) : null),
                async () =>
                {
                    var r = await _client.ProductPricePoints.ListProductPricePoints(new Req.ProductPricePoints.ListProductPricePointsRequest
                    { ProductId = planId, CurrencyPrices = true, PerPage = PER_PAGE }, cancellationToken: ct);
                    var found = r.PricePoints.FirstOrDefault(p => p.Id == pricePointId)?.CurrencyPrices?
                        .Where(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase)).ToList();
                    return found is { Count: > 0 } ? new CurrencyPricesResponse { CurrencyPrices = found } : null;
                }), ct);
            saved = created.CurrencyPrices;
            if (whole != price.Value)
            {
                var id = saved.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase))?.Id
                    ?? throw MaxioApiException.Upstream("The billing system returned no currency price id.");
                saved = await UpdatePrice(pricePointId, id, price.Value, ct);
            }
        }
        var mine = saved.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
        return new CurrencyPriceDto
        {
            PlanId = planId,
            Currency = currency,
            Price = mine?.Price is { } p ? (decimal)p : price.Value,
            FormattedPrice = mine?.FormattedPrice,
        };
    }

    private async Task<IReadOnlyList<CurrencyPrice>> UpdatePrice(int pricePointId, int currencyPriceId, decimal price, CancellationToken ct)
    {
        var r = await Run("UpdateProductCurrencyPrices",
            () => _client.ProductPricePoints.UpdateProductCurrencyPrices(new Req.ProductPricePoints.UpdateProductCurrencyPricesRequest
            {
                ProductPricePointId = pricePointId,
                Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = currencyPriceId, Price = (double)price }] },
            }, cancellationToken: ct),
            ReasonOf<UpdateProductCurrencyPricesError>(e => e.TryGetErrorArrayMapResponse1(out var b) ? Json(b) : null));
        return r.CurrencyPrices;
    }

    // ------------------------------------------------------------------ staff: next billing date

    public async Task<SubscriptionDto> SetNextBillingDate(int id, DateOnly date, CancellationToken ct)
    {
        Subscription sub;
        try
        {
            sub = await ReadSub(id, ct);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == 404)
        {
            throw MaxioApiException.NotFound("Subscription not found.");
        }
        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing)
            throw MaxioApiException.Conflict($"A {sub.State?.Value} subscription is not billed, so it has no next billing date to set.");
        var offset = sub.CurrentPeriodEndsAt?.Offset ?? sub.NextAssessmentAt?.Offset
            ?? throw MaxioApiException.Conflict("The subscription has no billing period to move.");
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
        if (date <= today) throw MaxioApiException.Invalid("The next billing date must be in the future.");

        // Maxio reads a bare date as noon in the site's time zone.
        var at = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), offset);
        await Run("UpdateSubscription",
            () => _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
            }, cancellationToken: ct),
            ReasonOf<UpdateSubscriptionError>(e => e.TryGetErrorListResponse1(out var b) ? Errs(b) : null),
            async () =>
            {
                var r = await _client.Subscriptions.ReadSubscription(new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
                return r.Subscription?.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.DateTime) == date ? r : null;
            });
        var after = await ReadSub(id, ct);
        if (after.CurrentPeriodEndsAt is not { } ends || DateOnly.FromDateTime(ends.DateTime) != date)
            throw MaxioApiException.Conflict("The billing system did not accept that billing date.");
        return ToDto(after);
    }
}
