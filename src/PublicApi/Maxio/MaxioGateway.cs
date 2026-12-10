using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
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

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// All calls to Maxio and the billing rules of the app: caller to customer, ownership, offered plans,
/// claims against double submits, and translation of Maxio failures to <see cref="MaxioFailure"/>.
/// </summary>
public class MaxioGateway
{
    private const int PageSize = 200;
    private const int MaxPages = 50;
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _catalog;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioGateway> _logger;

    public MaxioGateway(MaxioAdvancedBillingClient client, CatalogContext catalog,
        UserManager<ApplicationUser> users, ILogger<MaxioGateway> logger)
    {
        _client = client;
        _catalog = catalog;
        _users = users;
        _logger = logger;
    }

    // ------------------------------------------------------------------ error boundary

    private static string Trunc(string? s) => s is null ? "" : s.Length > 300 ? s[..300] : s;

    private static string? Reasons(ErrorListResponse1? e) =>
        e?.Errors is { Count: > 0 } l ? string.Join("; ", l) : null;

    private static string? RawReason(RawError raw)
    {
        try { return Trunc(raw.ReadAsString()); } catch { return null; }
    }

    private static string? ErrListReason<TE>(TE e, Func<TE, ErrorListResponse1?> typed, Func<TE, RawError?> raw)
    {
        var t = typed(e);
        if (t != null) return Reasons(t);
        var r = raw(e);
        return r == null ? null : RawReason(r);
    }

    private static MaxioFailure Map(HttpStatusCode status, string? detail)
    {
        var code = (int)status;
        var reason = string.IsNullOrWhiteSpace(detail) ? $"Billing system answered {code}." : detail!;
        return code switch
        {
            401 or 403 => new MaxioFailure(502, "Billing system is unavailable."),
            429 => new MaxioFailure(503, "Billing system is busy, try again later."),
            404 => new MaxioFailure(404, reason),
            422 => new MaxioFailure(422, reason),
            >= 400 and < 500 => new MaxioFailure(code, reason),
            _ => new MaxioFailure(502, "Billing system failed to process the request.")
        };
    }

    /// <summary>Runs a Maxio call. <paramref name="settle"/> reads back after an unknown outcome (timeout / lost connection).</summary>
    private async Task<T> Call<T, TError>(Func<Task<T>> call, Func<TError, string?> detail, Func<Task<T?>>? settle = null)
        where TError : class
    {
        try
        {
            return await call();
        }
        catch (ApiException<TError> ex)
        {
            _logger.LogWarning("Maxio {Method} {Uri} answered {Status}", ex.Method, ex.RequestUri, (int)ex.StatusCode);
            throw Map(ex.StatusCode, detail(ex.Error));
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio response could not be read ({Status})", (int)ex.StatusCode);
            var code = (int)ex.StatusCode;
            throw code >= 400 && code < 500 ? Map(ex.StatusCode, null) : new MaxioFailure(502, "Billing system returned an unreadable response.", ex);
        }
        catch (ApiException ex)
        {
            _logger.LogWarning("Maxio {Method} {Uri} answered {Status}", ex.Method, ex.RequestUri, (int)ex.StatusCode);
            throw Map(ex.StatusCode, null);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio call outcome unknown");
            if (settle != null)
            {
                var settled = await SettleAsync(settle);
                if (settled is not null) return settled;
            }
            throw new MaxioFailure(ex is SdkTimeoutException ? 504 : 502, "Billing system did not answer; the outcome is unknown.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials rejected");
            throw new MaxioFailure(502, "Billing system is unavailable.", ex);
        }
    }

    private async Task<T?> SettleAsync<T>(Func<Task<T?>> settle)
    {
        try { return await settle(); }
        catch (Exception e) { _logger.LogError(e, "Settling the unknown outcome failed"); return default; }
    }

    private Task<T> CallRaw<T>(Func<Task<T>> call, Func<Task<T?>>? settle = null) =>
        Call<T, RawError>(call, RawReason, settle);

    // ------------------------------------------------------------------ claims

