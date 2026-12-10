using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing on top of Maxio (system of record). Shop-side state is limited to ownership
/// (which user owns which Maxio subscription) and duplicate-prevention claims.
/// </summary>
public class BillingService
{
    private static readonly Regex BrandFamilyHandle = new(@"^catalog-brand-(\d+)$", RegexOptions.Compiled);
    private const int PageSize = 200;
    private const int MaxPages = 50;
    private static readonly TimeSpan ShortBudget = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan LongBudget = TimeSpan.FromSeconds(90);

    private readonly MaxioAdvancedBillingClient _maxio;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _log;

    public BillingService(MaxioAdvancedBillingClient maxio, CatalogContext db, UserManager<ApplicationUser> users, ILogger<BillingService> log)
    {
        _maxio = maxio;
        _db = db;
        _users = users;
        _log = log;
    }

    // ---------------------------------------------------------------- error boundary

    private static string? Join(IReadOnlyList<string>? errors) => errors is { Count: > 0 } ? string.Join("; ", errors) : null;

    /// <summary>The store refused a second claim for the same key (SQL Server raises DbUpdateException, the in-memory provider ArgumentException/InvalidOperationException).</summary>
    private static bool IsClaimConflict(Exception ex) => ex is DbUpdateException or InvalidOperationException or ArgumentException;

    private static string? Errs(ErrorListResponse1? l) => Join(l?.Errors);

    private static BillingException Translate(System.Net.HttpStatusCode status, string? reason)
    {
        var code = (int)status;
        return code switch
        {
            404 => new BillingException(404, reason ?? "The billing system does not know this item."),
            400 or 409 or 422 => new BillingException(422, reason ?? $"The billing system refused the request (HTTP {code})."),
            _ => new BillingException(502, $"The billing system could not process the request (HTTP {code}).")
        };
    }

