using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing on top of Maxio (the billing system of record).
/// A shopper's subscriptions are found through the Maxio customer whose reference is the shopper's JWT name.
/// </summary>
public class BillingService
{
    /// <summary>The total budget for one request to this API, across every Maxio call it makes.</summary>
    public static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(60);

    private const string BrandFamilyPrefix = "brand-";
    private const int PerPage = 200;
    private const int MaxPlanPages = 50;
    private const int MaxUsagePages = 20;
    private const int MaxInvoicePages = 10;
    private static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(5);

    private readonly MaxioAdvancedBillingClient _maxio;
    private readonly CatalogContext _db;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient maxio, CatalogContext db, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, ILogger<BillingService> logger)
    {
        _maxio = maxio;
        _db = db;
        _brands = brands;
        _users = users;
        _logger = logger;
    }

    // ------------------------------------------------------------------ budget + SDK failure translation

    private async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> work, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(TotalBudget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new BillingException(504, "Billing did not answer within the time budget.");
        }
    }

    // Case A operation: typed error. `reason` reads the typed body.
    private async Task<T> CallA<T, TError>(Func<Task<T>> call, Func<TError, string?> reason) where TError : ApiError
    {
        try
        {
            return await call();
        }
        catch (ApiException<TError> ex)
        {
            string? why = null;
            try { why = reason(ex.Error); } catch (Exception) { /* fall through to the generic text */ }
            if (why == null && ex.Error.TryGetRawError(out var raw)) why = Trim(raw.ReadAsString());
            throw Refused((int)ex.StatusCode, why, ex);
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw Translate(ex);
        }
    }

    // Case B operation: RawError.
    private async Task<T> CallB<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ApiException<RawError> ex)
        {
            throw Refused((int)ex.StatusCode, Trim(ex.Error.ReadAsString()), ex);
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw Translate(ex);
        }
    }

    private static string? Trim(string? s) => string.IsNullOrWhiteSpace(s) ? null : (s.Length > 300 ? s[..300] : s);

    private Exception Refused(int status, string? why, Exception ex)
    {
        _logger.LogWarning("Maxio refused a call with HTTP {Status}: {Reason}", status, why);
        if (status >= 500)
            return new UnknownOutcomeException($"Maxio failed with HTTP {status}.", ex);
        return new MaxioRefusalException(status, why ?? $"Maxio refused the request (HTTP {status}).", ex);
    }

    private Exception Translate(Exception ex)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde:
                var s = (int)rde.StatusCode;
                if (s >= 400 && s < 500) return new MaxioRefusalException(s, $"Maxio refused the request (HTTP {s}).", ex);
                _logger.LogError(ex, "Maxio returned a response that could not be processed");
                return new UnknownOutcomeException("Maxio returned a response that could not be processed.", ex);
            case ApiException api:
                return Refused((int)api.StatusCode, null, ex);
            case SdkTimeoutException:
                _logger.LogError(ex, "Maxio call timed out");
                return new UnknownOutcomeException("Maxio did not answer in time.", ex);
            case SdkConnectionException:
                _logger.LogError(ex, "Maxio unreachable");
                return new UnknownOutcomeException("Maxio is unreachable.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials missing or rejected");
                return new BillingException(502, "Billing credentials are not usable.", ex);
            default:
                return new BillingException(502, "Billing failed.", ex);
        }
    }

    private static string? ErrorList(IReadOnlyList<string>? l) => l is { Count: > 0 } ? Trim(string.Join("; ", l)) : null;

    /// <summary>
    /// A write whose connection may fail after Maxio acted: re-read by the reference we sent and answer with what
    /// was found; when nothing confirms it the outcome stays unknown (502), never a plain failure.
    /// </summary>
    private async Task<T> Settle<T>(Func<Task<T>> write, Func<Task<T?>> reread, string what) where T : class
    {
        try
        {
            return await write();
        }
        catch (UnknownOutcomeException ex)
        {
            T? found = null;
            try { found = await reread(); } catch (BillingException) { /* still unknown */ }
            if (found != null) return found;
            throw new UnknownOutcomeException($"The outcome of {what} could not be confirmed. Check before retrying.", ex);
        }
    }

    // ------------------------------------------------------------------ claims (duplicate prevention)

    private async Task<string> Claim(string key, string busyMessage, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var claim = new BillingClaim { Key = key, CreatedAt = DateTimeOffset.UtcNow };
            _db.BillingClaims.Add(claim);
            try
            {
                await _db.SaveChangesAsync(ct);
                return key;
            }
            catch (DbUpdateException)
            {
                _db.Entry(claim).State = EntityState.Detached;
                var existing = await _db.BillingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
                if (existing != null && attempt == 0 && DateTimeOffset.UtcNow - existing.CreatedAt > StaleClaim)
                {
                    await Release(key); // a claim nobody released (crashed request): expire it
                    continue;
                }
                throw new BillingException(409, busyMessage);
            }
        }
    }

    private async Task Release(string key)
    {
        try
        {
            var row = await _db.BillingClaims.FirstOrDefaultAsync(c => c.Key == key);
            if (row != null)
            {
                _db.BillingClaims.Remove(row);
                await _db.SaveChangesAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not release billing claim {Key}", key);
        }
    }

    // ------------------------------------------------------------------ plans

    public Task<ListPlansResponse> ListPlansAsync(CancellationToken ct) => Bounded(t => PlansAsync(t), ct);

    private async Task<ListPlansResponse> PlansAsync(CancellationToken ct)
    {
        var brands = await _brands.ListAsync(ct);
        var result = new ListPlansResponse();
        for (var page = 1; ; page++)
        {
            if (page > MaxPlanPages) { result.Truncated = true; break; }
            var products = await CallB(() => _maxio.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PerPage }, cancellationToken: ct));
            if (products.Count == 0) break;
            foreach (var p in products.Select(x => x.Product))
            {
                if (p == null || p.Id == null || string.IsNullOrEmpty(p.Handle)) continue;
                if (p.ArchivedAt != null || p.RequireCreditCard == true) continue; // not subscribable without card details
                result.Plans.Add(ToPlan(p, brands));
            }
            if (products.Count < PerPage) break;
        }
        return result;
    }

    private static PlanDto ToPlan(Product p, IReadOnlyList<CatalogBrand> brands)
    {
        int? brandId = null;
        string? brandName = null;
        var fh = p.ProductFamily?.Handle;
        if (fh != null && fh.StartsWith(BrandFamilyPrefix, StringComparison.Ordinal)
            && int.TryParse(fh[BrandFamilyPrefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var id))
        {
            var b = brands.FirstOrDefault(x => x.Id == id);
            if (b != null) { brandId = b.Id; brandName = b.Brand; }
        }
        return new PlanDto
        {
            Id = p.Id!.Value,
            Handle = p.Handle!,
            Name = p.Name ?? p.Handle!,
            MonthlyPrice = (p.PriceInCents ?? 0) / 100m,
            BrandId = brandId,
            Brand = brandName
        };
    }

    private async Task<PlanDto> RequireOfferedPlanByHandle(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "planHandle is required.");
        var plans = await PlansAsync(ct);
        var plan = plans.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (plan == null)
            throw new BillingException(404, $"'{handle}' is not a plan you can subscribe to.");
        return plan;
    }

    // ------------------------------------------------------------------ subscriptions

    private async Task<Subscription> ReadSub(int id, CancellationToken ct)
    {
        var r = await CallB(() => _maxio.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return r.Subscription ?? throw new BillingException(404, "Subscription not found.");
    }

    /// <summary>The subscription, only when it belongs to the caller (else 404, so ids are not revealed).</summary>
    private async Task<Subscription> ReadOwned(string shopper, int id, CancellationToken ct)
    {
        Subscription sub;
        try
        {
            sub = await ReadSub(id, ct);
        }
        catch (MaxioRefusalException ex) when (ex.MaxioStatus == 404)
        {
            throw new BillingException(404, "Subscription not found.");
        }
        if (!string.Equals(sub.Customer?.Reference, shopper, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        Id = s.Id ?? 0,
        State = s.State?.Value,
        PlanId = s.Product?.Id,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        NextBillingAt = s.CurrentPeriodEndsAt
    };

    private async Task<Customer?> FindCustomer(string reference, CancellationToken ct)
    {
        try
        {
            return (await CallB(() => _maxio.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct))).Customer;
        }
        catch (MaxioRefusalException ex) when (ex.MaxioStatus == 404) { return null; }
    }

    /// <summary>The Maxio customer for the shopper; created when missing (claim, then create, settled by re-read).</summary>
    private async Task EnsureCustomer(string shopper, CancellationToken ct)
    {
        if (await FindCustomer(shopper, ct) != null) return;

        var user = await _users.FindByNameAsync(shopper);
        if (string.IsNullOrWhiteSpace(user?.Email))
            throw new BillingException(422, "Your profile has no email address, which billing requires.");

        string key;
        try
        {
            key = await Claim($"cust:{shopper}", "Your billing profile is being created; try again.", ct);
        }
        catch (BillingException)
        {
            if (await FindCustomer(shopper, ct) != null) return; // another request just made it
            throw;
        }

        try
        {
            await Settle<CustomerResponse>(
                () => CallA<CustomerResponse, CreateCustomerError>(() => _maxio.Customers.CreateCustomer(
                    new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer
                            {
                                FirstName = shopper,
                                LastName = shopper,
                                Email = user.Email!,
                                Reference = shopper
                            }
                        }
                    }, cancellationToken: ct), e => null),
                async () => { var c = await FindCustomer(shopper, ct); return c == null ? null : new CustomerResponse { Customer = c }; },
                "creating your billing profile");
        }
        catch (MaxioRefusalException)
        {
            // Refusal remedy: the customer reference already exists (made by another request) -> re-read it.
            if (await FindCustomer(shopper, ct) == null) throw;
        }
        finally
        {
            await Release(key);
        }
    }

    public Task<SubscriptionDto> SubscribeAsync(string shopper, string? planHandle, CancellationToken ct)
        => Bounded(t => SubscribeCoreAsync(shopper, planHandle, t), ct);

    private async Task<SubscriptionDto> SubscribeCoreAsync(string shopper, string? planHandle, CancellationToken ct)
    {
        var plan = await RequireOfferedPlanByHandle(planHandle, ct);

        var key = await Claim($"sub:{shopper}:{plan.Handle}", $"A subscription to '{plan.Handle}' is already being created.", ct);
        try
        {
            await EnsureCustomer(shopper, ct);

            var site = (await CallB(() => _maxio.Sites.ReadSite(cancellationToken: ct))).Site;
            var method = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            var reference = "eshop-" + Guid.NewGuid().ToString("N");

            Task<SubscriptionResponse> Create() => CallA<SubscriptionResponse, CreateSubscriptionError>(
                () => _maxio.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerReference = shopper,
                            Reference = reference,
                            PaymentCollectionMethod = method
                        }
                    }
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var l) ? ErrorList(l.Errors) : null);

            async Task<SubscriptionResponse?> Find()
            {
                try
                {
                    var f = await CallA<SubscriptionResponse, FindSubscriptionError>(() => _maxio.Subscriptions.FindSubscription(
                        new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct), e => null);
                    return f.Subscription == null ? null : f;
                }
                catch (MaxioRefusalException ex) when (ex.MaxioStatus == 404) { return null; }
            }

            SubscriptionResponse created;
            try
            {
                created = await Settle(Create, Find, "creating the subscription");
            }
            catch (MaxioRefusalException ex) when (ex.MaxioStatus == 422)
            {
                // Refusal remedy: the customer it depends on is missing -> create it, then send once more.
                if (await FindCustomer(shopper, ct) != null) throw;
                await EnsureCustomer(shopper, ct);
                created = await Settle(Create, Find, "creating the subscription");
            }

            var sub = created.Subscription ?? throw new UnknownOutcomeException("Maxio did not return the subscription.");
            _logger.LogInformation("Created subscription {Id} on plan {Plan}", sub.Id, plan.Handle);
            return ToDto(sub);
        }
        finally
        {
            await Release(key);
        }
    }

    public Task<SubscriptionDto> GetSubscriptionAsync(string shopper, int id, CancellationToken ct)
        => Bounded(async t =>
        {
            var sub = await ReadOwned(shopper, id, t);
            var dto = ToDto(sub);
            dto.Paid = await IsPaid(sub, t);
            return dto;
        }, ct);

    /// <summary>Paid = nothing owed: zero balance and, on invoicing sites, no open invoice with an amount due.</summary>
    private async Task<bool> IsPaid(Subscription sub, CancellationToken ct)
    {
        if ((sub.BalanceInCents ?? 0) != 0) return false;

        var site = (await CallB(() => _maxio.Sites.ReadSite(cancellationToken: ct))).Site;
        if (site?.RelationshipInvoicingEnabled != true) return true;

        for (var page = 1; ; page++)
        {
            if (page > MaxInvoicePages)
                throw new BillingException(502, "Too many invoices to tell whether the subscription is paid.");
            var invoices = (await CallB(() => _maxio.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = sub.Id,
                Status = InvoiceStatus.Open,
                Page = page,
                PerPage = PerPage
            }, cancellationToken: ct))).Invoices;
            foreach (var inv in invoices)
            {
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0)
                    return false;
            }
            if (invoices.Count < PerPage) return true;
        }
    }

    private static bool IsActive(Subscription s) => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing;

    /// <summary>
    /// A state change: a refusal (422) that finds the subscription already in the asked state answers with it.
    /// </summary>
    private async Task<Subscription> Transition(int id, Func<Task<SubscriptionResponse>> op, Func<Subscription, bool> reached,
        string what, CancellationToken ct)
    {
        try
        {
            var r = await Settle(op, async () =>
            {
                var s = await ReadSub(id, ct);
                return reached(s) ? new SubscriptionResponse { Subscription = s } : null;
            }, what);
            return r.Subscription ?? await ReadSub(id, ct);
        }
        catch (MaxioRefusalException ex) when (ex.MaxioStatus == 422)
        {
            var s = await ReadSub(id, ct);
            if (reached(s)) return s;
            throw;
        }
    }

    public Task<SubscriptionDto> PauseAsync(string shopper, int id, CancellationToken ct) => Bounded(async t =>
    {
        await ReadOwned(shopper, id, t);
        var s = await Transition(id,
            () => CallA<SubscriptionResponse, PauseSubscriptionError>(
                () => _maxio.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
                e => e.TryGetErrorListResponse1(out var l) ? ErrorList(l.Errors) : null),
            x => x.State == SubscriptionState.OnHold, "pausing the subscription", t);
        return ToDto(s);
    }, ct);

    public Task<SubscriptionDto> ResumeAsync(string shopper, int id, CancellationToken ct) => Bounded(async t =>
    {
        await ReadOwned(shopper, id, t);
        var s = await Transition(id, () => ResumeCall(id, t), IsActive, "resuming the subscription", t);
        return ToDto(s);
    }, ct);

    private Task<SubscriptionResponse> ResumeCall(int id, CancellationToken ct)
        => CallA<SubscriptionResponse, ResumeSubscriptionError>(
            () => _maxio.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? ErrorList(l.Errors) : null);

    public Task<SubscriptionDto> CancelAsync(string shopper, int id, CancellationToken ct) => Bounded(async t =>
    {
        await ReadOwned(shopper, id, t);
        var s = await Transition(id,
            () => CallA<SubscriptionResponse, CancelSubscriptionError>(
                () => _maxio.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
                {
                    SubscriptionId = id,
                    Body = new CancellationRequest { Subscription = new CancellationOptions() }
                }, cancellationToken: t),
                e => e.TryGetCancelSubscriptionErrorResponse(out var r) && r.TryGetErrorListResponse1(out var l) ? ErrorList(l.Errors) : null),
            x => x.State == SubscriptionState.Canceled, "cancelling the subscription", t);
        return ToDto(s);
    }, ct);

    public Task<SubscriptionDto> RestartAsync(string shopper, int id, CancellationToken ct) => Bounded(async t =>
    {
        var current = await ReadOwned(shopper, id, t);
        if (current.State != SubscriptionState.Canceled)
            throw new BillingException(409, $"Only a cancelled subscription can be restarted (this one is {current.State?.Value}).");
        var s = await Transition(id, () => ReactivateCall(id, t), IsActive, "restarting the subscription", t);
        return ToDto(s);
    }, ct);

    private Task<SubscriptionResponse> ReactivateCall(int id, CancellationToken ct)
        => CallA<SubscriptionResponse, ReactivateSubscriptionError>(
            () => _maxio.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest { SubscriptionId = id }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? ErrorList(l.Errors) : null);

    public Task<SubscriptionDto> SwitchPlanAsync(string shopper, int id, string? planHandle, CancellationToken ct) => Bounded(async t =>
    {
        var plan = await RequireOfferedPlanByHandle(planHandle, t);
        var current = await ReadOwned(shopper, id, t);

        bool OnTarget(Subscription s) => IsActive(s) && string.Equals(s.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase);
        if (OnTarget(current)) return ToDto(current);

        Task<SubscriptionResponse> Migrate() => CallA<SubscriptionResponse, MigrateSubscriptionProductError>(
            () => _maxio.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest
                {
                    Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle, PreservePeriod = true }
                }
            }, cancellationToken: t),
            e => e.TryGetErrorListResponse1(out var l) ? ErrorList(l.Errors) : null);

        async Task<SubscriptionResponse?> Reread()
        {
            var s = await ReadSub(id, t);
            return OnTarget(s) ? new SubscriptionResponse { Subscription = s } : null;
        }

        SubscriptionResponse done;
        try
        {
            done = await Settle(Migrate, Reread, "switching the plan");
        }
        catch (MaxioRefusalException ex) when (ex.MaxioStatus == 422)
        {
            var s = await ReadSub(id, t);
            if (OnTarget(s)) return ToDto(s);

            // Refusal remedy: migrating needs an active subscription -> bring it back, then migrate once more.
            if (s.State == SubscriptionState.OnHold)
                await Transition(id, () => ResumeCall(id, t), IsActive, "resuming the subscription", t);
            else if (s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Unpaid || s.State == SubscriptionState.TrialEnded)
                await Transition(id, () => ReactivateCall(id, t), IsActive, "restarting the subscription", t);
            else
                throw;

            done = await Settle(Migrate, Reread, "switching the plan");
        }
        var result = done.Subscription ?? await ReadSub(id, t);
        return ToDto(result);
    }, ct);

    // ------------------------------------------------------------------ usage for a day

    public Task<UsageResponse> UsageAsync(string shopper, int id, string? date, CancellationToken ct) => Bounded(async t =>
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be given as YYYY-MM-DD.");

        var sub = await ReadOwned(shopper, id, t);
        var offset = sub.CreatedAt?.Offset ?? TimeSpan.Zero;
        var start = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), offset);
        var next = start.AddDays(1);

        var response = new UsageResponse { SubscriptionId = id, Date = date! };
        var components = await CallB(() => _maxio.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t));

        foreach (var c in components.Select(x => x.Component))
        {
            if (c?.ComponentId == null || c.ArchivedAt != null || c.Kind != ComponentKind.MeteredComponent) continue;
            var dto = new ComponentUsageDto { ComponentId = c.ComponentId.Value, Name = c.Name, UnitName = c.UnitName };
            decimal total = 0;
            for (var page = 1; ; page++)
            {
                if (page > MaxUsagePages) { dto.Truncated = true; break; }
                var usages = await CallB(() => _maxio.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = c.ComponentId.Value,
                    SinceDate = start,
                    UntilDate = next,
                    Page = page,
                    PerPage = PerPage
                }, cancellationToken: t));
                if (usages.Count == 0) break;
                foreach (var u in usages.Select(x => x.Usage))
                {
                    if (u?.CreatedAt == null || u.CreatedAt < start || u.CreatedAt >= next) continue;
                    var q = QuantityText(u.Quantity);
                    if (decimal.TryParse(q, NumberStyles.Number, CultureInfo.InvariantCulture, out var n)) total += n;
                    dto.Entries.Add(new UsageEntryDto { Id = u.Id, Quantity = q, Memo = u.Memo, CreatedAt = u.CreatedAt });
                }
                if (usages.Count < PerPage) break;
            }
            dto.TotalQuantity = total;
            response.Components.Add(dto);
        }
        return response;
    }, ct);

    private static string? QuantityText(MaxioAdvancedBilling.Models.AnyOf.Quantity1? q)
    {
        if (q == null) return null;
        if (q.TryGetInt(out var i)) return i.ToString(CultureInfo.InvariantCulture);
        if (q.TryGetString(out var s)) return s;
        return null;
    }

    // ------------------------------------------------------------------ staff: plans

    private static string Slug(string name)
    {
        var s = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return s.Length > 60 ? s[..60].Trim('-') : s;
    }

    public Task<PlanDto> CreatePlanAsync(CreatePlanRequest request, CancellationToken ct) => Bounded(async t =>
    {
        if (string.IsNullOrWhiteSpace(request.Name)) throw new BillingException(400, "name is required.");
        if (request.MonthlyPrice is null or <= 0) throw new BillingException(400, "monthlyPrice must be greater than zero.");
        if (decimal.Round(request.MonthlyPrice.Value, 2) != request.MonthlyPrice.Value)
            throw new BillingException(400, "monthlyPrice can have at most two decimals.");
        if (string.IsNullOrWhiteSpace(request.Brand)) throw new BillingException(400, "brand is required.");
        var handle = Slug(request.Name);
        if (handle.Length == 0) throw new BillingException(400, "name must contain letters or digits.");

        var brands = await _brands.ListAsync(t);
        var brand = brands.FirstOrDefault(b => string.Equals(b.Brand, request.Brand.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? (int.TryParse(request.Brand.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var bid) ? brands.FirstOrDefault(b => b.Id == bid) : null);
        if (brand == null)
            throw new BillingException(422, $"'{request.Brand}' is not a brand of the catalog.");

        var key = await Claim($"plan:{handle}", $"A plan '{handle}' is already being created.", t);
        try
        {
            if (await FindProduct(handle, t) != null)
                throw new BillingException(409, $"A plan with handle '{handle}' already exists.");

            var familyId = await EnsureFamily(brand, t);

            var created = await Settle<ProductResponse>(
                () => CallA<ProductResponse, CreateProductError>(() => _maxio.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = request.Name.Trim(),
                            Description = request.Name.Trim(),
                            Handle = handle,
                            PriceInCents = (long)(request.MonthlyPrice.Value * 100m),
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false // subscribers sign up without card details
                        }
                    }
                }, cancellationToken: t), e => e.TryGetErrorListResponse1(out var l) ? ErrorList(l.Errors) : null),
                async () => { var p = await FindProduct(handle, t); return p == null ? null : new ProductResponse { Product = p }; },
                "creating the plan");
            var product = created.Product;
            _logger.LogInformation("Created plan {Handle} ({Id})", handle, product.Id);
            return ToPlan(product, brands);
        }
        finally
        {
            await Release(key);
        }
    }, ct);

    private async Task<Product?> FindProduct(string handle, CancellationToken ct)
    {
        try
        {
            return (await CallB(() => _maxio.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct))).Product;
        }
        catch (MaxioRefusalException ex) when (ex.MaxioStatus == 404) { return null; }
    }

    private async Task<ProductFamily?> FindFamily(string handle, CancellationToken ct)
    {
        var families = await CallB(() => _maxio.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
        return families.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Id != null && string.Equals(f.Handle, handle, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<int> EnsureFamily(CatalogBrand brand, CancellationToken ct)
    {
        var handle = BrandFamilyPrefix + brand.Id.ToString(CultureInfo.InvariantCulture);
        var existing = await FindFamily(handle, ct);
        if (existing != null) return existing.Id!.Value;

        try
        {
            var r = await Settle<ProductFamilyResponse>(
                () => CallA<ProductFamilyResponse, CreateProductFamilyError>(() => _maxio.ProductFamilies.CreateProductFamily(
                    new CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest
                        {
                            ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle }
                        }
                    }, cancellationToken: ct), e => e.TryGetErrorListResponse1(out var l) ? ErrorList(l.Errors) : null),
                async () => { var f = await FindFamily(handle, ct); return f == null ? null : new ProductFamilyResponse { ProductFamily = f }; },
                "creating the brand's product family");
            if (r.ProductFamily?.Id != null) return r.ProductFamily.Id.Value;
        }
        catch (MaxioRefusalException ex) when (ex.MaxioStatus == 422)
        {
            // Refusal remedy: the family handle is taken (made by another request) -> use the existing one.
            var f = await FindFamily(handle, ct);
            if (f?.Id != null) return f.Id.Value;
            throw;
        }
        throw new UnknownOutcomeException("Maxio did not return the product family.");
    }

    // ------------------------------------------------------------------ staff: currency prices

    public Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, CurrencyPriceRequest request, CancellationToken ct) => Bounded(async t =>
    {
        var currency = request.Currency?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(currency) || !Regex.IsMatch(currency, "^[A-Z]{3}$"))
            throw new BillingException(400, "currency must be a three-letter code.");
        if (request.Price is null or <= 0) throw new BillingException(400, "price must be greater than zero.");
        var price = request.Price.Value;
        if (decimal.Round(price, 2) != price) throw new BillingException(400, "price can have at most two decimals.");

        var plans = await PlansAsync(t);
        if (plans.Plans.All(p => p.Id != planId)) throw new BillingException(404, "Plan not found.");

        var site = (await CallB(() => _maxio.Sites.ReadSite(cancellationToken: t))).Site;
        // The site lists the currencies it has enabled; when it lists some, the currency must be one of them
        // (when it lists none, Maxio itself decides and its reason is passed on).
        var allowed = site?.NonPrimaryCurrencies ?? new List<string>();
        if (allowed.Count > 0 && !allowed.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(422, $"Currency {currency} is not enabled on the billing site; allowed: {string.Join(", ", allowed)}.");

        var product = (await CallB(() => _maxio.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: t))).Product;
        var ppId = product.DefaultProductPricePointId ?? throw new BillingException(422, "The plan has no default price point.");

        var key = await Claim($"cur:{planId}:{currency}", "A price for this plan and currency is already being set.", t);
        try
        {
            async Task<ProductPricePoint> ReadPp() => (await CallB(() => _maxio.ProductPricePoints.ReadProductPricePoint(
                new ReadProductPricePointRequest { ProductId = planId, PricePointId = ppId, CurrencyPrices = true }, cancellationToken: t))).PricePoint;

            static CurrencyPrice? Find(ProductPricePoint pp, string cur) =>
                pp.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, cur, StringComparison.OrdinalIgnoreCase));

            var pp = await ReadPp();
            if ((pp.TrialPriceInCents ?? 0) > 0 || (pp.InitialChargeInCents ?? 0) > 0)
                throw new BillingException(422, "The plan has trial or setup pricing, which currency pricing here does not support.");

            bool Matches(ProductPricePoint p) => Find(p, currency) is { Price: { } v } && (decimal)v == price;

            Task<CurrencyPricesResponse> Update(int id) => CallA<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
                () => _maxio.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = ppId,
                    Body = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = id, Price = (double)price } }
                    }
                }, cancellationToken: t), e => ErrMap(e.TryGetErrorArrayMapResponse1(out var m) ? m.Errors : null));

            async Task<CurrencyPricesResponse?> RereadMatches()
            {
                var p = await ReadPp();
                return Matches(p) ? new CurrencyPricesResponse { CurrencyPrices = p.CurrencyPrices! } : null;
            }

            var existing = Find(pp, currency);
            if (existing?.Id != null)
            {
                await Settle(() => Update(existing.Id.Value), RereadMatches, "updating the currency price");
            }
            else
            {
                await Settle(() => CallA<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                    () => _maxio.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = ppId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = new[]
                            {
                                // the SDK types the create price as an integer of unknown unit: it is read back below and corrected
                                new CreateProductCurrencyPrice { Currency = currency, Price = (int)(price * 100m), Role = CurrencyPriceRole.Baseline }
                            }
                        }
                    }, cancellationToken: t), e => ErrMap(e.TryGetErrorArrayMapResponse1(out var m) ? m.Errors : null)),
                    async () => { var p = await ReadPp(); return Find(p, currency) != null ? new CurrencyPricesResponse { CurrencyPrices = p.CurrencyPrices! } : null; },
                    "setting the currency price");
            }

            var after = await ReadPp();
            if (!Matches(after))
            {
                var made = Find(after, currency);
                if (made?.Id == null) throw new BillingException(502, "Maxio did not store the currency price.");
                await Settle(() => Update(made.Id.Value), RereadMatches, "correcting the currency price");
                after = await ReadPp();
                if (!Matches(after)) throw new BillingException(502, "Maxio stored a different currency price than requested.");
            }
            return new CurrencyPriceDto { PlanId = planId, Currency = currency, Price = price };
        }
        finally
        {
            await Release(key);
        }
    }, ct);

    private static string? ErrMap(IReadOnlyDictionary<string, System.Text.Json.JsonElement>? m)
        => m is { Count: > 0 } ? Trim(string.Join("; ", m.Select(kv => $"{kv.Key}: {kv.Value}"))) : null;

    // ------------------------------------------------------------------ staff: next billing date

    public Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct) => Bounded(async t =>
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be given as YYYY-MM-DD.");

        Subscription sub;
        try { sub = await ReadSub(id, t); }
        catch (MaxioRefusalException ex) when (ex.MaxioStatus == 404) { throw new BillingException(404, "Subscription not found."); }

        var offset = sub.CreatedAt?.Offset ?? TimeSpan.Zero;
        var target = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
        if (target <= DateTimeOffset.UtcNow)
            throw new BillingException(422, "The next billing date must be in the future.");
        if (!(IsActive(sub) || sub.State == SubscriptionState.PastDue))
            throw new BillingException(409, $"A {sub.State?.Value} subscription is not billed, so it has no billing date to set.");
        if (!string.IsNullOrEmpty(sub.SnapDay))
            throw new BillingException(409, "The subscription uses calendar billing (snap day); its billing date cannot be set directly.");

        bool Reached(Subscription s) => s.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.ToOffset(offset).DateTime) == day;

        await Settle<SubscriptionResponse>(
            () => CallA<SubscriptionResponse, UpdateSubscriptionError>(() => _maxio.Subscriptions.UpdateSubscription(
                new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
                }, cancellationToken: t), e => e.TryGetErrorListResponse1(out var l) ? ErrorList(l.Errors) : null),
            async () => { var s = await ReadSub(id, t); return Reached(s) ? new SubscriptionResponse { Subscription = s } : null; },
            "setting the next billing date");

        // The update response carries no next-billing field: confirm by reading the subscription back.
        var after = await ReadSub(id, t);
        if (!Reached(after))
            throw new BillingException(502, "Maxio accepted the change but the subscription does not show the new billing date.");
        _logger.LogInformation("Set next billing date of subscription {Id}", id);
        return ToDto(after);
    }, ct);
}
