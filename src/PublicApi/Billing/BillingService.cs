using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Req = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing on top of Maxio (the system of record). Plan = Maxio product, brand = product family
/// "eshop-brand-{CatalogBrand.Id}", shopper = Maxio customer whose reference is the JWT name claim.
/// </summary>
public class BillingService
{
    private const int MaxPages = 50;
    private const int PerPage = 200;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly CatalogContext _db;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, IReadRepository<CatalogBrand> brands,
        CatalogContext db, ILogger<BillingService> logger)
    {
        _client = client;
        _brands = brands;
        _db = db;
        _logger = logger;
    }

    public static string FamilyHandle(int brandId) => $"eshop-brand-{brandId}";

    // ------------------------------------------------------------------ error boundary

    /// <summary>Runs one request under a total budget and turns every Maxio failure into a <see cref="BillingException"/>.</summary>
    public async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new BillingException(504, "Maxio did not answer in time.");
        }
        catch (BillingException) { throw; }
        catch (ApiException<RawError> ex) { throw Refused(ex.StatusCode, ex.Error.ReadAsString(), ex); }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio returned a body that could not be read (HTTP {Status})", (int)ex.StatusCode);
            throw new BillingException(502, "Maxio returned a response that could not be processed.", ex);
        }
        catch (ApiException ex) { throw Refused(ex.StatusCode, null, ex); }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio timed out");
            throw new BillingException(504, "Maxio did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new BillingException(502, "Maxio is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials unavailable");
            throw new BillingException(502, "Billing provider credentials are not usable.", ex);
        }
    }

    private BillingException Refused(HttpStatusCode status, string? detail, Exception inner)
    {
        var code = (int)status;
        _logger.LogWarning("Maxio answered HTTP {Status}: {Detail}", code, detail);
        var reason = string.IsNullOrWhiteSpace(detail) ? $"Maxio refused the request (HTTP {code})." : $"Maxio refused the request (HTTP {code}): {Trim(detail)}";
        // Our credentials / quota are not the caller's fault.
        if (code is 401 or 403) return new BillingException(502, "Billing provider is unavailable.", inner);
        if (code == 429) return new BillingException(503, "Billing provider is busy, retry later.", inner);
        if (code == 404) return new BillingException(404, reason, inner);
        if (code is >= 400 and < 500) return new BillingException(code == 422 ? 422 : 409, reason, inner);
        return new BillingException(502, reason, inner);
    }

    private static string Trim(string s) => s.Length > 300 ? s[..300] : s;

    private static string? Errs(IReadOnlyList<string>? errors) => errors is { Count: > 0 } ? string.Join("; ", errors) : null;

    /// <summary>Typed-error variant: pulls the reason out of the operation's own error body.</summary>
    private async Task<T> Typed<T, TError>(Func<Task<T>> call, Func<TError, string?> describe)
        where TError : ApiError
    {
        try { return await call(); }
        catch (ApiException<TError> ex)
        {
            throw Refused(ex.StatusCode, describe(ex.Error), ex);
        }
    }

    // ------------------------------------------------------------------ offered plans

    private record BrandRef(int Id, string Name);

    private async Task<Dictionary<string, BrandRef>> BrandFamiliesAsync(CancellationToken ct)
    {
        var brands = await _brands.ListAsync(ct);
        var byHandle = brands.ToDictionary(b => FamilyHandle(b.Id), b => new BrandRef(b.Id, b.Brand));
        var families = await _client.ProductFamilies.ListProductFamilies(new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct);
        var result = new Dictionary<string, BrandRef>();
        foreach (var f in families)
        {
            var fam = f.ProductFamily;
            if (fam?.Handle != null && fam.ArchivedAt == null && byHandle.TryGetValue(fam.Handle, out var brand))
                result[fam.Handle] = brand;
        }
        return result;
    }

    /// <summary>The plans this app offers: non-archived products in brand families of existing catalog brands.</summary>
    public async Task<ListPlansResponse> ListPlansAsync(CancellationToken ct)
    {
        var response = new ListPlansResponse();
        var families = await BrandFamiliesAsync(ct);
        foreach (var (handle, brand) in families)
        {
            for (var page = 1; ; page++)
            {
                if (page > MaxPages) { response.Truncated = true; break; }
                var products = await Typed<IReadOnlyList<ProductResponse>, MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>(
                    () => _client.ProductFamilies.ListProductsForProductFamily(new Req.ProductFamilies.ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = $"handle:{handle}",
                        Page = page,
                        PerPage = PerPage,
                    }, cancellationToken: ct),
                    e => e.TryGetString(out var s) ? s : null);
                foreach (var pr in products)
                {
                    var p = pr.Product;
                    if (p?.Id == null || p.Handle == null || p.ArchivedAt != null) continue;
                    response.Plans.Add(new PlanDto(p.Id.Value, p.Handle, p.Name ?? p.Handle, p.PriceInCents ?? 0,
                        p.Interval, p.IntervalUnit?.Value, brand.Id, brand.Name));
                }
                if (products.Count < PerPage) break;
            }
        }
        return response;
    }

    private async Task<PlanDto> RequireOfferedPlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var plans = await ListPlansAsync(ct);
        var plan = plans.Plans.FirstOrDefault(p => p.Handle == handle.Trim());
        if (plan != null) return plan;
        if (plans.Truncated) throw new BillingException(409, "The plan list could not be read completely; try again later.");
        throw new BillingException(404, $"Plan '{handle}' is not offered.");
    }

    private async Task<HashSet<string>> OfferedFamilyHandlesAsync(CancellationToken ct) =>
        (await BrandFamiliesAsync(ct)).Keys.ToHashSet();

    // ------------------------------------------------------------------ claims

    private async Task ClaimAsync(object claim, string conflictMessage)
    {
        try
        {
            _db.Add(claim);
            await _db.SaveChangesAsync();
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new BillingException(409, conflictMessage, ex);
        }
    }

    private async Task ReleaseAsync(object claim)
    {
        try
        {
            if (_db.Entry(claim).State == EntityState.Detached) _db.Attach(claim);
            _db.Remove(claim);
            await _db.SaveChangesAsync();
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Could not release a claim");
            _db.ChangeTracker.Clear();
        }
    }

    private async Task<T> WithSubscriptionLockAsync<T>(int subscriptionId, string operation, Func<Task<T>> work)
    {
        var claim = new SubscriptionOpClaim { SubscriptionId = subscriptionId, Operation = operation };
        await ClaimAsync(claim, "Another change to this subscription is in progress.");
        try { return await work(); }
        finally { await ReleaseAsync(claim); }
    }

    // ------------------------------------------------------------------ customers / subscriptions

    private async Task<Subscription> ReadOwnedAsync(string shopper, int subscriptionId, CancellationToken ct)
    {
        var sub = await ReadAsync(subscriptionId, ct);
        if (!string.Equals(sub.Customer?.Reference, shopper, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<Subscription> ReadAsync(int subscriptionId, CancellationToken ct)
    {
        var r = await _client.Subscriptions.ReadSubscription(new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct);
        return r.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
    }

    private async Task EnsureCustomerAsync(string shopper, CancellationToken ct)
    {
        try
        {
            await _client.Customers.ReadCustomerByReference(new Req.Customers.ReadCustomerByReferenceRequest { Reference = shopper }, cancellationToken: ct);
            return;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { }

        if (!shopper.Contains('@') || shopper.StartsWith('@') || shopper.EndsWith('@'))
            throw new BillingException(422, "The shopper's email is unknown, so a billing customer cannot be created.");
        var local = shopper[..shopper.IndexOf('@')];
        var parts = local.Split(new[] { '.', '_' }, StringSplitOptions.RemoveEmptyEntries);
        var first = parts.Length > 0 ? parts[0] : local;
        var last = parts.Length > 1 ? string.Join(' ', parts.Skip(1)) : first;
        try
        {
            await Typed<CustomerResponse, MaxioAdvancedBilling.Errors.CreateCustomerError>(
                () => _client.Customers.CreateCustomer(new Req.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = first, LastName = last, Email = shopper, Reference = shopper },
                    },
                }, cancellationToken: ct),
                e => e.TryGetCustomerErrorResponse1(out var b) ? b.ToString() : null);
        }
        catch (SdkConnectionException)
        {
            // Unknown outcome: re-read by the reference we sent.
            await _client.Customers.ReadCustomerByReference(new Req.Customers.ReadCustomerByReferenceRequest { Reference = shopper }, cancellationToken: ct);
        }
    }

    public async Task<SubscriptionDto> SubscribeAsync(string shopper, string? planHandle, CancellationToken ct)
    {
        var plan = await RequireOfferedPlanAsync(planHandle, ct);
        var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
        await EnsureCustomerAsync(shopper, ct);

        var token = Guid.NewGuid().ToString("N");
        var claim = new SubscriptionClaim { ShopperRef = shopper, ProductId = plan.PlanId, Token = token };
        await ClaimAsync(claim, "You already hold a subscription to this plan, or the request is in progress.");
        try
        {
            var body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = plan.Handle,
                    CustomerReference = shopper,
                    PaymentCollectionMethod = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice,
                    Reference = token,
                },
            };
            Subscription created;
            try
            {
                created = (await Typed<SubscriptionResponse, MaxioAdvancedBilling.Errors.CreateSubscriptionError>(
                    () => _client.Subscriptions.CreateSubscription(new Req.Subscriptions.CreateSubscriptionOperationRequest { Body = body }, cancellationToken: ct),
                    e => e.TryGetErrorListResponse1(out var b) ? Errs(b.Errors) : null)).Subscription
                    ?? throw new BillingException(502, "Maxio returned no subscription.");
            }
            catch (SdkConnectionException)
            {
                // Unknown outcome: find the subscription by the reference we sent.
                try
                {
                    created = (await _client.Subscriptions.FindSubscription(new Req.Subscriptions.FindSubscriptionRequest { Reference = token }, cancellationToken: ct)).Subscription
                        ?? throw new BillingException(502, "Subscription outcome unknown; reconcile.");
                }
                catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    await ReleaseAsync(claim);
                    claim = null!;
                    throw new BillingException(502, "Maxio did not create the subscription; try again.");
                }
                catch (SdkConnectionException)
                {
                    claim = null!; // outcome stays unknown: the claim remains so a retry cannot double-subscribe
                    throw new BillingException(409, "The subscription outcome is unknown; check again shortly.");
                }
            }
            if (created.Id is int id)
            {
                var tracked = await _db.SubscriptionClaims.FindAsync(shopper, plan.PlanId);
                if (tracked != null) { tracked.SubscriptionId = id; await _db.SaveChangesAsync(); }
            }
            return await DescribeAsync(created, ct);
        }
        catch (Exception ex) when (claim != null && (ex is ApiException or BillingException))
        {
            // The provider refused: release the claim so the shopper can try again.
            await ReleaseAsync(claim);
            throw;
        }
    }

    public async Task<SubscriptionDto> GetAsync(string shopper, int subscriptionId, CancellationToken ct)
    {
        var sub = await ReadOwnedAsync(shopper, subscriptionId, ct);
        return await DescribeAsync(sub, ct);
    }

    private async Task<SubscriptionDto> DescribeAsync(Subscription sub, CancellationToken ct)
    {
        if (sub.BalanceInCents == null)
            throw new BillingException(502, "Maxio did not report the subscription balance.");
        var owes = sub.BalanceInCents > 0
                   || sub.State == SubscriptionState.PastDue || sub.State == SubscriptionState.Unpaid || sub.State == SubscriptionState.SoftFailure;
        var basis = "complete";
        if (!owes && sub.Id is int id)
        {
            for (var page = 1; !owes; page++)
            {
                if (page > MaxPages) { owes = true; basis = "partial"; break; }
                var list = await _client.Invoices.ListInvoices(new Req.Invoices.ListInvoicesRequest
                {
                    SubscriptionId = id,
                    Status = InvoiceStatus.Open,
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: ct);
                foreach (var inv in list.Invoices)
                {
                    if (inv.DueAmount != null && decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0)
                    { owes = true; break; }
                    if (inv.DueAmount != null && !decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out _))
                    { owes = true; break; }
                }
                if (list.Invoices.Count < PerPage) break;
            }
        }
        return new SubscriptionDto(sub.Id ?? 0, sub.State?.Value ?? "unknown", sub.Product?.Handle, sub.Product?.Id, sub.Product?.Name,
            sub.BalanceInCents.Value, !owes, basis, sub.CanceledAt, sub.NextAssessmentAt);
    }

    // ------------------------------------------------------------------ lifecycle

    private static void RequireState(Subscription sub, string action, params SubscriptionState[] allowed)
    {
        if (sub.State == null || !allowed.Contains(sub.State))
            throw new BillingException(409, $"Cannot {action} a subscription that is {sub.State?.Value ?? "in an unknown state"}.");
    }

    public Task<SubscriptionDto> PauseAsync(string shopper, int id, CancellationToken ct) =>
        WithSubscriptionLockAsync(id, "pause", async () =>
        {
            var sub = await ReadOwnedAsync(shopper, id, ct);
            RequireState(sub, "pause", SubscriptionState.Active, SubscriptionState.Trialing);
            var r = await Typed<SubscriptionResponse, MaxioAdvancedBilling.Errors.PauseSubscriptionError>(
                () => _client.SubscriptionStatus.PauseSubscription(new Req.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var b) ? Errs(b.Errors) : null);
            return await DescribeAsync(r.Subscription ?? await ReadAsync(id, ct), ct);
        });

    public Task<SubscriptionDto> ResumeAsync(string shopper, int id, CancellationToken ct) =>
        WithSubscriptionLockAsync(id, "resume", async () =>
        {
            var sub = await ReadOwnedAsync(shopper, id, ct);
            RequireState(sub, "resume", SubscriptionState.OnHold);
            var r = await Typed<SubscriptionResponse, MaxioAdvancedBilling.Errors.ResumeSubscriptionError>(
                () => _client.SubscriptionStatus.ResumeSubscription(new Req.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var b) ? Errs(b.Errors) : null);
            return await DescribeAsync(r.Subscription ?? await ReadAsync(id, ct), ct);
        });

    public Task<SubscriptionDto> CancelAsync(string shopper, int id, CancellationToken ct) =>
        WithSubscriptionLockAsync(id, "cancel", async () =>
        {
            var sub = await ReadOwnedAsync(shopper, id, ct);
            if (sub.State == SubscriptionState.Canceled || sub.State == SubscriptionState.Expired || sub.State == SubscriptionState.FailedToCreate)
                throw new BillingException(409, $"Cannot cancel a subscription that is {sub.State.Value}.");
            var r = await Typed<SubscriptionResponse, MaxioAdvancedBilling.Errors.CancelSubscriptionError>(
                () => _client.SubscriptionStatus.CancelSubscription(new Req.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id },
                    new RequestOptions { MaxRetries = 0 }, ct),
                e => e.TryGetCancelSubscriptionErrorResponse(out var b) ? b.ToString() : null);
            // Free the plan slot so the shopper can subscribe to the plan again.
            if (sub.Product?.Id is int pid)
            {
                var slot = await _db.SubscriptionClaims.FindAsync(shopper, pid);
                if (slot?.SubscriptionId == id) await ReleaseAsync(slot);
            }
            return await DescribeAsync(r.Subscription ?? await ReadAsync(id, ct), ct);
        });

    private async Task ReclaimPlanSlotAsync(string shopper, int productId, int subscriptionId)
    {
        var claim = new SubscriptionClaim { ShopperRef = shopper, ProductId = productId, Token = "restart", SubscriptionId = subscriptionId };
        await ClaimAsync(claim, "You already hold a subscription to this plan.");
    }

    public Task<SubscriptionDto> RestartAsync(string shopper, int id, CancellationToken ct) =>
        WithSubscriptionLockAsync(id, "restart", async () =>
        {
            var sub = await ReadOwnedAsync(shopper, id, ct);
            RequireState(sub, "restart", SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded);
            var pid = sub.Product?.Id ?? throw new BillingException(409, "The subscription has no plan to restart.");
            var hadSlot = await _db.SubscriptionClaims.FindAsync(shopper, pid);
            SubscriptionClaim? newClaim = null;
            if (hadSlot == null)
            {
                newClaim = new SubscriptionClaim { ShopperRef = shopper, ProductId = pid, Token = "restart", SubscriptionId = id };
                await ClaimAsync(newClaim, "You already hold a subscription to this plan.");
            }
            try
            {
                var r = await Reactivate(id, ct);
                return await DescribeAsync(r.Subscription ?? await ReadAsync(id, ct), ct);
            }
            catch when (newClaim != null)
            {
                await ReleaseAsync(newClaim);
                throw;
            }
        });

    private Task<SubscriptionResponse> Reactivate(int id, CancellationToken ct) =>
        Typed<SubscriptionResponse, MaxioAdvancedBilling.Errors.ReactivateSubscriptionError>(
            () => _client.SubscriptionStatus.ReactivateSubscription(new Req.SubscriptionStatus.ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true },
            }, new RequestOptions { MaxRetries = 0 }, ct),
            e => e.TryGetErrorListResponse1(out var b) ? Errs(b.Errors) : null);

    public Task<SubscriptionDto> SwitchAsync(string shopper, int id, string? planHandle, CancellationToken ct) =>
        WithSubscriptionLockAsync(id, "switch", async () =>
        {
            var plan = await RequireOfferedPlanAsync(planHandle, ct);
            var sub = await ReadOwnedAsync(shopper, id, ct);
            if (sub.Product?.Id == plan.PlanId) throw new BillingException(409, "The subscription is already on that plan.");
            var oldPid = sub.Product?.Id;
            var wasCanceled = sub.State == SubscriptionState.Canceled || sub.State == SubscriptionState.Unpaid || sub.State == SubscriptionState.TrialEnded;
            if (!wasCanceled && sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing && sub.State != SubscriptionState.OnHold)
                throw new BillingException(409, $"Cannot switch a subscription that is {sub.State?.Value ?? "in an unknown state"}.");

            // Claim the target plan slot (a shopper holds at most one live subscription per plan).
            var newClaim = new SubscriptionClaim { ShopperRef = shopper, ProductId = plan.PlanId, Token = "switch", SubscriptionId = id };
            await ClaimAsync(newClaim, "You already hold a subscription to that plan.");
            try
            {
                if (wasCanceled)
                {
                    await Typed<SubscriptionResponse, MaxioAdvancedBilling.Errors.UpdateSubscriptionError>(
                        () => _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = id,
                            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } },
                        }, cancellationToken: ct),
                        e => e.TryGetErrorListResponse1(out var b) ? Errs(b.Errors) : null);
                    await Reactivate(id, ct);
                }
                else
                {
                    if (sub.State == SubscriptionState.OnHold)
                        await Typed<SubscriptionResponse, MaxioAdvancedBilling.Errors.ResumeSubscriptionError>(
                            () => _client.SubscriptionStatus.ResumeSubscription(new Req.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
                            e => e.TryGetErrorListResponse1(out var b) ? Errs(b.Errors) : null);
                    await Typed<SubscriptionResponse, MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError>(
                        () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new Req.SubscriptionProducts.MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = id,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle },
                            },
                        }, new RequestOptions { MaxRetries = 0 }, ct),
                        e => e.TryGetErrorListResponse1(out var b) ? Errs(b.Errors) : null);
                }
            }
            catch
            {
                await ReleaseAsync(newClaim);
                throw;
            }
            if (oldPid is int op)
            {
                var old = await _db.SubscriptionClaims.FindAsync(shopper, op);
                if (old?.SubscriptionId == id) await ReleaseAsync(old);
            }
            var now = await ReadAsync(id, ct);
            if (now.Product?.Handle != plan.Handle)
                throw new BillingException(502, "Maxio did not apply the plan switch.");
            return await DescribeAsync(now, ct);
        });

    // ------------------------------------------------------------------ usage

    public async Task<UsageResponse> UsageAsync(string shopper, int id, string? date, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(date) || !DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be given as yyyy-MM-dd.");
        await ReadOwnedAsync(shopper, id, ct);
        var components = await _client.SubscriptionComponents.ListSubscriptionComponents(
            new Req.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct);
        var response = new UsageResponse(id, date, new List<ComponentUsageDto>());
        var since = new DateTimeOffset(day.AddDays(-1), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2), TimeSpan.Zero);
        foreach (var c in components.Select(x => x.Component).Where(c => c?.ComponentId != null && c.Kind == ComponentKind.MeteredComponent && c.ArchivedAt == null))
        {
            var records = new List<UsageRecordDto>();
            decimal total = 0;
            var truncated = false;
            for (var page = 1; ; page++)
            {
                if (page > MaxPages) { truncated = true; break; }
                var usages = await _client.SubscriptionComponents.ListUsages(new Req.SubscriptionComponents.ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = c!.ComponentId!.Value,
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PerPage,
                }, cancellationToken: ct);
                foreach (var u in usages.Select(x => x.Usage))
                {
                    if (u?.CreatedAt == null || u.CreatedAt.Value.Date != day.Date) continue;
                    var q = QuantityOf(u.Quantity);
                    total += q ?? 0;
                    records.Add(new UsageRecordDto(u.Id, u.CreatedAt, q?.ToString(CultureInfo.InvariantCulture), u.Memo));
                }
                if (usages.Count < PerPage) break;
            }
            response.Components.Add(new ComponentUsageDto(c!.ComponentId, c.ComponentHandle, c.Name, c.UnitName, total, truncated, records));
        }
        return response;
    }

    private static decimal? QuantityOf(Quantity1? q)
    {
        if (q == null) return null;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return null;
    }

    // ------------------------------------------------------------------ staff

    private static string Slug(string name) => Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    public async Task<PlanDto> CreatePlanAsync(CreatePlanRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Name)) throw new BillingException(400, "name is required.");
        if (request.MonthlyPrice <= 0 || decimal.Round(request.MonthlyPrice, 2) != request.MonthlyPrice)
            throw new BillingException(400, "monthlyPrice must be positive with at most two decimals.");
        var slug = Slug(request.Name);
        if (slug.Length == 0) throw new BillingException(400, "name must contain letters or digits.");
        var brand = await _brands.GetByIdAsync(request.BrandId, ct)
                    ?? throw new BillingException(400, $"Brand {request.BrandId} is not in the catalog.");

        var familyHandle = await EnsureFamilyAsync(brand, ct);
        var claim = new PlanClaim { BrandId = brand.Id, NormalizedName = slug };
        await ClaimAsync(claim, $"A plan named '{request.Name}' already exists for this brand.");
        var handle = $"eshop-plan-{brand.Id}-{slug}";
        try
        {
            ProductResponse created;
            try
            {
                created = await Typed<ProductResponse, MaxioAdvancedBilling.Errors.CreateProductError>(
                    () => _client.Products.CreateProduct(new Req.Products.CreateProductRequest
                    {
                        ProductFamilyId = $"handle:{familyHandle}",
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = request.Name.Trim(),
                                Description = request.Name.Trim(),
                                PriceInCents = (long)decimal.Round(request.MonthlyPrice * 100),
                                Interval = 1,
                                IntervalUnit = IntervalUnit.Month,
                                Handle = handle,
                            },
                        },
                    }, cancellationToken: ct),
                    e => e.TryGetErrorListResponse1(out var b) ? Errs(b.Errors) : null);
            }
            catch (SdkConnectionException)
            {
                // Unknown outcome: look the product up by its deterministic handle.
                created = await _client.Products.ReadProductByHandle(new Req.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct);
            }
            var p = created.Product;
            return new PlanDto(p.Id ?? 0, p.Handle ?? handle, p.Name ?? request.Name, p.PriceInCents ?? 0, p.Interval, p.IntervalUnit?.Value, brand.Id, brand.Brand);
        }
        catch (Exception ex) when (ex is ApiException or BillingException)
        {
            await ReleaseAsync(claim);
            throw;
        }
    }

    private async Task<string> EnsureFamilyAsync(CatalogBrand brand, CancellationToken ct)
    {
        var handle = FamilyHandle(brand.Id);
        if (await FamilyExistsAsync(handle, ct)) return handle;
        var claim = new BrandFamilyClaim { BrandId = brand.Id };
        try
        {
            await ClaimAsync(claim, "family claim lost");
        }
        catch (BillingException)
        {
            // Another request is creating it; use theirs once it is visible.
            for (var i = 0; i < 5; i++)
            {
                if (await FamilyExistsAsync(handle, ct)) return handle;
                await Task.Delay(500, ct);
            }
            throw new BillingException(409, "The brand's product family is being created; try again.");
        }
        try
        {
            await Typed<ProductFamilyResponse, MaxioAdvancedBilling.Errors.CreateProductFamilyError>(
                () => _client.ProductFamilies.CreateProductFamily(new Req.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = $"eShop brand: {brand.Brand}", Handle = handle },
                    },
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var b) ? Errs(b.Errors) : null);
        }
        catch (Exception ex) when (ex is BillingException or SdkConnectionException)
        {
            if (!await FamilyExistsAsync(handle, ct)) { await ReleaseAsync(claim); throw; }
        }
        return handle;
    }

    private async Task<bool> FamilyExistsAsync(string handle, CancellationToken ct)
    {
        var families = await _client.ProductFamilies.ListProductFamilies(new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct);
        return families.Any(f => f.ProductFamily?.Handle == handle && f.ProductFamily.ArchivedAt == null);
    }

    public async Task<object> AddCurrencyPriceAsync(int planId, CurrencyPriceRequest request, CancellationToken ct)
    {
        var currency = request.Currency?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(currency) || currency.Length != 3) throw new BillingException(400, "currency must be a three-letter ISO code.");
        if (request.Price <= 0) throw new BillingException(400, "price must be positive.");
        if (decimal.Round(request.Price, 0) != request.Price)
            throw new BillingException(400, "price must be a whole number of currency units.");

        var product = (await _client.Products.ReadProduct(new Req.Products.ReadProductRequest { ProductId = planId }, cancellationToken: ct)).Product;
        var offered = await OfferedFamilyHandlesAsync(ct);
        if (product.ArchivedAt != null || product.ProductFamily?.Handle == null || !offered.Contains(product.ProductFamily.Handle))
            throw new BillingException(404, "Plan not found.");
        var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(409, $"{currency} is the site's primary currency; the plan's own price is already in it.");
        if (site.NonPrimaryCurrencies == null || !site.NonPrimaryCurrencies.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(422, $"{currency} is not a currency enabled on the billing site.");
        var pricePointId = product.DefaultProductPricePointId ?? throw new BillingException(409, "The plan has no default price point.");
        var pp = (await _client.ProductPricePoints.ReadProductPricePoint(new Req.ProductPricePoints.ReadProductPricePointRequest
        {
            ProductId = planId,
            PricePointId = pricePointId,
            CurrencyPrices = true,
        }, cancellationToken: ct)).PricePoint;
        if (pp.Type == PricePointType.Custom) throw new BillingException(409, "Custom price points cannot take currency prices.");
        if (pp.CurrencyPrices?.Any(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase)) == true)
            throw new BillingException(409, $"The plan already has a {currency} price.");

        var claim = new CurrencyPriceClaim { ProductId = planId, Currency = currency };
        await ClaimAsync(claim, $"A {currency} price for this plan is being created or already exists.");
        try
        {
            CurrencyPricesResponse result;
            try
            {
                result = await Typed<CurrencyPricesResponse, MaxioAdvancedBilling.Errors.CreateProductCurrencyPricesError>(
                    () => _client.ProductPricePoints.CreateProductCurrencyPrices(new Req.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = new[]
                            {
                                new CreateProductCurrencyPrice { Currency = currency, Price = (int)request.Price, Role = CurrencyPriceRole.Baseline },
                            },
                        },
                    }, cancellationToken: ct),
                    e => e.TryGetErrorArrayMapResponse1(out var b) ? b.ToString() : null);
            }
            catch (SdkConnectionException)
            {
                var again = (await _client.ProductPricePoints.ReadProductPricePoint(new Req.ProductPricePoints.ReadProductPricePointRequest
                {
                    ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true,
                }, cancellationToken: ct)).PricePoint;
                result = new CurrencyPricesResponse { CurrencyPrices = again.CurrencyPrices?.Where(c => c.Currency == currency).ToList() ?? new List<CurrencyPrice>() };
                if (result.CurrencyPrices.Count == 0) { await ReleaseAsync(claim); throw new BillingException(502, "Maxio did not store the currency price; try again."); }
            }
            return new
            {
                planId,
                prices = result.CurrencyPrices.Select(c => new { currency = c.Currency, price = c.Price, formatted = c.FormattedPrice }).ToList(),
            };
        }
        catch (Exception ex) when (ex is ApiException or BillingException)
        {
            await ReleaseAsync(claim);
            throw;
        }
    }

    public Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(date) || !DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be given as yyyy-MM-dd.");
        if (day.Date <= DateTime.UtcNow.Date)
            throw new BillingException(400, "date must be in the future.");
        return WithSubscriptionLockAsync(id, "next-billing-date", async () =>
        {
            var sub = await ReadAsync(id, ct);
            var offered = await OfferedFamilyHandlesAsync(ct);
            if (sub.Product?.ProductFamily?.Handle == null || !offered.Contains(sub.Product.ProductFamily.Handle))
                throw new BillingException(404, "Subscription not found.");
            RequireState(sub, "change the billing date of", SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue, SubscriptionState.SoftFailure);
            var anchor = sub.NextAssessmentAt ?? sub.CurrentPeriodEndsAt
                         ?? throw new BillingException(409, "The subscription has no scheduled billing time to move.");
            var target = new DateTimeOffset(day.Date + anchor.TimeOfDay, anchor.Offset);
            var r = await Typed<SubscriptionResponse, MaxioAdvancedBilling.Errors.UpdateSubscriptionError>(
                () => _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } },
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var b) ? Errs(b.Errors) : null);
            var after = r.Subscription ?? await ReadAsync(id, ct);
            if (after.CurrentPeriodEndsAt?.Date != day.Date)
            {
                // Unknown outcome of the write: confirm with a fresh read before declaring failure.
                after = await ReadAsync(id, ct);
                if (after.CurrentPeriodEndsAt?.Date != day.Date)
                    throw new BillingException(502, "Maxio did not apply the billing date.");
            }
            return await DescribeAsync(after, ct);
        });
    }
}