    private async Task<T> WithClaim<T>(string key, Func<Task<T>> body)
    {
        var claim = new MaxioWriteClaim { Key = key };
        _catalog.MaxioWriteClaims.Add(claim);
        try
        {
            await _catalog.SaveChangesAsync();
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            _catalog.Entry(claim).State = EntityState.Detached;
            throw new MaxioFailure(409, "The same request is already in progress.", ex);
        }

        try
        {
            return await body();
        }
        finally
        {
            try
            {
                _catalog.MaxioWriteClaims.Remove(claim);
                await _catalog.SaveChangesAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not release claim {Key}", key);
            }
        }
    }

    // ------------------------------------------------------------------ plans

    private record OfferedPlan(Product Product, string Brand, int FamilyId);

    /// <summary>Plans the shop offers: non-archived products of the product families named after a catalog brand.</summary>
    private async Task<(List<OfferedPlan> Plans, bool Truncated)> OfferedPlansAsync()
    {
        var brands = await _catalog.CatalogBrands.AsNoTracking().Select(b => b.Brand).ToListAsync();
        var families = await ListFamiliesAsync();
        var plans = new List<OfferedPlan>();
        var truncated = false;

        foreach (var brand in brands)
        {
            var family = families.FirstOrDefault(f => f.ArchivedAt == null && string.Equals(f.Name, brand, StringComparison.OrdinalIgnoreCase));
            if (family?.Id is not int familyId) continue;

            for (var page = 1; ; page++)
            {
                if (page > MaxPages) { truncated = true; break; }
                var p = page;
                var batch = await Call<IReadOnlyList<ProductResponse>, ListProductsForProductFamilyError>(
                    () => _client.ProductFamilies.ListProductsForProductFamily(new Req.ProductFamilies.ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                        Page = p,
                        PerPage = PageSize
                    }),
                    e => e.TryGetRawError(out var raw) ? RawReason(raw) : null);
                foreach (var pr in batch)
                    if (pr.Product is { Id: not null, ArchivedAt: null } prod && !string.IsNullOrWhiteSpace(prod.Handle))
                        plans.Add(new OfferedPlan(prod, brand, familyId));
                if (batch.Count < PageSize) break;
            }
        }
        return (plans, truncated);
    }

    private async Task<List<ProductFamily>> ListFamiliesAsync()
    {
        var result = await CallRaw(() => _client.ProductFamilies.ListProductFamilies(new Req.ProductFamilies.ListProductFamiliesRequest()));
        return result.Select(r => r.ProductFamily).Where(f => f != null).Select(f => f!).ToList();
    }

    private static PlanDto ToDto(OfferedPlan p) => new(
        p.Product.Id!.Value, p.Product.Handle ?? "", p.Product.Name ?? "", p.Brand,
        (p.Product.PriceInCents ?? 0) / 100m, p.Product.PriceInCents ?? 0,
        p.Product.Interval, p.Product.IntervalUnit?.ToString());

    public async Task<(IReadOnlyList<PlanDto> Plans, bool Truncated)> ListPlansAsync()
    {
        var (plans, truncated) = await OfferedPlansAsync();
        return (plans.Select(ToDto).ToList(), truncated);
    }

    private async Task<OfferedPlan> RequireOfferedPlanAsync(string? handle)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new MaxioFailure(400, "planHandle is required.");
        var (plans, truncated) = await OfferedPlansAsync();
        var plan = plans.FirstOrDefault(p => string.Equals(p.Product.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (plan != null) return plan;
        if (truncated) throw new MaxioFailure(503, "Plan catalog is incomplete, try again later.");
        throw new MaxioFailure(404, $"Plan '{handle}' is not available for subscription.");
    }

    // ------------------------------------------------------------------ customers and ownership

    private static string RefOf(string userName) => userName.Trim().ToLowerInvariant();

    private async Task<int?> FindCustomerIdAsync(string userName)
    {
        try
        {
            var r = await CallRaw(() => _client.Customers.ReadCustomerByReference(new Req.Customers.ReadCustomerByReferenceRequest { Reference = RefOf(userName) }));
            return r.Customer.Id;
        }
        catch (MaxioFailure f) when (f.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomerAsync(string userName)
    {
        if (await FindCustomerIdAsync(userName) is int existing) return existing;

        var user = await _users.FindByNameAsync(userName);
        var email = user?.Email;
        if (string.IsNullOrWhiteSpace(email) && userName.Contains('@')) email = userName;
        if (string.IsNullOrWhiteSpace(email))
            throw new MaxioFailure(422, "Cannot create a billing customer: no email on file for this user.");

        var created = await Call<CustomerResponse, CreateCustomerError>(
            () => _client.Customers.CreateCustomer(new Req.Customers.CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = email.Split('@')[0],
                        LastName = "Shopper",
                        Email = email,
                        Reference = RefOf(userName)
                    }
                }
            }),
            e => e.TryGetCustomerErrorResponse1(out var c) ? c.ToString() : e.TryGetRawError(out var raw) ? RawReason(raw) : null,
            async () =>
            {
                var id = await FindCustomerIdAsync(userName);
                return id is null ? null : new CustomerResponse { Customer = new Customer { Id = id } };
            });
        return created.Customer.Id ?? throw new MaxioFailure(502, "Billing system returned no customer id.");
    }

    private async Task<Subscription> ReadSubscriptionAsync(int subscriptionId)
    {
        var r = await CallRaw(() => _client.Subscriptions.ReadSubscription(new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscriptionId }));
        return r.Subscription ?? throw new MaxioFailure(502, "Billing system returned no subscription.");
    }

    /// <summary>Reads the subscription and refuses (404) when it does not belong to the caller.</summary>
    private async Task<Subscription> OwnedSubscriptionAsync(string userName, int subscriptionId)
    {
        var notFound = new MaxioFailure(404, "Subscription not found.");
        var customerId = await FindCustomerIdAsync(userName) ?? throw notFound;
        Subscription sub;
        try { sub = await ReadSubscriptionAsync(subscriptionId); }
        catch (MaxioFailure f) when (f.StatusCode == 404) { throw notFound; }
        if (sub.Customer?.Id != customerId) throw notFound;
        return sub;
    }

    // ------------------------------------------------------------------ shopper features

    public async Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle)
    {
        var plan = await RequireOfferedPlanAsync(planHandle);
        var handle = plan.Product.Handle!;
        return await WithClaim($"subscribe:{RefOf(userName)}:{handle}", async () =>
        {
            var customerId = await EnsureCustomerAsync(userName);

            var existing = await CallRaw(() => _client.Customers.ListCustomerSubscriptions(new Req.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId }));
            if (existing.Any(s => s.Subscription is { } x && x.Product?.Id == plan.Product.Id
                                  && x.State != SubscriptionState.Canceled && x.State != SubscriptionState.Expired))
                throw new MaxioFailure(409, "You already have a subscription to this plan.");

            var site = await CallRaw(() => _client.Sites.ReadSite());
            var method = site.Site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

            var reference = Guid.NewGuid().ToString("N");
            var created = await Call<SubscriptionResponse, CreateSubscriptionError>(
                () => _client.Subscriptions.CreateSubscription(new Req.Subscriptions.CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method,
                            Reference = reference
                        }
                    }
                }),
                e => ErrListReason(e, x => x.TryGetErrorListResponse1(out var l) ? l : null, x => x.TryGetRawError(out var r) ? r : null),
                async () =>
                {
                    try { return await _client.Subscriptions.FindSubscription(new Req.Subscriptions.FindSubscriptionRequest { Reference = reference }); }
                    catch (ApiException<FindSubscriptionError>) { return null; }
                });
            return ToDto(created.Subscription ?? throw new MaxioFailure(502, "Billing system returned no subscription."));
        });
    }

    private static SubscriptionDto ToDto(Subscription s)
    {
        var balance = s.BalanceInCents ?? throw new MaxioFailure(502, "Balance is unavailable for this subscription.");
        return new SubscriptionDto(
            s.Id ?? 0, s.State?.ToString(), s.Product?.Handle, s.Product?.Name,
            Paid: balance <= 0, BalanceDue: Math.Max(balance, 0) / 100m, BalanceInCents: balance,
            NextBillingAt: s.CurrentPeriodEndsAt, CanceledAt: s.CanceledAt);
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(string userName, int id) =>
        ToDto(await OwnedSubscriptionAsync(userName, id));

    public Task<SubscriptionDto> PauseAsync(string userName, int id) => WithClaim($"pause:{id}", async () =>
    {
        var sub = await OwnedSubscriptionAsync(userName, id);
        if (sub.State == SubscriptionState.OnHold) throw new MaxioFailure(409, "Subscription is already paused.");
        if (sub.State == SubscriptionState.Canceled || sub.State == SubscriptionState.Expired)
            throw new MaxioFailure(409, $"A {sub.State} subscription cannot be paused.");
        if (sub.CurrentPeriodEndsAt is { } end && end - DateTimeOffset.UtcNow < TimeSpan.FromHours(24))
            throw new MaxioFailure(409, "A subscription cannot be paused within 24 hours of its next billing date.");

        var r = await Call<SubscriptionResponse, PauseSubscriptionError>(
            () => _client.SubscriptionStatus.PauseSubscription(new Req.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }),
            e => ErrListReason(e, x => x.TryGetErrorListResponse1(out var l) ? l : null, x => x.TryGetRawError(out var raw) ? raw : null),
            () => SettledAsync(id, SubscriptionState.OnHold));
        return ToDto(r.Subscription!);
    });

    public Task<SubscriptionDto> ResumeAsync(string userName, int id) => WithClaim($"resume:{id}", async () =>
    {
        var sub = await OwnedSubscriptionAsync(userName, id);
        if (sub.State != SubscriptionState.OnHold) throw new MaxioFailure(409, "Only a paused subscription can be resumed.");
        var r = await Call<SubscriptionResponse, ResumeSubscriptionError>(
            () => _client.SubscriptionStatus.ResumeSubscription(new Req.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }),
            e => ErrListReason(e, x => x.TryGetErrorListResponse1(out var l) ? l : null, x => x.TryGetRawError(out var raw) ? raw : null),
            () => SettledAsync(id, null, notState: SubscriptionState.OnHold));
        return ToDto(r.Subscription!);
    });

    public Task<SubscriptionDto> CancelAsync(string userName, int id) => WithClaim($"cancel:{id}", async () =>
    {
        var sub = await OwnedSubscriptionAsync(userName, id);
        if (sub.State == SubscriptionState.Canceled) throw new MaxioFailure(409, "Subscription is already canceled.");
        var r = await Call<SubscriptionResponse, CancelSubscriptionError>(
            () => _client.SubscriptionStatus.CancelSubscription(new Req.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, NoRetry),
            e => e.TryGetCancelSubscriptionErrorResponse(out var c) ? c.ToString() : e.TryGetRawError(out var raw) ? RawReason(raw) : null,
            () => SettledAsync(id, SubscriptionState.Canceled));
        return ToDto(r.Subscription!);
    });

    private static bool Restartable(SubscriptionState? s) =>
        s == SubscriptionState.Canceled || s == SubscriptionState.Unpaid || s == SubscriptionState.TrialEnded;

    private Task<SubscriptionResponse> ReactivateAsync(int id) =>
        Call<SubscriptionResponse, ReactivateSubscriptionError>(
            () => _client.SubscriptionStatus.ReactivateSubscription(new Req.SubscriptionStatus.ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true }
            }, NoRetry),
            e => ErrListReason(e, x => x.TryGetErrorListResponse1(out var l) ? l : null, x => x.TryGetRawError(out var raw) ? raw : null),
            async () =>
            {
                var s = await ReadSubscriptionAsync(id);
                return Restartable(s.State) ? null : new SubscriptionResponse { Subscription = s };
            });

    public Task<SubscriptionDto> RestartAsync(string userName, int id) => WithClaim($"restart:{id}", async () =>
    {
        var sub = await OwnedSubscriptionAsync(userName, id);
        if (!Restartable(sub.State)) throw new MaxioFailure(409, "Only a canceled subscription can be restarted.");
        var r = await ReactivateAsync(id);
        return ToDto(r.Subscription!);
    });

    public Task<SubscriptionDto> SwitchAsync(string userName, int id, string? planHandle) => WithClaim($"switch:{id}", async () =>
    {
        var plan = await RequireOfferedPlanAsync(planHandle);
        var sub = await OwnedSubscriptionAsync(userName, id);
        var target = plan.Product.Handle!;
        if (sub.Product?.Id == plan.Product.Id && sub.State != SubscriptionState.Canceled)
            throw new MaxioFailure(409, "The subscription is already on this plan.");

        var live = sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing;
        if (live)
        {
            await MigrateAsync(id, target, true);
        }
        else
        {
            try
            {
                await UpdateProductAsync(id, target);
            }
            catch (MaxioFailure f) when (f.StatusCode == 422 && Restartable(sub.State))
            {
                // Maxio refused a product change while not live: bring the subscription back first, then migrate.
                await ReactivateAsync(id);
                await MigrateAsync(id, target, false);
                return await VerifySwitchedAsync(id, target);
            }
            if (Restartable(sub.State)) await ReactivateAsync(id);
        }
        return await VerifySwitchedAsync(id, target);
    });

    private async Task<SubscriptionDto> VerifySwitchedAsync(int id, string target)
    {
        var s = await ReadSubscriptionAsync(id);
        if (!string.Equals(s.Product?.Handle, target, StringComparison.OrdinalIgnoreCase))
            throw new MaxioFailure(502, $"The subscription is on plan '{s.Product?.Handle}' after the switch; the switch was not applied.");
        return ToDto(s);
    }

    private async Task MigrateAsync(int id, string handle, bool preservePeriod)
    {
        async Task Run(bool preserve) => await Call<SubscriptionResponse, MigrateSubscriptionProductError>(
            () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new Req.SubscriptionProducts.MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest
                {
                    Migration = new SubscriptionProductMigration { ProductHandle = handle, PreservePeriod = preserve }
                }
            }),
            e => ErrListReason(e, x => x.TryGetErrorListResponse1(out var l) ? l : null, x => x.TryGetRawError(out var raw) ? raw : null),
            async () =>
            {
                var s = await ReadSubscriptionAsync(id);
                return string.Equals(s.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase) ? new SubscriptionResponse { Subscription = s } : null;
            });

        try { await Run(preservePeriod); }
        catch (MaxioFailure f) when (preservePeriod && f.StatusCode == 422) { await Run(false); }
    }

    private Task UpdateProductAsync(int id, string handle) =>
        Call<SubscriptionResponse, UpdateSubscriptionError>(
            () => _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } }
            }, NoRetry),
            e => ErrListReason(e, x => x.TryGetErrorListResponse1(out var l) ? l : null, x => x.TryGetRawError(out var raw) ? raw : null),
            async () =>
            {
                var s = await ReadSubscriptionAsync(id);
                return string.Equals(s.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase) ? new SubscriptionResponse { Subscription = s } : null;
            });

    private async Task<SubscriptionResponse?> SettledAsync(int id, SubscriptionState? state, SubscriptionState? notState = null)
    {
        var s = await ReadSubscriptionAsync(id);
        var ok = state != null ? s.State == state : s.State != notState;
        return ok ? new SubscriptionResponse { Subscription = s } : null;
    }

    public async Task<UsageDto> GetUsageAsync(string userName, int id, string? date)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new MaxioFailure(400, "date is required in the form YYYY-MM-DD.");

        var sub = await OwnedSubscriptionAsync(userName, id);
        var offset = sub.CurrentPeriodEndsAt?.Offset ?? sub.CreatedAt?.Offset ?? TimeSpan.Zero;
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), offset);
        var until = since.AddDays(1);

        var comps = await CallRaw(() => _client.SubscriptionComponents.ListSubscriptionComponents(new Req.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }));
        var metered = comps.Select(c => c.Component)
            .Where(c => c is { ComponentId: not null, Kind: not null } && c.Kind == ComponentKind.MeteredComponent && c.ArchivedAt == null)
            .ToList();

        var result = new List<UsageComponentDto>();
        var anyTruncated = false;
        foreach (var c in metered)
        {
            var componentId = c!.ComponentId!.Value;
            var entries = new List<UsageEntryDto>();
            var total = 0m;
            var truncated = false;
            for (var page = 1; ; page++)
            {
                if (page > MaxPages) { truncated = true; break; }
                var p = page;
                var batch = await CallRaw(() => _client.SubscriptionComponents.ListUsages(new Req.SubscriptionComponents.ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(componentId),
                    SinceDate = since,
                    UntilDate = until,
                    Page = p,
                    PerPage = PageSize
                }));
                foreach (var u in batch.Select(b => b.Usage))
                {
                    if (u?.CreatedAt is not { } at || at < since || at >= until) continue;
                    var q = QuantityOf(u.Quantity);
                    total += q ?? 0m;
                    entries.Add(new UsageEntryDto(u.Id, at, q?.ToString(CultureInfo.InvariantCulture), u.Memo));
                }
                if (batch.Count < PageSize) break;
            }
            anyTruncated |= truncated;
            result.Add(new UsageComponentDto(componentId, c.Name, c.UnitName, total, entries, truncated));
        }
        return new UsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, anyTruncated);
    }

    private static decimal? QuantityOf(Quantity1? q)
    {
        if (q is null) return null;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        return null;
    }

    // ------------------------------------------------------------------ staff features

    private static string Slug(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s.Trim().ToLowerInvariant())
            sb.Append(char.IsLetterOrDigit(ch) ? ch : '-');
        return string.Join('-', sb.ToString().Split('-', StringSplitOptions.RemoveEmptyEntries));
    }

    public async Task<PlanDto> CreatePlanAsync(CreatePlanRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Name)) throw new MaxioFailure(400, "name is required.");
        if (req.MonthlyPrice <= 0 || decimal.Round(req.MonthlyPrice, 2) != req.MonthlyPrice)
            throw new MaxioFailure(400, "monthlyPrice must be positive with at most two decimals.");

        CatalogBrand? brand;
        if (req.BrandId is int bid)
            brand = await _catalog.CatalogBrands.AsNoTracking().FirstOrDefaultAsync(b => b.Id == bid);
        else if (!string.IsNullOrWhiteSpace(req.Brand))
        {
            var name = req.Brand.Trim();
            brand = (await _catalog.CatalogBrands.AsNoTracking().ToListAsync())
                .FirstOrDefault(b => string.Equals(b.Brand, name, StringComparison.OrdinalIgnoreCase));
        }
        else throw new MaxioFailure(400, "brand is required.");
        if (brand == null) throw new MaxioFailure(422, "brand is not one of the shop's catalog brands.");

        var brandName = brand.Brand;
        var handle = $"{Slug(brandName)}-{Slug(req.Name)}";
        var cents = (long)(req.MonthlyPrice * 100m);

        return await WithClaim($"plan:{handle}", async () =>
        {
            var families = await ListFamiliesAsync();
            var family = families.FirstOrDefault(f => f.ArchivedAt == null && string.Equals(f.Name, brandName, StringComparison.OrdinalIgnoreCase));
            int familyId;
            if (family?.Id is int fid) familyId = fid;
            else
            {
                var created = await Call<ProductFamilyResponse, CreateProductFamilyError>(
                    () => _client.ProductFamilies.CreateProductFamily(new Req.ProductFamilies.CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brandName, Handle = Slug(brandName) } }
                    }),
                    e => ErrListReason(e, x => x.TryGetErrorListResponse1(out var l) ? l : null, x => x.TryGetRawError(out var raw) ? raw : null),
                    async () =>
                    {
                        var f = (await ListFamiliesAsync()).FirstOrDefault(x => string.Equals(x.Name, brandName, StringComparison.OrdinalIgnoreCase));
                        return f == null ? null : new ProductFamilyResponse { ProductFamily = f };
                    });
                familyId = created.ProductFamily?.Id ?? throw new MaxioFailure(502, "Billing system returned no product family.");
            }

            var exists = true;
            try { await CallRaw(() => _client.Products.ReadProductByHandle(new Req.Products.ReadProductByHandleRequest { ApiHandle = handle })); }
            catch (MaxioFailure f) when (f.StatusCode == 404) { exists = false; }
            if (exists) throw new MaxioFailure(409, $"A plan with handle '{handle}' already exists.");

            var product = await Call<ProductResponse, CreateProductError>(
                () => _client.Products.CreateProduct(new Req.Products.CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = req.Name!.Trim(),
                            Description = string.IsNullOrWhiteSpace(req.Description) ? req.Name!.Trim() : req.Description!,
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            Handle = handle,
                            RequireCreditCard = false
                        }
                    }
                }),
                e => ErrListReason(e, x => x.TryGetErrorListResponse1(out var l) ? l : null, x => x.TryGetRawError(out var raw) ? raw : null),
                async () =>
                {
                    try { return await _client.Products.ReadProductByHandle(new Req.Products.ReadProductByHandleRequest { ApiHandle = handle }); }
                    catch (ApiException) { return null; }
                });
            var p = product.Product ?? throw new MaxioFailure(502, "Billing system returned no product.");
            return ToDto(new OfferedPlan(p, brandName, familyId));
        });
    }

    public async Task<CurrencyPriceDto> AddCurrencyPriceAsync(int planId, CurrencyPriceRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Currency)) throw new MaxioFailure(400, "currency is required.");
        if (req.Price <= 0 || decimal.Truncate(req.Price) != req.Price || req.Price > int.MaxValue)
            throw new MaxioFailure(422, "price must be a positive whole number.");
        var currency = req.Currency.Trim().ToUpperInvariant();

        var (plans, _) = await OfferedPlansAsync();
        var plan = plans.FirstOrDefault(p => p.Product.Id == planId)
                   ?? throw new MaxioFailure(404, "Plan not found.");
        var pricePointId = plan.Product.DefaultProductPricePointId
                           ?? throw new MaxioFailure(409, "The plan has no default price point.");

        var site = await CallRaw(() => _client.Sites.ReadSite());
        if (string.Equals(site.Site?.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new MaxioFailure(422, "That is the plan's primary currency; its price is the plan price.");
        var extra = site.Site?.NonPrimaryCurrencies;
        if (extra is null || !extra.Any(c => string.Equals(c, currency, StringComparison.OrdinalIgnoreCase)))
            throw new MaxioFailure(422, $"Currency '{currency}' is not enabled on the billing site.");

        var price = (int)req.Price;
        return await WithClaim($"currency:{planId}:{currency}", async () =>
        {
            await Call<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                () => _client.ProductPricePoints.CreateProductCurrencyPrices(new Req.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new List<CreateProductCurrencyPrice>
                        {
                            new() { Currency = currency, Price = price, Role = CurrencyPriceRole.Baseline }
                        }
                    }
                }),
                e => e.TryGetErrorArrayMapResponse1(out var m) ? m.ToString() : e.TryGetRawError(out var raw) ? RawReason(raw) : null,
                async () =>
                {
                    var pp = await _client.ProductPricePoints.ReadProductPricePoint(new Req.ProductPricePoints.ReadProductPricePointRequest
                    {
                        ProductId = ProductIdModel.Int(planId),
                        PricePointId = PricePointIdModel.Int(pricePointId),
                        CurrencyPrices = true
                    });
                    var hit = pp.PricePoint?.CurrencyPrices?.Any(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase)) == true;
                    return hit ? new CurrencyPricesResponse { CurrencyPrices = new List<CurrencyPrice>() } : null;
                });
            return new CurrencyPriceDto(planId, currency, price);
        });
    }

    public Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date) => WithClaim($"nextbilling:{id}", async () =>
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new MaxioFailure(400, "date is required in the form YYYY-MM-DD.");

        Subscription sub;
        try { sub = await ReadSubscriptionAsync(id); }
        catch (MaxioFailure f) when (f.StatusCode == 404) { throw new MaxioFailure(404, "Subscription not found."); }

        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing && sub.State != SubscriptionState.PastDue)
            throw new MaxioFailure(409, $"A subscription in state '{sub.State}' is not billed, so its next billing date cannot be set.");
        if (!string.IsNullOrEmpty(sub.SnapDay))
            throw new MaxioFailure(409, "The subscription uses calendar billing; its billing date cannot be set.");

        var offset = sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
        if (day <= today) throw new MaxioFailure(422, "The next billing date must be in the future.");

        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
        await Call<SubscriptionResponse, UpdateSubscriptionError>(
            () => _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
            }, NoRetry),
            e => ErrListReason(e, x => x.TryGetErrorListResponse1(out var l) ? l : null, x => x.TryGetRawError(out var raw) ? raw : null),
            async () =>
            {
                var s = await ReadSubscriptionAsync(id);
                return s.CurrentPeriodEndsAt is { } d && DateOnly.FromDateTime(d.DateTime) == day ? new SubscriptionResponse { Subscription = s } : null;
            });

        var after = await ReadSubscriptionAsync(id);
        if (after.CurrentPeriodEndsAt is not { } applied || DateOnly.FromDateTime(applied.DateTime) != day)
            throw new MaxioFailure(502, "Billing system did not apply the new billing date.");
        return ToDto(after);
    });
}
