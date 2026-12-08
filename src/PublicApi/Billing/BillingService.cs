using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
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
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Billing core: Maxio (through the SDK) is the system of record. Shopper identity = JWT name = Maxio customer reference.
/// </summary>
public class BillingService
{
    private const int MaxPlanPages = 50;
    private const int MaxUsagePages = 20;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan ClaimTtl = TimeSpan.FromMinutes(2);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _log;

    public BillingService(MaxioAdvancedBillingClient client, CatalogContext db,
        UserManager<ApplicationUser> users, ILogger<BillingService> log)
    {
        _client = client;
        _db = db;
        _users = users;
        _log = log;
    }

    // ---------------------------------------------------------------- budget + error translation

    private async Task<T> Run<T>(CancellationToken requestAborted, Func<CancellationToken, Task<T>> body)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await body(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new BillingException(504, "Maxio did not answer in time.");
        }
    }

    /// <summary>One catch ladder for every Maxio call. <paramref name="describe"/> extracts the reason of a typed error body.</summary>
    private async Task<T> Call<T>(string op, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ApiException<RawError> ex) { throw Translate(op, ex, SafeRaw(ex.Error)); }
        catch (ApiException<CreateProductError> ex) { throw Translate(op, ex, DescribeList(ex.Error.TryGetErrorListResponse1(out var l) ? l : null, ex.Error)); }
        catch (ApiException<CreateProductFamilyError> ex) { throw Translate(op, ex, DescribeList(ex.Error.TryGetErrorListResponse1(out var l) ? l : null, ex.Error)); }
        catch (ApiException<CreateSubscriptionError> ex) { throw Translate(op, ex, DescribeList(ex.Error.TryGetErrorListResponse1(out var l) ? l : null, ex.Error)); }
        catch (ApiException<UpdateSubscriptionError> ex) { throw Translate(op, ex, DescribeList(ex.Error.TryGetErrorListResponse1(out var l) ? l : null, ex.Error)); }
        catch (ApiException<PauseSubscriptionError> ex) { throw Translate(op, ex, DescribeList(ex.Error.TryGetErrorListResponse1(out var l) ? l : null, ex.Error)); }
        catch (ApiException<ResumeSubscriptionError> ex) { throw Translate(op, ex, DescribeList(ex.Error.TryGetErrorListResponse1(out var l) ? l : null, ex.Error)); }
        catch (ApiException<ReactivateSubscriptionError> ex) { throw Translate(op, ex, DescribeList(ex.Error.TryGetErrorListResponse1(out var l) ? l : null, ex.Error)); }
        catch (ApiException<CancelSubscriptionError> ex)
        {
            string? reason = null;
            if (ex.Error.TryGetCancelSubscriptionErrorResponse(out var c))
            {
                if (c.TryGetErrorListResponse1(out var list)) reason = string.Join("; ", list.Errors);
                else if (c.TryGetSingleErrorResponse1(out var single)) reason = JsonSerializer.Serialize(single);
            }
            throw Translate(op, ex, reason ?? SafeRawOf(ex.Error));
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            string? reason = ex.Error.TryGetCustomerErrorResponse1(out var c) && c.Errors != null ? JsonSerializer.Serialize(c.Errors) : SafeRawOf(ex.Error);
            throw Translate(op, ex, reason);
        }
        catch (ApiException<CreateProductCurrencyPricesError> ex) { throw Translate(op, ex, DescribeMap(ex.Error.TryGetErrorArrayMapResponse1(out var m) ? m : null, ex.Error)); }
        catch (ApiException<UpdateProductCurrencyPricesError> ex) { throw Translate(op, ex, DescribeMap(ex.Error.TryGetErrorArrayMapResponse1(out var m) ? m : null, ex.Error)); }
        catch (ResponseDeserializationException ex)
        {
            _log.LogError(ex, "Maxio {Op} returned an unreadable body (status {Status})", op, (int)ex.StatusCode);
            throw new BillingException(502, "Maxio returned a response that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            _log.LogError(ex, "Maxio {Op} failed with {Status}", op, (int)ex.StatusCode);
            throw Translate(op, ex, null);
        }
        catch (SdkTimeoutException ex)
        {
            _log.LogError(ex, "Maxio {Op} timed out", op);
            throw new BillingException(504, "Maxio did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _log.LogError(ex, "Maxio {Op} unreachable", op);
            throw new BillingException(502, "Maxio is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "Maxio credentials are missing or were rejected ({Op})", op);
            throw new BillingException(502, "Billing provider credentials are not usable.", ex);
        }
    }

    private static string? SafeRaw(RawError raw)
    {
        try { var s = raw.ReadAsString(); return string.IsNullOrWhiteSpace(s) ? null : s; } catch { return null; }
    }
    private static string? SafeRawOf(ApiError e) => e.TryGetRawError(out var raw) ? SafeRaw(raw) : null;
    private static string? DescribeList(ErrorListResponse1? list, ApiError e) =>
        list != null ? string.Join("; ", list.Errors) : SafeRawOf(e);
    private static string? DescribeMap(ErrorArrayMapResponse1? map, ApiError e) =>
        map?.Errors != null ? JsonSerializer.Serialize(map.Errors) : SafeRawOf(e);

    private BillingException Translate(string op, ApiException ex, string? reason)
    {
        var status = (int)ex.StatusCode;
        _log.LogWarning("Maxio {Op} answered {Status}: {Reason}", op, status, reason);
        return status switch
        {
            401 or 403 => new BillingException(502, "Billing provider credentials were rejected.", ex),
            429 => new BillingException(503, "Billing provider is busy, try again shortly.", ex),
            404 => new BillingException(404, "Not found at the billing provider.", ex),
            >= 400 and < 500 => new BillingException(422, "Billing provider refused the request: " + (reason ?? $"HTTP {status}"), ex),
            _ => new BillingException(502, "Billing provider failed (HTTP " + status + ").", ex),
        };
    }

    private static bool IsAmbiguous(BillingException e) => e.Status is 502 or 504;

    /// <summary>
    /// Runs a write; if its outcome is unknown (connection/timeout/5xx/unreadable 2xx) settles it by re-reading
    /// provider state in the same catch. <paramref name="reread"/> returns the settled result or null.
    /// </summary>
    private async Task<T> Write<T>(string op, Func<Task<T>> write, Func<Task<T?>> reread) where T : class
    {
        try
        {
            return await Call(op, write);
        }
        catch (BillingException ex) when (IsAmbiguous(ex) && ex.InnerException is not null)
        {
            _log.LogWarning("{Op}: outcome unknown, re-reading provider state", op);
            T? settled = null;
            try { settled = await reread(); } catch (Exception rex) when (rex is not OperationCanceledException) { _log.LogWarning(rex, "{Op}: re-read failed", op); }
            if (settled != null) return settled;
            throw new BillingException(502, "The outcome of the request could not be confirmed; check the subscription before retrying.", ex);
        }
    }

    // ---------------------------------------------------------------- claims (primary key refuses the second claimant)

    private async Task<string> Claim(string key)
    {
        key = key.Length > 290 ? key[..290] : key;
        var existing = await _db.BillingClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (existing != null && DateTime.UtcNow - existing.CreatedUtc > ClaimTtl)
        {
            try
            {
                _db.BillingClaims.Remove(existing);
                await _db.SaveChangesAsync();
            }
            catch (DbUpdateException) { _db.ChangeTracker.Clear(); }
        }
        var row = new BillingClaim { Key = key, CreatedUtc = DateTime.UtcNow };
        try
        {
            _db.BillingClaims.Add(row);
            await _db.SaveChangesAsync();
        }
        catch (Exception ex) when (ex is DbUpdateException || ex is InvalidOperationException)
        {
            _db.Entry(row).State = EntityState.Detached;
            throw new BillingException(409, "An identical request is already in progress.");
        }
        return key;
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
        catch (Exception ex) { _log.LogWarning(ex, "Could not release billing claim"); }
    }

    // ---------------------------------------------------------------- plans

    private async Task<(List<Product> Items, bool Truncated)> OfferedProducts(CancellationToken ct)
    {
        var items = new List<Product>();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var batch = await Call("ListProducts", () => _client.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = 200 }, cancellationToken: ct));
            if (batch.Count == 0) return (items, false);
            items.AddRange(batch.Select(b => b.Product).Where(p => p.ArchivedAt == null));
            if (batch.Count < 200) return (items, false);
        }
        return (items, true);
    }

    private static PlanDto ToDto(Product p) =>
        new(p.Id, p.Handle, p.Name, p.Description, p.PriceInCents, p.ProductFamily?.Name);

    public Task<PlansResponse> ListPlans(CancellationToken ct) => Run(ct, async t =>
    {
        var (items, truncated) = await OfferedProducts(t);
        return new PlansResponse(items.Select(ToDto).ToList(), truncated);
    });

    private async Task<Product> RequireOffered(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var (items, truncated) = await OfferedProducts(ct);
        var match = items.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (match != null) return match;
        if (truncated) throw new BillingException(502, "The plan list is too large to verify this plan handle.");
        throw new BillingException(400, $"Plan handle '{handle}' is not one of the plans on offer.");
    }

    // ---------------------------------------------------------------- customer / ownership

    private async Task<int> ResolveCustomer(string user, CancellationToken ct)
    {
        var found = await FindCustomer(user, ct);
        if (found != null) return found.Value;

        var claim = await Claim("customer|" + user);
        try
        {
            var email = (await _users.FindByNameAsync(user))?.Email;
            if (string.IsNullOrWhiteSpace(email) && user.Contains('@')) email = user;
            if (string.IsNullOrWhiteSpace(email))
                throw new BillingException(422, "The shopper has no email address on file, which billing requires.");
            var first = email.Split('@')[0];
            try
            {
                var created = await Write("CreateCustomer", async () =>
                    (await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer { FirstName = first, LastName = "Shopper", Email = email, Reference = user },
                        },
                    }, cancellationToken: ct)).Customer,
                    async () => (await FindCustomerEntity(user, ct)));
                return created.Id ?? throw new BillingException(502, "Maxio returned a customer without an id.");
            }
            catch (BillingException ex) when (ex.Status == 422)
            {
                // Maxio refuses a duplicate reference: somebody created it meanwhile; re-read instead of failing.
                var again = await FindCustomer(user, ct);
                if (again != null) return again.Value;
                throw;
            }
        }
        finally { await Release(claim); }
    }

    private async Task<int?> FindCustomer(string user, CancellationToken ct) => (await FindCustomerEntity(user, ct))?.Id;

    private async Task<Customer?> FindCustomerEntity(string user, CancellationToken ct)
    {
        try
        {
            return (await Call("ReadCustomerByReference", () => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: ct))).Customer;
        }
        catch (BillingException ex) when (ex.Status == 404) { return null; }
    }

    private async Task<Subscription> ReadSub(int id, CancellationToken ct)
    {
        try
        {
            return (await Call("ReadSubscription", () => _client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct))).Subscription
                ?? throw new BillingException(502, "Maxio returned an empty subscription.");
        }
        catch (BillingException ex) when (ex.Status == 404) { throw new BillingException(404, "Subscription not found."); }
    }

    private async Task<Subscription> Owned(string user, int id, CancellationToken ct)
    {
        var sub = await ReadSub(id, ct);
        if (!string.Equals(sub.Customer?.Reference, user, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private static SubscriptionDto ToDto(Subscription s)
    {
        if (s.BalanceInCents is null)
            throw new BillingException(502, "Maxio did not report the balance of this subscription.");
        return new SubscriptionDto(s.Id ?? 0, s.State?.Value, s.Product?.Handle, s.Product?.Name,
            s.BalanceInCents.Value, s.BalanceInCents.Value <= 0, s.CurrentPeriodEndsAt, s.NextAssessmentAt, s.CanceledAt);
    }

    private static bool Is(Subscription s, params SubscriptionState[] states) => states.Any(x => s.State == x);

    // ---------------------------------------------------------------- shopper features

    public Task<SubscriptionDto> Subscribe(string user, string? planHandle, CancellationToken ct) => Run(ct, async t =>
    {
        var plan = await RequireOffered(planHandle, t);
        var handle = plan.Handle!;
        var claim = await Claim($"sub|{user}|{handle}");
        try
        {
            var customerId = await ResolveCustomer(user, t);
            var site = (await Call("ReadSite", () => _client.Sites.ReadSite(cancellationToken: t))).Site;
            var method = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            var started = DateTimeOffset.UtcNow.AddMinutes(-1);
            var created = await Write("CreateSubscription", async () =>
                (await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method,
                        },
                    },
                }, cancellationToken: t)).Subscription,
                async () =>
                {
                    var list = await _client.Subscriptions.ListSubscriptions(
                        new ListSubscriptionsRequest { CustomerId = customerId, PerPage = 200 }, cancellationToken: t);
                    return list.Select(x => x.Subscription)
                        .FirstOrDefault(s => s.Product?.Handle == handle && s.CreatedAt >= started);
                });
            _log.LogInformation("Subscribed {User} to {Plan} as subscription {Id}", user, handle, created?.Id);
            return ToDto(created ?? throw new BillingException(502, "Maxio returned an empty subscription."));
        }
        finally { await Release(claim); }
    });

    public Task<SubscriptionDto> GetSubscription(string user, int id, CancellationToken ct) =>
        Run(ct, async t => ToDto(await Owned(user, id, t)));

    public Task<SubscriptionDto> Pause(string user, int id, CancellationToken ct) => Run(ct, async t =>
    {
        var sub = await Owned(user, id, t);
        if (!Is(sub, SubscriptionState.Active, SubscriptionState.Trialing))
            throw new BillingException(409, $"Only an active or trialing subscription can be paused (it is {sub.State}).");
        var result = await Write("PauseSubscription",
            async () => (await _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription,
            async () => { var s = await ReadSub(id, t); return s.State == SubscriptionState.OnHold ? s : null; });
        return ToDto(result!);
    });

    public Task<SubscriptionDto> Resume(string user, int id, CancellationToken ct) => Run(ct, async t =>
    {
        var sub = await Owned(user, id, t);
        if (sub.State != SubscriptionState.OnHold)
            throw new BillingException(409, $"Only a paused (on hold) subscription can be resumed (it is {sub.State}).");
        var result = await Write("ResumeSubscription",
            async () => (await _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription,
            async () => { var s = await ReadSub(id, t); return s.State != SubscriptionState.OnHold ? s : null; });
        return ToDto(result!);
    });

    public Task<SubscriptionDto> Cancel(string user, int id, CancellationToken ct) => Run(ct, async t =>
    {
        var sub = await Owned(user, id, t);
        if (sub.State == SubscriptionState.Canceled)
            throw new BillingException(409, "The subscription is already canceled.");
        var result = await Write("CancelSubscription",
            async () => (await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
            {
                SubscriptionId = id,
                Body = new CancellationRequest { Subscription = new CancellationOptions() },
            }, cancellationToken: t)).Subscription,
            async () => { var s = await ReadSub(id, t); return s.State == SubscriptionState.Canceled ? s : null; });
        return ToDto(result!);
    });

    public Task<SubscriptionDto> Restart(string user, int id, CancellationToken ct) => Run(ct, async t =>
    {
        var sub = await Owned(user, id, t);
        if (sub.State != SubscriptionState.Canceled)
            throw new BillingException(409, $"Only a canceled subscription can be restarted (it is {sub.State}).");
        var result = await Write("ReactivateSubscription",
            async () => (await _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest
                {
                    Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true),
                    PreserveBalance = true,
                },
            }, cancellationToken: t)).Subscription,
            async () => { var s = await ReadSub(id, t); return s.State != SubscriptionState.Canceled ? s : null; });
        return ToDto(result!);
    });

    public Task<SubscriptionDto> Switch(string user, int id, string? planHandle, CancellationToken ct) => Run(ct, async t =>
    {
        var sub = await Owned(user, id, t);
        var plan = await RequireOffered(planHandle, t);
        if (sub.Product?.Handle == plan.Handle)
            throw new BillingException(409, "The subscription is already on that plan.");
        var handle = plan.Handle!;
        await Write("UpdateSubscription(switch)",
            async () => (await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } },
            }, cancellationToken: t)).Subscription,
            async () => { var s = await ReadSub(id, t); return s.Product?.Handle == handle ? s : null; });
        var after = await ReadSub(id, t);
        if (after.Product?.Handle != handle)
            throw new BillingException(502, "Maxio did not put the subscription on the requested plan.");
        return ToDto(after);
    });

    public Task<UsageResponse> Usage(string user, int id, string? date, CancellationToken ct) => Run(ct, async t =>
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a calendar date in YYYY-MM-DD form.");
        await Owned(user, id, t);

        var comps = await Call("ListSubscriptionComponents", () => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t));
        var metered = comps.Select(c => c.Component).Where(c => c != null && c.Kind == ComponentKind.MeteredComponent).ToList();

        // Window is widened by a day each side (the site time zone is not exposed); the day is then cut by the offset Maxio returns.
        var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var truncated = false;
        var result = new List<ComponentUsageDto>();
        foreach (var comp in metered)
        {
            var entries = new List<UsageEntryDto>();
            decimal total = 0;
            var done = false;
            for (var page = 1; page <= MaxUsagePages && !done; page++)
            {
                var batch = await Call("ListUsages", () => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = comp!.ComponentId!.Value,
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = 200,
                }, cancellationToken: t));
                foreach (var u in batch.Select(b => b.Usage))
                {
                    if (u.CreatedAt is null || DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day) continue;
                    var q = Quantity(u.Quantity);
                    total += q;
                    entries.Add(new UsageEntryDto(u.Id, u.CreatedAt, q.ToString(CultureInfo.InvariantCulture)));
                }
                if (batch.Count < 200) done = true;
                else if (page == MaxUsagePages) truncated = true;
            }
            result.Add(new ComponentUsageDto(comp!.ComponentId, comp.ComponentHandle, comp.Name, comp.UnitName, total, entries));
        }
        return new UsageResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated);
    });

    private static decimal Quantity(MaxioAdvancedBilling.Models.AnyOf.Quantity1? q)
    {
        if (q is not null)
        {
            if (q.TryGetInt(out var i)) return i;
            if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        }
        throw new BillingException(502, "Maxio returned a usage quantity that could not be read.");
    }

    // ---------------------------------------------------------------- staff features

    public Task<PlanDto> CreatePlan(CreatePlanRequest req, CancellationToken ct) => Run(ct, async t =>
    {
        if (string.IsNullOrWhiteSpace(req.Name)) throw new BillingException(400, "name is required.");
        if (req.MonthlyPrice is null || req.MonthlyPrice <= 0) throw new BillingException(400, "monthlyPrice must be a positive amount.");
        if (string.IsNullOrWhiteSpace(req.Brand)) throw new BillingException(400, "brand is required.");

        var wanted = req.Brand.Trim();
        var brands = await _db.CatalogBrands.AsNoTracking().ToListAsync(t);
        var brand = brands.FirstOrDefault(b => string.Equals(b.Brand.Trim(), wanted, StringComparison.OrdinalIgnoreCase))
            ?? (int.TryParse(wanted, out var bid) ? brands.FirstOrDefault(b => b.Id == bid) : null);
        if (brand is null) throw new BillingException(400, $"Brand '{wanted}' is not a brand in the shop catalog.");

        var cents = decimal.Round(req.MonthlyPrice.Value * 100m, 0, MidpointRounding.AwayFromZero);
        var name = req.Name.Trim();
        var handle = Slug(brand.Brand + "-" + name);

        var familyId = await FamilyFor(brand, t);
        var claim = await Claim($"plan|{brand.Id}|{name.ToLowerInvariant()}");
        try
        {
            var product = await Write("CreateProduct", async () =>
                (await _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name,
                            Description = name,
                            Handle = handle,
                            PriceInCents = (long)cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                        },
                    },
                }, cancellationToken: t)).Product,
                async () => (await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t)).Product);
            return ToDto(product);
        }
        catch (BillingException ex) when (ex.Status == 422 && ex.Message.Contains("handle", StringComparison.OrdinalIgnoreCase))
        {
            throw new BillingException(409, "A plan with that name already exists for this brand.", ex);
        }
        finally { await Release(claim); }
    });

    private async Task<int> FamilyFor(CatalogBrand brand, CancellationToken ct)
    {
        async Task<int?> Find()
        {
            var fams = await Call("ListProductFamilies", () => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
            return fams.Select(f => f.ProductFamily).FirstOrDefault(f => f != null && f.ArchivedAt == null &&
                string.Equals(f.Name, brand.Brand.Trim(), StringComparison.OrdinalIgnoreCase))?.Id;
        }
        var existing = await Find();
        if (existing != null) return existing.Value;

        string claim;
        try { claim = await Claim("family|" + brand.Id); }
        catch (BillingException ex) when (ex.Status == 409) { throw new BillingException(409, "The brand's product family is being created, retry shortly.", ex); }
        try
        {
            var fam = await Write("CreateProductFamily", async () =>
                (await _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Brand.Trim() } },
                }, cancellationToken: ct)).ProductFamily!,
                async () =>
                {
                    var id = await Find();
                    return id is null ? null : new ProductFamily { Id = id };
                });
            return fam.Id ?? throw new BillingException(502, "Maxio returned a product family without an id.");
        }
        finally { await Release(claim); }
    }

    public Task<CurrencyPriceDto> SetCurrencyPrice(int planId, CurrencyPriceRequest req, CancellationToken ct) => Run(ct, async t =>
    {
        if (string.IsNullOrWhiteSpace(req.Currency) || req.Currency.Trim().Length != 3)
            throw new BillingException(400, "currency must be a 3-letter currency code.");
        if (req.Price is null || req.Price <= 0) throw new BillingException(400, "price must be a positive amount.");
        var currency = req.Currency.Trim().ToUpperInvariant();

        var (items, truncated) = await OfferedProducts(t);
        var plan = items.FirstOrDefault(p => p.Id == planId);
        if (plan is null)
            throw truncated ? new BillingException(502, "The plan list is too large to verify this plan id.")
                            : new BillingException(404, $"Plan {planId} is not one of the plans on offer.");
        var pricePointId = plan.DefaultProductPricePointId ?? throw new BillingException(422, "The plan has no default price point.");

        var site = (await Call("ReadSite", () => _client.Sites.ReadSite(cancellationToken: t))).Site;
        if (string.Equals(site?.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(400, $"{currency} is the site's own currency; the plan's monthly price already prices it.");

        var claim = await Claim($"currency|{planId}|{currency}");
        try
        {
            async Task<IReadOnlyList<CurrencyPrice>> ReadPrices() =>
                (await _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                {
                    ProductId = planId,
                    PricePointId = pricePointId,
                    CurrencyPrices = true,
                }, cancellationToken: t)).PricePoint.CurrencyPrices ?? new List<CurrencyPrice>();

            var prices = await Call("ReadProductPricePoint", ReadPrices);
            var existing = prices.FirstOrDefault(p => string.Equals(p.Currency, currency, StringComparison.OrdinalIgnoreCase));
            var wanted = decimal.Round(req.Price.Value, 2, MidpointRounding.AwayFromZero);

            if (existing?.Id is int existingId)
            {
                await Write("UpdateProductCurrencyPrices", async () =>
                    await _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = [new UpdateCurrencyPrice { Id = existingId, Price = (double)wanted }],
                        },
                    }, cancellationToken: t),
                    async () => await Settled(ReadPrices, currency, wanted));
            }
            else
            {
                if (wanted != decimal.Truncate(wanted))
                    throw new BillingException(400, "price must be a whole amount for a new currency price.");
                await Write("CreateProductCurrencyPrices", async () =>
                    await _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = (int)wanted, Role = CurrencyPriceRole.Baseline }],
                        },
                    }, cancellationToken: t),
                    async () => await Settled(ReadPrices, currency, wanted));
            }
            var after = (await Call("ReadProductPricePoint", ReadPrices))
                .FirstOrDefault(p => string.Equals(p.Currency, currency, StringComparison.OrdinalIgnoreCase));
            return new CurrencyPriceDto(planId, currency, (decimal)(after?.Price ?? 0));
        }
        finally { await Release(claim); }
    });

    private static async Task<CurrencyPricesResponse?> Settled(Func<Task<IReadOnlyList<CurrencyPrice>>> read, string currency, decimal price)
    {
        var prices = await read();
        var hit = prices.FirstOrDefault(p => string.Equals(p.Currency, currency, StringComparison.OrdinalIgnoreCase) && (decimal)(p.Price ?? -1) == price);
        return hit is null ? null : new CurrencyPricesResponse { CurrencyPrices = prices };
    }

    public Task<SubscriptionDto> SetNextBillingDate(int id, string? date, CancellationToken ct) => Run(ct, async t =>
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a calendar date in YYYY-MM-DD form.");
        var sub = await ReadSub(id, t);
        if (!Is(sub, SubscriptionState.Active, SubscriptionState.Trialing))
            throw new BillingException(409, $"The next billing date can only be set on an active or trialing subscription (it is {sub.State}).");

        var offset = (sub.NextAssessmentAt ?? sub.CurrentPeriodEndsAt)?.Offset ?? TimeSpan.Zero;
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
        if (day <= today) throw new BillingException(400, "The next billing date must be in the future.");
        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);

        bool OnDay(Subscription s) => (s.NextAssessmentAt ?? s.CurrentPeriodEndsAt) is { } d &&
            DateOnly.FromDateTime(d.ToOffset(offset).DateTime) == day;

        await Write("UpdateSubscription(nextBilling)",
            async () => (await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
            }, cancellationToken: t)).Subscription,
            async () => { var s = await ReadSub(id, t); return OnDay(s) ? s : null; });
        var after = await ReadSub(id, t);
        if (!OnDay(after)) throw new BillingException(502, "Maxio did not move the next billing date to the requested day.");
        return ToDto(after);
    });

    private static string Slug(string s)
    {
        var sb = new StringBuilder();
        foreach (var c in s.ToLowerInvariant())
            sb.Append(char.IsLetterOrDigit(c) && c < 128 ? c : '-');
        return string.Join('-', sb.ToString().Split('-', StringSplitOptions.RemoveEmptyEntries));
    }
}