    /// <summary>
    /// The single SDK error boundary: every Maxio call goes through here. <paramref name="settle"/> is for writes: when the
    /// connection fails after Maxio may have acted, it re-reads state and returns the result if the write landed.
    /// </summary>
    private async Task<T> Run<T, TError>(Func<Task<T>> call, Func<TError, string?>? reason = null, Func<Task<T?>>? settle = null) where T : class
    {
        try
        {
            return await call();
        }
        catch (ApiException<TError> ex)
        {
            if ((int)ex.StatusCode is 401 or 403)
            {
                _log.LogError("Maxio rejected the app's credentials (HTTP {Status})", (int)ex.StatusCode);
                throw new BillingException(502, "The billing system rejected this application's credentials.", false, ex);
            }
            var text = reason?.Invoke(ex.Error);
            _log.LogWarning("Maxio refused {Method} with HTTP {Status}: {Reason}", ex.Method, (int)ex.StatusCode, text);
            throw Translate(ex.StatusCode, text);
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            _log.LogError(ex, "Unreadable Maxio response (HTTP {Status})", status);
            if (status is >= 200 and < 300)
                throw new BillingException(502, "The billing system answered with a response that could not be read; the outcome is unknown.", true, ex);
            throw Translate(ex.StatusCode, null);
        }
        catch (ApiException ex)
        {
            _log.LogWarning("Maxio error {Method} HTTP {Status}", ex.Method, (int)ex.StatusCode);
            throw Translate(ex.StatusCode, null);
        }
        catch (SdkConnectionException ex)
        {
            _log.LogError(ex, "Maxio unreachable or timed out");
            if (settle is not null)
            {
                T? settled = null;
                try { settled = await settle(); }
                catch (BillingException) { throw; }
                catch (Exception e) { _log.LogError(e, "Could not settle the unknown outcome"); }
                if (settled is not null) return settled;
            }
            throw new BillingException(ex is SdkTimeoutException ? 504 : 502,
                settle is null
                    ? "The billing system did not answer."
                    : "The billing system did not answer and the outcome of the request is unknown; check the subscription before retrying.",
                settle is not null, ex);
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "Maxio credentials are missing or unusable");
            throw new BillingException(502, "The billing system credentials are not usable.", false, ex);
        }
    }

    private static CancellationTokenSource Budget(CancellationToken ct, TimeSpan span)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(span);
        return cts;
    }

    // ---------------------------------------------------------------- plans

    private sealed record Offered(Product Product, int BrandId, string BrandName);

    /// <summary>The plans this shop offers: non-archived products in a "catalog-brand-{id}" family whose brand exists.</summary>
    private async Task<(List<Offered> Plans, bool Truncated)> OfferedPlans(CancellationToken ct)
    {
        var brands = await _db.CatalogBrands.AsNoTracking().ToListAsync(ct);
        var families = await Run<IReadOnlyList<ProductFamilyResponse>, RawError>(
            () => _maxio.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));

        var result = new List<Offered>();
        var truncated = false;
        foreach (var fam in families.Select(f => f.ProductFamily).Where(f => f?.Id is not null && f.Handle is not null && f.ArchivedAt is null))
        {
            var m = BrandFamilyHandle.Match(fam!.Handle!);
            if (!m.Success) continue;
            var brandId = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            var brand = brands.FirstOrDefault(b => b.Id == brandId);
            if (brand is null) continue;

            var page = 1;
            while (true)
            {
                var current = page;
                var products = await Run<IReadOnlyList<ProductResponse>, ListProductsForProductFamilyError>(
                    () => _maxio.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = fam.Id!.Value.ToString(CultureInfo.InvariantCulture),
                        Page = current,
                        PerPage = PageSize,
                    }, cancellationToken: ct));
                foreach (var p in products.Select(x => x.Product).Where(p => p.ArchivedAt is null && p.Handle is not null && p.Id is not null))
                    result.Add(new Offered(p, brand.Id, brand.Brand));
                if (products.Count < PageSize) break;
                if (++page > MaxPages) { truncated = true; break; }
            }
        }
        return (result, truncated);
    }

    private static PlanDto ToDto(Product p, int brandId, string brandName) =>
        new(p.Id ?? 0, p.Handle ?? "", p.Name ?? "", p.PriceInCents ?? 0, (p.PriceInCents ?? 0) / 100m,
            p.Interval, p.IntervalUnit?.Value, brandId, brandName);

    public async Task<ListPlansResponse> ListPlans(CancellationToken ct)
    {
        using var cts = Budget(ct, LongBudget);
        var (plans, truncated) = await OfferedPlans(cts.Token);
        return new ListPlansResponse(
            plans.Select(o => ToDto(o.Product, o.BrandId, o.BrandName)).OrderBy(p => p.BrandName).ThenBy(p => p.Name).ToList(),
            truncated);
    }

    // ---------------------------------------------------------------- ownership & mapping

    private async Task<SubscriptionOwnership> Owned(string user, int subscriptionId, CancellationToken ct)
    {
        var o = await _db.SubscriptionOwnerships.AsNoTracking()
            .FirstOrDefaultAsync(x => x.MaxioSubscriptionId == subscriptionId && x.UserName == user, ct);
        return o ?? throw new BillingException(404, "Subscription not found.");
    }

    private async Task<Subscription> ReadSub(int id, CancellationToken ct, int? ownerCustomerId = null)
    {
        var r = await Run<SubscriptionResponse, RawError>(
            () => _maxio.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        var s = r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
        if (ownerCustomerId is not null && s.Customer?.Id is int cid && cid != ownerCustomerId)
            throw new BillingException(404, "Subscription not found.");
        return s;
    }

    private static SubscriptionDto ToDto(Subscription s, string? fallbackHandle = null)
    {
        if (s.BalanceInCents is null)
            throw new BillingException(502, "The billing system did not report the subscription balance, so it cannot be said whether it is paid.");
        return new SubscriptionDto(
            s.Id ?? 0, s.Product?.Handle ?? fallbackHandle, s.Product?.Name, s.State?.Value,
            Paid: s.BalanceInCents <= 0, BalanceInCents: s.BalanceInCents.Value,
            s.CurrentPeriodEndsAt, s.NextAssessmentAt, s.CanceledAt);
    }

    private static string StateText(Subscription s) => s.State?.Value ?? "unknown";

    private async Task<SubscriptionResponse?> SettledIf(int id, CancellationToken ct, Func<Subscription, bool> landed)
    {
        var again = await ReadSub(id, ct);
        return landed(again) ? new SubscriptionResponse { Subscription = again } : null;
    }

    public async Task<SubscriptionDto> Get(string user, int id, CancellationToken ct)
    {
        using var cts = Budget(ct, ShortBudget);
        var o = await Owned(user, id, cts.Token);
        return ToDto(await ReadSub(id, cts.Token, o.CustomerId), o.PlanHandle);
    }

    // ---------------------------------------------------------------- subscribe

    private async Task<int> EnsureCustomer(string user, CancellationToken ct)
    {
        var link = await _db.MaxioCustomerLinks.FirstOrDefaultAsync(l => l.UserName == user, ct);
        if (link is null)
        {
            link = new MaxioCustomerLink { UserName = user, CustomerReference = "eshop-user-" + user };
            _db.MaxioCustomerLinks.Add(link);
            try { await _db.SaveChangesAsync(ct); }
            catch (Exception ex) when (IsClaimConflict(ex))
            {
                _db.ChangeTracker.Clear();
                link = await _db.MaxioCustomerLinks.FirstOrDefaultAsync(l => l.UserName == user, ct);
                if (link?.MaxioCustomerId is int existing) return existing;
                throw new BillingException(409, "Your billing profile is being set up by another request; try again shortly.");
            }
        }
        if (link.MaxioCustomerId is int id) return id;

        CustomerResponse? found = null;
        try
        {
            found = await Run<CustomerResponse, RawError>(
                () => _maxio.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = link.CustomerReference }, cancellationToken: ct));
        }
        catch (BillingException e) when (e.StatusCode == 404) { }

        var customerId = found?.Customer?.Id;
        if (customerId is null)
        {
            var identity = await _users.FindByNameAsync(user);
            var email = string.IsNullOrWhiteSpace(identity?.Email) ? user.Replace(' ', '.') + "@eshop.example" : identity!.Email!;
            var created = await Run<CustomerResponse, CreateCustomerError>(
                () => _maxio.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = user, LastName = "Shopper", Email = email, Reference = link.CustomerReference }
                    }
                }, cancellationToken: ct),
                null,
                settle: async () =>
                {
                    try { return await _maxio.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = link.CustomerReference }, cancellationToken: ct); }
                    catch (ApiException<RawError> e) when ((int)e.StatusCode == 404) { return null; }
                });
            customerId = created.Customer?.Id;
        }
        if (customerId is null) throw new BillingException(502, "The billing system returned no customer.");
        link.MaxioCustomerId = customerId;
        await _db.SaveChangesAsync(ct);
        return customerId.Value;
    }

    public async Task<SubscriptionDto> Subscribe(string user, string? planHandle, CancellationToken ct)
    {
        using var cts = Budget(ct, LongBudget);
        ct = cts.Token;
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
        var (plans, _) = await OfferedPlans(ct);
        var plan = plans.FirstOrDefault(p => p.Product.Handle == planHandle.Trim())
            ?? throw new BillingException(400, $"'{planHandle}' is not a plan that can be subscribed to.");
        var handle = plan.Product.Handle!;

        var site = await Run<SiteResponse, RawError>(() => _maxio.Sites.ReadSite(cancellationToken: ct));
        var method = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        var customerId = await EnsureCustomer(user, ct);

        // claim, taken before the SDK call: one live subscription per user per plan
        var claim = new SubscriptionClaim { UserName = user, PlanHandle = handle, Reference = "eshop-sub-" + Guid.NewGuid().ToString("N") };
        _db.SubscriptionClaims.Add(claim);
        try { await _db.SaveChangesAsync(ct); }
        catch (Exception ex) when (IsClaimConflict(ex))
        {
            _db.ChangeTracker.Clear();
            throw new BillingException(409, "You already have a subscription to this plan; restart it instead of subscribing again.");
        }

        SubscriptionResponse created;
        try
        {
            created = await Run<SubscriptionResponse, CreateSubscriptionError>(
                () => _maxio.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method,
                            Reference = claim.Reference,
                        }
                    }
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var l) ? Errs(l) : null,
                settle: async () =>
                {
                    try
                    {
                        return await _maxio.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = claim.Reference }, cancellationToken: ct);
                    }
                    catch (ApiException<FindSubscriptionError> e) when ((int)e.StatusCode == 404)
                    {
                        throw new BillingException(502, "The subscription was not created; you can safely try again.");
                    }
                });
        }
        catch (BillingException e) when (!e.OutcomeUnknown)
        {
            _db.SubscriptionClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }

        var sub = created.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.", true);
        _db.SubscriptionOwnerships.Add(new SubscriptionOwnership { MaxioSubscriptionId = sub.Id!.Value, UserName = user, PlanHandle = handle, CustomerId = customerId });
        claim.MaxioSubscriptionId = sub.Id;
        await _db.SaveChangesAsync(CancellationToken.None);
        _log.LogInformation("User {User} subscribed to {Plan} as Maxio subscription {Id}", user, handle, sub.Id);
        return ToDto(sub, handle);
    }

    // ---------------------------------------------------------------- state changes

    public async Task<SubscriptionDto> Pause(string user, int id, CancellationToken ct)
    {
        using var cts = Budget(ct, ShortBudget); ct = cts.Token;
        var o = await Owned(user, id, ct);
        var cur = await ReadSub(id, ct, o.CustomerId);
        if (cur.State != SubscriptionState.Active && cur.State != SubscriptionState.Trialing)
            throw new BillingException(422, $"A subscription that is {StateText(cur)} cannot be paused.");
        var r = await Run<SubscriptionResponse, PauseSubscriptionError>(
            () => _maxio.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? Errs(l) : null,
            settle: () => SettledIf(id, ct, s => s.State == SubscriptionState.OnHold));
        return ToDto(r.Subscription ?? await ReadSub(id, ct), o.PlanHandle);
    }

    public async Task<SubscriptionDto> Resume(string user, int id, CancellationToken ct)
    {
        using var cts = Budget(ct, ShortBudget); ct = cts.Token;
        var o = await Owned(user, id, ct);
        var cur = await ReadSub(id, ct, o.CustomerId);
        if (cur.State != SubscriptionState.OnHold)
            throw new BillingException(422, $"Only a paused subscription can be resumed; this one is {StateText(cur)}.");
        var r = await Run<SubscriptionResponse, ResumeSubscriptionError>(
            () => _maxio.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? Errs(l) : null,
            settle: () => SettledIf(id, ct, s => s.State != SubscriptionState.OnHold));
        return ToDto(r.Subscription ?? await ReadSub(id, ct), o.PlanHandle);
    }

    public async Task<SubscriptionDto> Cancel(string user, int id, CancellationToken ct)
    {
        using var cts = Budget(ct, ShortBudget); ct = cts.Token;
        var o = await Owned(user, id, ct);
        var cur = await ReadSub(id, ct, o.CustomerId);
        if (cur.State == SubscriptionState.Canceled)
            throw new BillingException(422, "This subscription is already cancelled.");
        var r = await Run<SubscriptionResponse, CancelSubscriptionError>(
            () => _maxio.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            null,
            settle: () => SettledIf(id, ct, s => s.State == SubscriptionState.Canceled));
        return ToDto(r.Subscription ?? await ReadSub(id, ct), o.PlanHandle);
    }

    public async Task<SubscriptionDto> Restart(string user, int id, CancellationToken ct)
    {
        using var cts = Budget(ct, ShortBudget); ct = cts.Token;
        var o = await Owned(user, id, ct);
        var cur = await ReadSub(id, ct, o.CustomerId);
        if (cur.State != SubscriptionState.Canceled)
            throw new BillingException(422, $"Only a cancelled subscription can be restarted; this one is {StateText(cur)}.");
        var r = await Run<SubscriptionResponse, ReactivateSubscriptionError>(
            () => _maxio.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true), PreserveBalance = true },
            }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? Errs(l) : null,
            settle: () => SettledIf(id, ct, s => s.State != SubscriptionState.Canceled));
        return ToDto(r.Subscription ?? await ReadSub(id, ct), o.PlanHandle);
    }

    public async Task<SubscriptionDto> Switch(string user, int id, string? planHandle, CancellationToken ct)
    {
        using var cts = Budget(ct, LongBudget); ct = cts.Token;
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
        var o = await Owned(user, id, ct);
        var (plans, _) = await OfferedPlans(ct);
        var target = plans.FirstOrDefault(p => p.Product.Handle == planHandle.Trim())
            ?? throw new BillingException(400, $"'{planHandle}' is not a plan that can be switched to.");
        var handle = target.Product.Handle!;
        var cur = await ReadSub(id, ct, o.CustomerId);
        if (cur.Product?.Handle == handle) throw new BillingException(422, "The subscription is already on this plan.");

        Task<SubscriptionResponse> UpdateProduct() => Run<SubscriptionResponse, UpdateSubscriptionError>(
            () => _maxio.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } },
            }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? Errs(l) : null,
            settle: () => SettledIf(id, ct, s => s.Product?.Handle == handle));

        if (cur.State == SubscriptionState.Active || cur.State == SubscriptionState.Trialing)
        {
            try
            {
                await Run<SubscriptionResponse, MigrateSubscriptionProductError>(
                    () => _maxio.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = handle, PreservePeriod = true }
                        },
                    }, cancellationToken: ct),
                    e => e.TryGetErrorListResponse1(out var l) ? Errs(l) : null,
                    settle: () => SettledIf(id, ct, s => s.Product?.Handle == handle));
            }
            catch (BillingException e) when (e.StatusCode == 422 && !e.OutcomeUnknown)
            {
                // not eligible for a prorated migration: change the product directly
                await UpdateProduct();
            }
        }
        else
        {
            // cancelled, paused, unpaid...: changes the product without reactivating the subscription
            await UpdateProduct();
        }

        var after = await ReadSub(id, ct);
        if (after.Product?.Handle != handle)
            throw new BillingException(502, "The billing system accepted the request but the subscription is not on the new plan.", true);

        var row = await _db.SubscriptionOwnerships.FirstAsync(x => x.MaxioSubscriptionId == id, CancellationToken.None);
        row.PlanHandle = handle;
        await _db.SaveChangesAsync(CancellationToken.None);
        return ToDto(after, handle);
    }

    // ---------------------------------------------------------------- usage

    private static decimal QuantityOf(MaxioAdvancedBilling.Models.AnyOf.Quantity1? q)
    {
        if (q is null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    public async Task<DailyUsageResponse> UsageForDay(string user, int id, DateOnly day, CancellationToken ct)
    {
        using var cts = Budget(ct, LongBudget); ct = cts.Token;
        var o = await Owned(user, id, ct);
        _ = await ReadSub(id, ct, o.CustomerId);

        var comps = await Run<IReadOnlyList<SubscriptionComponentResponse>, RawError>(
            () => _maxio.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));
        var metered = comps.Select(c => c.Component)
            .Where(c => c?.ComponentId is not null && c.Kind == ComponentKind.MeteredComponent)
            .ToList();

        // a window wider than the day; the day itself is applied below on each usage's own (site-local) date
        var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        var outList = new List<ComponentUsageDto>();
        var anyTruncated = false;
        foreach (var c in metered)
        {
            var entries = new List<UsageEntryDto>();
            var truncated = false;
            var page = 1;
            while (true)
            {
                var current = page;
                var usages = await Run<IReadOnlyList<UsageResponse>, RawError>(
                    () => _maxio.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = c!.ComponentId!.Value,
                        SinceDate = since,
                        UntilDate = until,
                        Page = current,
                        PerPage = PageSize,
                    }, cancellationToken: ct));
                foreach (var u in usages.Select(x => x.Usage))
                {
                    if (u.CreatedAt is { } at && DateOnly.FromDateTime(at.DateTime) == day)
                        entries.Add(new UsageEntryDto(u.Id, QuantityOf(u.Quantity), u.Memo, at));
                }
                if (usages.Count < PageSize) break;
                if (++page > MaxPages) { truncated = true; break; }
            }
            anyTruncated |= truncated;
            outList.Add(new ComponentUsageDto(c!.ComponentId!.Value, c.Name, c.UnitName, entries, entries.Sum(e => e.Quantity), truncated));
        }
        return new DailyUsageResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), outList, anyTruncated);
    }

    // ---------------------------------------------------------------- admin: plans

    private static string Slug(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s.Trim().ToLowerInvariant())
            sb.Append(char.IsAsciiLetterOrDigit(ch) ? ch : '-');
        return Regex.Replace(sb.ToString(), "-+", "-").Trim('-');
    }

    private async Task<int> FamilyFor(int brandId, string brandName, CancellationToken ct)
    {
        var handle = $"catalog-brand-{brandId}";

        async Task<int?> Find()
        {
            var fams = await Run<IReadOnlyList<ProductFamilyResponse>, RawError>(
                () => _maxio.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
            return fams.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == handle && f.ArchivedAt is null)?.Id;
        }

        if (await Find() is int existing) return existing;

        var claim = new FamilyClaim { BrandId = brandId };
        _db.FamilyClaims.Add(claim);
        try { await _db.SaveChangesAsync(ct); }
        catch (Exception ex) when (IsClaimConflict(ex))
        {
            _db.ChangeTracker.Clear();
            if (await Find() is int winner) return winner;
            throw new BillingException(409, "The brand's plan group is being created by another request; try again shortly.");
        }

        try
        {
            var created = await Run<ProductFamilyResponse, CreateProductFamilyError>(
                () => _maxio.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brandName, Handle = handle } }
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var l) ? Errs(l) : null,
                settle: async () =>
                {
                    var id = await Find();
                    return id is null ? null : new ProductFamilyResponse { ProductFamily = new ProductFamily { Id = id, Handle = handle } };
                });
            return created.ProductFamily?.Id ?? throw new BillingException(502, "The billing system returned no product family.", true);
        }
        catch (BillingException e) when (!e.OutcomeUnknown)
        {
            _db.FamilyClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<PlanDto> CreatePlan(CreatePlanRequest request, CancellationToken ct)
    {
        using var cts = Budget(ct, ShortBudget); ct = cts.Token;
        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(name)) throw new BillingException(400, "name is required.");
        if (name.Length > 100) throw new BillingException(400, "name is too long (100 characters at most).");
        if (request.MonthlyPrice is null || request.MonthlyPrice <= 0) throw new BillingException(400, "monthlyPrice must be greater than zero.");
        if (decimal.Round(request.MonthlyPrice.Value, 2) != request.MonthlyPrice.Value) throw new BillingException(400, "monthlyPrice can have at most two decimals.");
        if (request.BrandId is null) throw new BillingException(400, "brandId is required.");
        var brand = await _db.CatalogBrands.AsNoTracking().FirstOrDefaultAsync(b => b.Id == request.BrandId, ct)
            ?? throw new BillingException(400, $"Brand {request.BrandId} is not in the catalog.");
        var slug = Slug(name);
        if (slug.Length == 0) throw new BillingException(400, "name must contain letters or digits.");

        var nameKey = name.ToUpperInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(nameKey)))[..6].ToLowerInvariant();
        var handle = $"plan-{brand.Id}-{(slug.Length > 40 ? slug[..40] : slug)}-{hash}";

        var familyId = await FamilyFor(brand.Id, brand.Brand, ct);

        var claim = new PlanClaim { BrandId = brand.Id, NameKey = nameKey, Handle = handle };
        _db.PlanClaims.Add(claim);
        try { await _db.SaveChangesAsync(ct); }
        catch (Exception ex) when (IsClaimConflict(ex))
        {
            _db.ChangeTracker.Clear();
            throw new BillingException(409, $"A plan named '{name}' already exists for this brand.");
        }

        try
        {
            var cents = (long)decimal.Round(request.MonthlyPrice.Value * 100m);
            var created = await Run<ProductResponse, CreateProductError>(
                () => _maxio.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name,
                            Handle = handle,
                            Description = name,
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false,
                        }
                    }
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var l) ? Errs(l) : null,
                settle: async () =>
                {
                    try { return await _maxio.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct); }
                    catch (ApiException<RawError> e) when ((int)e.StatusCode == 404) { return null; }
                });
            _log.LogInformation("Created plan {Handle} for brand {Brand}", handle, brand.Id);
            return ToDto(created.Product, brand.Id, brand.Brand);
        }
        catch (BillingException e) when (!e.OutcomeUnknown)
        {
            _db.PlanClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
    }

    // ---------------------------------------------------------------- admin: currency prices

    private static string? DescribeMap(ErrorArrayMapResponse1 m) =>
        m.Errors is null ? null : string.Join("; ", m.Errors.Select(kv => $"{kv.Key}: {kv.Value}"));

    public async Task<CurrencyPriceDto> SetCurrencyPrice(int planId, CurrencyPriceRequest request, CancellationToken ct)
    {
        using var cts = Budget(ct, LongBudget); ct = cts.Token;
        var currency = request.Currency?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(currency) || currency.Length != 3 || !currency.All(char.IsAsciiLetter))
            throw new BillingException(400, "currency must be a three-letter code such as EUR.");
        if (request.Price is null || request.Price <= 0) throw new BillingException(400, "price must be greater than zero.");
        var price = request.Price.Value;

        var (plans, _) = await OfferedPlans(ct);
        var plan = plans.FirstOrDefault(p => p.Product.Id == planId) ?? throw new BillingException(404, "Plan not found.");

        var site = await Run<SiteResponse, RawError>(() => _maxio.Sites.ReadSite(cancellationToken: ct));
        var allowed = site.Site.NonPrimaryCurrencies ?? [];
        if (!allowed.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(400, allowed.Count == 0
                ? "No additional currencies are enabled on the billing site."
                : $"Currency {currency} is not enabled on the billing site (enabled: {string.Join(", ", allowed)}).");

        var pricePointId = plan.Product.DefaultProductPricePointId ?? throw new BillingException(502, "The plan has no default price point.");

        async Task<CurrencyPrice?> Existing()
        {
            var pp = await Run<ProductPricePointResponse, RawError>(() => _maxio.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = planId,
                PricePointId = pricePointId,
                CurrencyPrices = true,
            }, cancellationToken: ct));
            return pp.PricePoint.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
        }

        async Task<CurrencyPricesResponse?> Settled()
        {
            var e = await Existing();
            return e?.Price is double p && (decimal)p == price ? new CurrencyPricesResponse { CurrencyPrices = [e] } : null;
        }

        var claim = new CurrencyPriceClaim { ProductId = planId, Currency = currency };
        _db.CurrencyPriceClaims.Add(claim);
        try { await _db.SaveChangesAsync(ct); }
        catch (Exception ex) when (IsClaimConflict(ex))
        {
            _db.ChangeTracker.Clear();
            throw new BillingException(409, "Another request is setting this currency price; try again.");
        }

        try
        {
            var existing = await Existing();
            if (existing?.Id is int existingId)
            {
                await Run<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
                    () => _maxio.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = [new UpdateCurrencyPrice { Id = existingId, Price = (double)price }]
                        }
                    }, cancellationToken: ct),
                    e => e.TryGetErrorArrayMapResponse1(out var m) ? DescribeMap(m) : null,
                    settle: Settled);
            }
            else
            {
                if (decimal.Truncate(price) != price)
                    throw new BillingException(400, "A new currency price must be a whole number of currency units.");
                await Run<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                    () => _maxio.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = (int)price, Role = CurrencyPriceRole.Baseline }]
                        }
                    }, cancellationToken: ct),
                    e => e.TryGetErrorArrayMapResponse1(out var m) ? DescribeMap(m) : null,
                    settle: Settled);
            }

            var after = await Existing();
            if (after?.Price is null) throw new BillingException(502, "The billing system did not confirm the currency price.", true);
            return new CurrencyPriceDto(planId, currency, (decimal)after.Price.Value);
        }
        finally
        {
            _db.CurrencyPriceClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
    }

    // ---------------------------------------------------------------- admin: next billing date

    public async Task<NextBillingDateDto> SetNextBillingDate(int id, string? dateText, CancellationToken ct)
    {
        using var cts = Budget(ct, ShortBudget); ct = cts.Token;
        if (!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            throw new BillingException(400, "date must be a calendar date in the form YYYY-MM-DD.");
        var o = await _db.SubscriptionOwnerships.AsNoTracking().FirstOrDefaultAsync(x => x.MaxioSubscriptionId == id, ct)
            ?? throw new BillingException(404, "Subscription not found.");
        var cur = await ReadSub(id, ct, o.CustomerId);
        if (cur.State != SubscriptionState.Active && cur.State != SubscriptionState.Trialing)
            throw new BillingException(422, $"A {StateText(cur)} subscription is not billed, so it has no next billing date to set.");

        var offset = (cur.CurrentPeriodEndsAt ?? cur.NextAssessmentAt)?.Offset ?? TimeSpan.Zero;
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
        if (date <= today) throw new BillingException(400, "The next billing date must be in the future.");

        var at = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), offset);
        await Run<SubscriptionResponse, UpdateSubscriptionError>(
            () => _maxio.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
            }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? Errs(l) : null,
            settle: () => SettledIf(id, ct, s => Same(s, date, offset)));

        var after = await ReadSub(id, ct);
        if (!Same(after, date, offset))
            throw new BillingException(502, "The billing system accepted the request but did not move the billing date.", true);
        _log.LogInformation("Next billing date of subscription {Id} set to {Date}", id, date);
        return new NextBillingDateDto(id, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    }

    private static bool Same(Subscription s, DateOnly date, TimeSpan offset) =>
        s.CurrentPeriodEndsAt is { } end && DateOnly.FromDateTime(end.ToOffset(offset).DateTime) == date;
}
