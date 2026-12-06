using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using SdkSubscription = MaxioAdvancedBilling.Models.Subscription;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// All subscription billing logic. Maxio is the system of record: nothing about plans or subscriptions
/// is stored here except short-lived in-flight claims (<see cref="BillingClaim"/>).
/// </summary>
public class BillingService
{
    private const string BRAND_FAMILY_PREFIX = "eshop-brand-";
    private const string USER_REF_PREFIX = "eshop-user:";
    private const int PER_PAGE = 200;
    private const int MAX_PAGES = 25;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(2);

    private readonly MaxioAdvancedBillingClient _maxio;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _logger;
    private CancellationToken _ct;

    public BillingService(MaxioAdvancedBillingClient maxio, CatalogContext db, UserManager<ApplicationUser> users,
        ILogger<BillingService> logger)
    {
        _maxio = maxio;
        _db = db;
        _users = users;
        _logger = logger;
    }

    // ---- request budget -------------------------------------------------------------------------

    /// <summary>One 30 s budget for the whole request, linked to the caller's own cancellation.</summary>
    private IDisposable Begin(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        _ct = cts.Token;
        return cts;
    }

    private async Task<T> Call<T>(Func<Task<T>> op)
    {
        try
        {
            return await op();
        }
        catch (OperationCanceledException) when (_ct.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing request ran out of time; the outcome may be unknown.");
        }
        catch (Exception ex) when (ex is not BillingException)
        {
            throw MaxioErrors.Translate(ex);
        }
    }

    // ---- identity -------------------------------------------------------------------------------

    private async Task<ApplicationUser> CurrentUser(ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name
                   ?? principal.FindFirst("unique_name")?.Value
                   ?? principal.FindFirst("name")?.Value;
        if (string.IsNullOrWhiteSpace(name))
            throw new BillingException(401, "The token does not identify a user.");
        var user = await _users.FindByNameAsync(name);
        if (user is null)
            throw new BillingException(401, "The signed-in user no longer exists.");
        return user;
    }

    private static string CustomerReference(ApplicationUser user) => USER_REF_PREFIX + user.Id;

    // ---- claims ---------------------------------------------------------------------------------

    private async Task ClaimAsync(string key)
    {
        var existing = await _db.BillingClaims.FindAsync(new object[] { key }, _ct);
        if (existing is not null && DateTime.UtcNow - existing.CreatedAtUtc > StaleClaim)
        {
            _db.BillingClaims.Remove(existing);
            await _db.SaveChangesAsync(_ct);
        }

        try
        {
            _db.BillingClaims.Add(new BillingClaim { ClaimKey = key, CreatedAtUtc = DateTime.UtcNow });
            await _db.SaveChangesAsync(_ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.ChangeTracker.Clear();
            _logger.LogWarning("Billing claim {Claim} refused: another request is in progress", key);
            throw new BillingException(409, "Another request for this is already in progress; try again shortly.", ex);
        }
    }

    private async Task ReleaseAsync(string key)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var row = await _db.BillingClaims.FindAsync(new object[] { key }, CancellationToken.None);
            if (row is not null)
            {
                _db.BillingClaims.Remove(row);
                await _db.SaveChangesAsync(CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release billing claim {Claim}; it expires on its own", key);
        }
    }

    // ---- offered plans --------------------------------------------------------------------------

    private async Task<(List<PlanDto> Plans, bool Truncated)> OfferedPlans()
    {
        var brands = await _db.CatalogBrands.AsNoTracking().ToDictionaryAsync(b => b.Id, b => b.Brand, _ct);
        var plans = new List<PlanDto>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > MAX_PAGES) { truncated = true; break; }
            var p0 = page;
            var rows = await Call(() => _maxio.Products.ListProducts(
                new MaxioAdvancedBilling.Requests.Products.ListProductsRequest { Page = p0, PerPage = PER_PAGE },
                cancellationToken: _ct));
            foreach (var row in rows)
            {
                var p = row.Product;
                if (p?.Handle is null || p.Id is null || p.ArchivedAt is not null) continue;
                if (p.Interval != 1 || p.IntervalUnit != IntervalUnit.Month) continue;
                var familyHandle = p.ProductFamily?.Handle;
                if (familyHandle is null || !familyHandle.StartsWith(BRAND_FAMILY_PREFIX, StringComparison.Ordinal)) continue;
                if (!int.TryParse(familyHandle.AsSpan(BRAND_FAMILY_PREFIX.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var brandId)) continue;
                if (!brands.TryGetValue(brandId, out var brandName)) continue;
                plans.Add(new PlanDto
                {
                    PlanId = p.Id.Value,
                    Handle = p.Handle,
                    Name = p.Name ?? p.Handle,
                    Description = p.Description,
                    PriceInCents = p.PriceInCents ?? 0,
                    MonthlyPrice = (p.PriceInCents ?? 0) / 100m,
                    BrandId = brandId,
                    Brand = brandName,
                });
            }
            if (rows.Count < PER_PAGE) break;
        }
        return (plans, truncated);
    }

    private static void RequireFound(PlanDto? plan, bool truncated, int notFoundStatus, string what)
    {
        if (plan is not null) return;
        if (truncated)
            throw new BillingException(503, "The plan catalog is too large to verify " + what + "; try again later.");
        throw new BillingException(notFoundStatus, what + " is not a plan on offer.");
    }

    public async Task<PlanListResponse> ListPlans(CancellationToken ct)
    {
        using var _ = Begin(ct);
        var (plans, truncated) = await OfferedPlans();
        return new PlanListResponse { Plans = plans.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList(), Truncated = truncated };
    }

    // ---- customer -------------------------------------------------------------------------------

    private async Task<int> EnsureCustomer(ApplicationUser user)
    {
        var reference = CustomerReference(user);
        var existing = await FindCustomer(reference);
        if (existing is not null) return existing.Value;

        var claimKey = "customer:" + user.Id;
        try { await ClaimAsync(claimKey); }
        catch (BillingException b) when (b.StatusCode == 409)
        {
            existing = await FindCustomer(reference);
            if (existing is not null) return existing.Value;
            throw;
        }

        try
        {
            var email = string.IsNullOrWhiteSpace(user.Email) ? user.UserName! : user.Email!;
            var local = (user.UserName ?? "").Split('@')[0];
            var first = string.IsNullOrWhiteSpace(local) ? "Shopper" : local;
            try
            {
                var created = await _maxio.Customers.CreateCustomer(
                    new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer { FirstName = first, LastName = "Shopper", Email = email, Reference = reference },
                        },
                    }, cancellationToken: _ct);
                _logger.LogInformation("Created Maxio customer {CustomerId}", created.Customer?.Id);
                return created.Customer?.Id ?? throw new BillingException(502, "Maxio did not return the new customer.");
            }
            catch (Exception ex) when (ex is not BillingException && ex is not OperationCanceledException)
            {
                // Settle: the write may have landed (unknown outcome) or the reference is taken (422 duplicate).
                existing = await FindCustomer(reference);
                if (existing is not null) return existing.Value;
                throw MaxioErrors.Translate(ex);
            }
        }
        finally
        {
            await ReleaseAsync(claimKey);
        }
    }

    private async Task<int?> FindCustomer(string reference)
    {
        try
        {
            var found = await _maxio.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference },
                cancellationToken: _ct);
            return found.Customer?.Id;
        }
        catch (ApiException ex) when ((int)ex.StatusCode == 404 && ex is not ResponseDeserializationException)
        {
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw MaxioErrors.Translate(ex);
        }
    }

    // ---- subscription mapping / ownership -------------------------------------------------------

    private static bool IsEnded(SdkSubscription s) =>
        s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired || s.State == SubscriptionState.FailedToCreate;

    private static SubscriptionDto ToDto(SdkSubscription s)
    {
        if (s.BalanceInCents is null)
            throw new BillingException(502, "The billing system did not report the balance of this subscription.");
        return new SubscriptionDto
        {
            SubscriptionId = s.Id ?? 0,
            State = s.State?.Value,
            Paid = s.BalanceInCents.Value <= 0,
            BalanceInCents = s.BalanceInCents.Value,
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            PlanId = s.Product?.Id,
            Currency = s.Currency,
            CreatedAt = s.CreatedAt,
            CanceledAt = s.CanceledAt,
            CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
            NextBillingAt = s.NextAssessmentAt,
        };
    }

    private async Task<SdkSubscription> ReadSub(int id)
    {
        var res = await Call(() => _maxio.Subscriptions.ReadSubscription(
            new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: _ct));
        return res.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
    }

    /// <summary>Reads the subscription and answers 404 unless it belongs to the caller.</summary>
    private async Task<SdkSubscription> LoadOwned(int id, ApplicationUser user)
    {
        SdkSubscription sub;
        try { sub = await ReadSub(id); }
        catch (BillingException b) when (b.StatusCode == 404) { throw new BillingException(404, "Subscription not found."); }
        if (sub.Customer?.Reference != CustomerReference(user))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    // ---- F2/F3 ----------------------------------------------------------------------------------

    public async Task<SubscriptionDto> Subscribe(ClaimsPrincipal principal, SubscribeRequest request, CancellationToken ct)
    {
        using var _ = Begin(ct);
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
            throw new BillingException(400, "planHandle is required.");
        var user = await CurrentUser(principal);

        var (plans, truncated) = await OfferedPlans();
        var handle = request.PlanHandle.Trim();
        var plan = plans.FirstOrDefault(p => p.Handle == handle);
        RequireFound(plan, truncated, 422, "'" + handle + "'");

        var site = (await Call(() => _maxio.Sites.ReadSite(cancellationToken: _ct))).Site;
        var method = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        var claimKey = $"subscribe:{user.Id}:{handle}";
        await ClaimAsync(claimKey);
        var settled = true;
        try
        {
            var customerId = await EnsureCustomer(user);
            var held = await Call(() => _maxio.Customers.ListCustomerSubscriptions(
                new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: _ct));
            if (held.Any(h => h.Subscription is { } hs && hs.Product?.Handle == handle && !IsEnded(hs)))
                throw new BillingException(409, "You already hold a subscription to this plan.");

            var reference = "eshop-sub-" + Guid.NewGuid().ToString("N");
            SdkSubscription created;
            try
            {
                var res = await _maxio.Subscriptions.CreateSubscription(
                    new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = handle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = method,
                                Reference = reference,
                            },
                        },
                    }, cancellationToken: _ct);
                created = res.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
            }
            catch (Exception ex) when (ex is not BillingException && ex is not OperationCanceledException)
            {
                if (!MaxioErrors.IsUnknownOutcome(ex)) throw MaxioErrors.Translate(ex);
                // Unknown outcome: look the write up by the reference we sent.
                var found = await TryFindByReference(reference);
                if (found is null) { settled = false; throw MaxioErrors.Translate(ex); }
                created = found;
            }
            _logger.LogInformation("Subscribed user to plan {Plan} as subscription {SubscriptionId}", handle, created.Id);
            return ToDto(await ReadSub(created.Id!.Value));
        }
        finally
        {
            if (settled) await ReleaseAsync(claimKey);
        }
    }

    private async Task<SdkSubscription?> TryFindByReference(string reference)
    {
        try
        {
            var res = await _maxio.Subscriptions.FindSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest { Reference = reference }, cancellationToken: _ct);
            return res.Subscription;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public async Task<SubscriptionDto> GetSubscription(ClaimsPrincipal principal, int id, CancellationToken ct)
    {
        using var _ = Begin(ct);
        var user = await CurrentUser(principal);
        return ToDto(await LoadOwned(id, user));
    }

    // ---- F4/F5/F6 -------------------------------------------------------------------------------

    private async Task<SubscriptionDto> Mutate(ClaimsPrincipal principal, int id, string action, CancellationToken ct,
        Func<SdkSubscription, string?> reject, Func<Task> write, Func<SdkSubscription, bool> settled)
    {
        using var _ = Begin(ct);
        var user = await CurrentUser(principal);
        await LoadOwned(id, user);                       // ownership first, before any claim or write
        return await MutateOwned(user, id, action, reject, write, settled);
    }

    private async Task<SubscriptionDto> MutateOwned(ApplicationUser user, int id, string action,
        Func<SdkSubscription, string?> reject, Func<Task> write, Func<SdkSubscription, bool> settled)
    {
        var claimKey = "sub:" + id;
        await ClaimAsync(claimKey);
        var release = true;
        try
        {
            var current = await LoadOwned(id, user);     // state is judged under the claim
            var why = reject(current);
            if (why is not null) throw new BillingException(409, why);

            try
            {
                await write();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The write may or may not have landed (or a retry hit "already done"): settle by re-reading.
                SdkSubscription? after = null;
                try { after = await ReadSub(id); } catch (Exception) { /* still unknown */ }
                var unknown = ex is BillingException { StatusCode: 504 } || MaxioErrors.IsUnknownOutcome(ex) || ex.InnerException is not null && MaxioErrors.IsUnknownOutcome(ex.InnerException);
                if (after is null && unknown) release = false;
                if (after is null || !settled(after)) throw ex as BillingException ?? MaxioErrors.Translate(ex);
            }

            var final = await ReadSub(id);
            if (!settled(final))
                throw new BillingException(502, $"Maxio accepted the {action} but the subscription does not show the expected result.");
            _logger.LogInformation("Subscription {SubscriptionId}: {Action} done", id, action);
            return ToDto(final);
        }
        finally
        {
            if (release) await ReleaseAsync(claimKey);
        }
    }

    public Task<SubscriptionDto> Pause(ClaimsPrincipal principal, int id, CancellationToken ct) =>
        Mutate(principal, id, "pause", ct,
            s => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing ? null : "Only an active or trialing subscription can be paused.",
            () => Call(() => _maxio.SubscriptionStatus.PauseSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: _ct)),
            s => s.State == SubscriptionState.OnHold);

    public Task<SubscriptionDto> Resume(ClaimsPrincipal principal, int id, CancellationToken ct) =>
        Mutate(principal, id, "resume", ct,
            s => s.State == SubscriptionState.OnHold ? null : "Only a paused subscription can be resumed.",
            () => Call(() => _maxio.SubscriptionStatus.ResumeSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: _ct)),
            s => s.State != SubscriptionState.OnHold && !IsEnded(s));

    public Task<SubscriptionDto> Cancel(ClaimsPrincipal principal, int id, CancellationToken ct) =>
        Mutate(principal, id, "cancel", ct,
            s => IsEnded(s) ? "This subscription is already ended." : null,
            () => Call(() => _maxio.SubscriptionStatus.CancelSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: _ct)),
            s => s.State == SubscriptionState.Canceled);

    public Task<SubscriptionDto> Restart(ClaimsPrincipal principal, int id, CancellationToken ct) =>
        Mutate(principal, id, "restart", ct,
            s => s.State == SubscriptionState.Canceled ? null : "Only a cancelled subscription can be restarted.",
            () => Call(() => _maxio.SubscriptionStatus.ReactivateSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new ReactivateSubscriptionRequest
                    {
                        Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.ResumeOptions(new ResumeOptions { RequireResume = false }),
                        PreserveBalance = true,
                    },
                }, cancellationToken: _ct)),
            s => s.State != SubscriptionState.Canceled && !IsEnded(s));

    public async Task<SubscriptionDto> Switch(ClaimsPrincipal principal, int id, SwitchPlanRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
            throw new BillingException(400, "planHandle is required.");
        var handle = request.PlanHandle.Trim();

        using var _ = Begin(ct);
        var user = await CurrentUser(principal);
        await LoadOwned(id, user);                       // ownership first
        var (plans, truncated) = await OfferedPlans();
        RequireFound(plans.FirstOrDefault(p => p.Handle == handle), truncated, 422, "'" + handle + "'");

        return await MutateOwned(user, id, "plan switch",
            s => s.Product?.Handle == handle ? "The subscription is already on this plan." : null,
            () => Call(() => _maxio.Subscriptions.UpdateSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } },
                }, cancellationToken: _ct)),
            s => s.Product?.Handle == handle);
    }

    // ---- F7 usage -------------------------------------------------------------------------------

    public async Task<UsageResponseDto> Usage(ClaimsPrincipal principal, int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required in the form YYYY-MM-DD.");

        using var _ = Begin(ct);
        var user = await CurrentUser(principal);
        var sub = await LoadOwned(id, user);

        // The site's UTC offset is not exposed by the site API; the subscription's own timestamps carry it.
        var offset = sub.CurrentPeriodEndsAt?.Offset ?? sub.CreatedAt?.Offset ?? TimeSpan.Zero;
        var start = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), offset);
        var end = start.AddDays(1);

        var components = await Call(() => _maxio.SubscriptionComponents.ListSubscriptionComponents(
            new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id },
            cancellationToken: _ct));

        var result = new UsageResponseDto { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        foreach (var item in components)
        {
            var c = item.Component;
            if (c?.ComponentId is null || c.ArchivedAt is not null || c.Kind != ComponentKind.MeteredComponent) continue;
            var componentId = c.ComponentId.Value;
            var dto = new ComponentUsageDto { ComponentId = componentId, Name = c.Name, UnitName = c.UnitName };
            for (var page = 1; ; page++)
            {
                if (page > MAX_PAGES) { result.Truncated = true; break; }
                var p = page;
                var usages = await Call(() => _maxio.SubscriptionComponents.ListUsages(
                    new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = componentId,
                        SinceDate = start,
                        UntilDate = end,
                        Page = p,
                        PerPage = PER_PAGE,
                    }, cancellationToken: _ct));
                foreach (var u in usages)
                {
                    var usage = u.Usage;
                    if (usage?.CreatedAt is not { } at || at < start || at >= end) continue;   // bounds are inclusive at midnight
                    var q = ReadQuantity(usage.Quantity);
                    dto.Records.Add(new UsageRecordDto { RecordedAt = at, Quantity = q, Memo = usage.Memo });
                    dto.Total += q;
                }
                if (usages.Count < PER_PAGE) break;
            }
            result.Components.Add(dto);
        }
        return result;
    }

    private static decimal ReadQuantity(Quantity1? q)
    {
        if (q is null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        throw new BillingException(502, "Maxio reported a usage quantity that could not be read.");
    }

    // ---- F8 new plans ---------------------------------------------------------------------------

    private static string Slug(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s.Trim().ToLowerInvariant())
            sb.Append(char.IsAsciiLetterOrDigit(ch) ? ch : '-');
        return Regex.Replace(sb.ToString(), "-+", "-").Trim('-');
    }

    public async Task<PlanDto> CreatePlan(CreatePlanRequest request, CancellationToken ct)
    {
        using var _ = Begin(ct);
        if (string.IsNullOrWhiteSpace(request.Name))
            throw new BillingException(400, "name is required.");
        if (request.MonthlyPrice is null || request.MonthlyPrice <= 0 || decimal.Round(request.MonthlyPrice.Value, 2) != request.MonthlyPrice.Value)
            throw new BillingException(400, "monthlyPrice must be positive with at most two decimals.");
        if (request.BrandId is null && string.IsNullOrWhiteSpace(request.Brand))
            throw new BillingException(400, "brand (or brandId) is required.");

        CatalogBrand? brand = request.BrandId is not null
            ? await _db.CatalogBrands.AsNoTracking().FirstOrDefaultAsync(b => b.Id == request.BrandId, _ct)
            : (await _db.CatalogBrands.AsNoTracking().ToListAsync(_ct))
                .FirstOrDefault(b => string.Equals(b.Brand, request.Brand!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brand is null)
            throw new BillingException(422, "The brand is not one of the brands in the shop's catalog.");

        var name = request.Name.Trim();
        var nameSlug = Slug(name);
        if (nameSlug.Length == 0)
            throw new BillingException(400, "name must contain letters or digits.");
        var handle = Slug(brand.Brand) + "-" + nameSlug;
        var priceInCents = (long)(request.MonthlyPrice.Value * 100m);

        var claimKey = "plan:" + handle;
        await ClaimAsync(claimKey);
        var settled = true;
        try
        {
            var familyId = await EnsureFamily(brand);
            if (await TryReadProduct(handle, throwOther: true) is not null)
                throw new BillingException(409, "A plan with this name already exists for this brand.");

            Product? created;
            try
            {
                var res = await _maxio.Products.CreateProduct(new MaxioAdvancedBilling.Requests.Products.CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name,
                            Handle = handle,
                            Description = name,
                            PriceInCents = priceInCents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                        },
                    },
                }, cancellationToken: _ct);
                created = res.Product;
            }
            catch (Exception ex) when (ex is not BillingException && ex is not OperationCanceledException)
            {
                if (!MaxioErrors.IsUnknownOutcome(ex)) throw MaxioErrors.Translate(ex);
                created = await TryReadProduct(handle, throwOther: false);
                if (created is null) { settled = false; throw MaxioErrors.Translate(ex); }
            }
            if (created?.Id is null) throw new BillingException(502, "Maxio returned no product.");
            _logger.LogInformation("Created plan {Handle} as product {ProductId}", handle, created.Id);
            return new PlanDto
            {
                PlanId = created.Id.Value,
                Handle = created.Handle ?? handle,
                Name = created.Name ?? name,
                Description = created.Description,
                PriceInCents = created.PriceInCents ?? priceInCents,
                MonthlyPrice = (created.PriceInCents ?? priceInCents) / 100m,
                BrandId = brand.Id,
                Brand = brand.Brand,
            };
        }
        finally
        {
            if (settled) await ReleaseAsync(claimKey);
        }
    }

    /// <summary>Null when the product does not exist (404). With throwOther=false any failure also reads as null.</summary>
    private async Task<Product?> TryReadProduct(string handle, bool throwOther)
    {
        try
        {
            return (await _maxio.Products.ReadProductByHandle(
                new MaxioAdvancedBilling.Requests.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: _ct)).Product;
        }
        catch (ApiException ex) when ((int)ex.StatusCode == 404 && ex is not ResponseDeserializationException)
        {
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (throwOther) throw MaxioErrors.Translate(ex);
            return null;
        }
    }

    private async Task<int> EnsureFamily(CatalogBrand brand)
    {
        var handle = BRAND_FAMILY_PREFIX + brand.Id.ToString(CultureInfo.InvariantCulture);
        async Task<int?> Lookup()
        {
            var list = await Call(() => _maxio.ProductFamilies.ListProductFamilies(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: _ct));
            return list.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == handle)?.Id;
        }

        var existing = await Lookup();
        if (existing is not null) return existing.Value;
        try
        {
            var res = await _maxio.ProductFamilies.CreateProductFamily(
                new MaxioAdvancedBilling.Requests.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle },
                    },
                }, cancellationToken: _ct);
            return res.ProductFamily?.Id ?? throw new BillingException(502, "Maxio returned no product family.");
        }
        catch (Exception ex) when (ex is not BillingException && ex is not OperationCanceledException)
        {
            existing = await Lookup();                     // settles an unknown outcome or a handle taken meanwhile
            if (existing is not null) return existing.Value;
            throw MaxioErrors.Translate(ex);
        }
    }

    // ---- F9 currency prices ---------------------------------------------------------------------

    public async Task<CurrencyPriceResponse> SetCurrencyPrice(int planId, CurrencyPriceRequest request, CancellationToken ct)
    {
        using var _ = Begin(ct);
        if (string.IsNullOrWhiteSpace(request.Currency))
            throw new BillingException(400, "currency is required.");
        if (request.Price is null || request.Price <= 0)
            throw new BillingException(400, "price must be positive.");
        var currency = request.Currency.Trim().ToUpperInvariant();
        var price = request.Price.Value;

        var (plans, truncated) = await OfferedPlans();
        var plan = plans.FirstOrDefault(p => p.PlanId == planId);
        RequireFound(plan, truncated, 404, "Plan " + planId);

        var site = (await Call(() => _maxio.Sites.ReadSite(cancellationToken: _ct))).Site;
        if (!(site?.NonPrimaryCurrencies?.Contains(currency) ?? false))
        {
            var allowed = site?.NonPrimaryCurrencies is { Count: > 0 } l ? string.Join(", ", l) : "none";
            throw new BillingException(422, $"{currency} is not a currency this shop can price in. Available extra currencies: {allowed}.");
        }

        var product = (await Call(() => _maxio.Products.ReadProductByHandle(
            new MaxioAdvancedBilling.Requests.Products.ReadProductByHandleRequest { ApiHandle = plan!.Handle }, cancellationToken: _ct))).Product;
        var pricePointId = product?.DefaultProductPricePointId
            ?? throw new BillingException(422, "The plan has no default price point.");

        var claimKey = $"currency:{planId}:{currency}";
        await ClaimAsync(claimKey);
        var settled = true;
        try
        {
            var pp = await ReadPricePoint(planId, pricePointId);
            if (pp.TrialPriceInCents is not null || pp.InitialChargeInCents is not null)
                throw new BillingException(422, "Plans with a trial or initial charge cannot be priced in another currency here.");

            var existing = pp.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            try
            {
                if (existing?.Id is { } existingId)
                {
                    await UpdatePrice(pricePointId, existingId, price);
                }
                else
                {
                    var whole = (int)Math.Round(price, MidpointRounding.AwayFromZero);
                    await _maxio.ProductPricePoints.CreateProductCurrencyPrices(
                        new MaxioAdvancedBilling.Requests.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices = new[] { new CreateProductCurrencyPrice { Currency = currency, Price = whole, Role = CurrencyPriceRole.Baseline } },
                            },
                        }, cancellationToken: _ct);
                    if (whole != price)
                    {
                        var created = (await ReadPricePoint(planId, pricePointId)).CurrencyPrices
                            ?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
                        if (created?.Id is { } createdId)
                            await UpdatePrice(pricePointId, createdId, price);
                    }
                }
            }
            catch (Exception ex) when (ex is not BillingException && ex is not OperationCanceledException)
            {
                if (MaxioErrors.IsUnknownOutcome(ex)) settled = false;
                if (TryMatch(await SafeReadPricePoint(planId, pricePointId), currency, price)) settled = true;
                else throw MaxioErrors.Translate(ex);
            }

            var final = await ReadPricePoint(planId, pricePointId);
            if (!TryMatch(final, currency, price))
                throw new BillingException(502, $"Maxio accepted the {currency} price but the plan does not show {price.ToString(CultureInfo.InvariantCulture)} {currency}.");
            _logger.LogInformation("Plan {PlanId} priced in {Currency}", planId, currency);
            return new CurrencyPriceResponse { PlanId = planId, Currency = currency, Price = price };
        }
        finally
        {
            if (settled) await ReleaseAsync(claimKey);
        }
    }

    private Task UpdatePrice(int pricePointId, int currencyPriceId, decimal price) =>
        _maxio.ProductPricePoints.UpdateProductCurrencyPrices(
            new MaxioAdvancedBilling.Requests.ProductPricePoints.UpdateProductCurrencyPricesRequest
            {
                ProductPricePointId = pricePointId,
                Body = new UpdateCurrencyPricesRequest
                {
                    CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = currencyPriceId, Price = (double)price } },
                },
            }, cancellationToken: _ct);

    private static bool TryMatch(ProductPricePoint? pp, string currency, decimal price) =>
        pp?.CurrencyPrices?.Any(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase)
                                     && c.Price is { } p && Math.Abs((decimal)p - price) < 0.005m) == true;

    private async Task<ProductPricePoint?> SafeReadPricePoint(int planId, int pricePointId)
    {
        try { return await ReadPricePoint(planId, pricePointId); }
        catch (Exception) { return null; }
    }

    private async Task<ProductPricePoint> ReadPricePoint(int planId, int pricePointId)
    {
        var res = await Call(() => _maxio.ProductPricePoints.ReadProductPricePoint(
            new MaxioAdvancedBilling.Requests.ProductPricePoints.ReadProductPricePointRequest
            {
                ProductId = planId,
                PricePointId = pricePointId,
                CurrencyPrices = true,
            }, cancellationToken: _ct));
        return res.PricePoint;
    }

    // ---- F10 next billing date ------------------------------------------------------------------

    public async Task<SubscriptionDto> SetNextBillingDate(int id, NextBillingDateRequest request, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(request.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required in the form YYYY-MM-DD.");

        using var _ = Begin(ct);
        SdkSubscription sub;
        try { sub = await ReadSub(id); }
        catch (BillingException b) when (b.StatusCode == 404) { throw new BillingException(404, "Subscription not found."); }
        if (sub.Customer?.Reference?.StartsWith(USER_REF_PREFIX, StringComparison.Ordinal) != true)
            throw new BillingException(404, "Subscription not found.");

        var claimKey = "sub:" + id;
        await ClaimAsync(claimKey);
        var release = true;
        try
        {
            sub = await ReadSub(id);
            if (!(sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing))
                throw new BillingException(409, "The next billing date can only be set on an active or trialing subscription.");
            if (!string.IsNullOrEmpty(sub.SnapDay))
                throw new BillingException(409, "This subscription bills on a fixed calendar day, so its billing date cannot be set.");
            var offset = sub.CurrentPeriodEndsAt?.Offset ?? sub.CreatedAt?.Offset ?? TimeSpan.Zero;
            var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
            if (day <= today)
                throw new BillingException(422, "The next billing date must be in the future.");

            var target = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
            bool Landed(SdkSubscription s) =>
                s.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.ToOffset(offset).DateTime) == day
                && s.NextAssessmentAt is { } n && DateOnly.FromDateTime(n.ToOffset(offset).DateTime) == day;

            try
            {
                await _maxio.Subscriptions.UpdateSubscription(
                    new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } },
                    }, cancellationToken: _ct);
            }
            catch (Exception ex) when (ex is not BillingException && ex is not OperationCanceledException)
            {
                SdkSubscription? after = null;
                try { after = await ReadSub(id); } catch (Exception) { /* still unknown */ }
                if (after is null && MaxioErrors.IsUnknownOutcome(ex)) release = false;
                if (after is null || !Landed(after)) throw MaxioErrors.Translate(ex);
            }

            var final = await ReadSub(id);
            if (!Landed(final))
                throw new BillingException(502, "Maxio accepted the date but the subscription does not show it as its next billing date.");
            _logger.LogInformation("Subscription {SubscriptionId}: next billing date set", id);
            return ToDto(final);
        }
        finally
        {
            if (release) await ReleaseAsync(claimKey);
        }
    }
}
