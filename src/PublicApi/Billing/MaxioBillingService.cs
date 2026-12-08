using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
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
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, decimal Price, string? Interval, int BrandId, string? Brand);
public record SubscriptionDto(int SubscriptionId, string PlanHandle, string? PlanName, string? State, bool Paid, long? BalanceInCents,
    DateTimeOffset? NextBillingDate, bool Canceled, bool OnHold);
public record UsageEntryDto(long? Id, DateTimeOffset? CreatedAt, string? Quantity, string? Memo);
public record ComponentUsageDto(int ComponentId, string? Name, string? UnitName, decimal TotalQuantity, bool TotalIsPartial, bool Truncated, List<UsageEntryDto> Entries);
public record UsageDto(int SubscriptionId, string Date, string TimeZoneNote, bool Truncated, List<ComponentUsageDto> Components);
public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);
public record NextBillingDto(int SubscriptionId, DateTimeOffset? NextBillingDate, string Note);

/// <summary>Owns every call to Maxio and the single exception ladder that turns SDK failures into app statuses.</summary>
public class MaxioBillingService
{
    public const string FamilyHandle = "eshop-plans";
    private const int PageSize = 200;
    private const int PageCap = 50;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBillingService> _log;

    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    public MaxioBillingService(MaxioAdvancedBillingClient client, CatalogContext db, UserManager<ApplicationUser> users,
        ILogger<MaxioBillingService> log)
    {
        _client = client;
        _db = db;
        _users = users;
        _log = log;
    }

    // ───────────────────────── exception ladder ─────────────────────────

    /// <summary>A write whose connection failed after Maxio may have acted.</summary>
    private sealed class UnknownOutcomeException : MaxioBillingException
    {
        public UnknownOutcomeException(Exception inner) : base(502, "The billing provider did not confirm the outcome; do not retry blindly, check the resource first.", inner) { }
    }

    private static MaxioBillingException Map(int status, string? detail, Exception inner)
    {
        var reason = string.IsNullOrWhiteSpace(detail) ? "the billing provider refused the request" : detail;
        return status switch
        {
            401 or 403 => new MaxioBillingException(502, "Billing provider unavailable.", inner),
            429 => new MaxioBillingException(503, "Billing provider is busy; try again shortly.", inner),
            404 => new MaxioBillingException(404, $"Not found at the billing provider: {reason}", inner),
            400 or 422 => new MaxioBillingException(422, $"Billing provider refused: {reason}", inner),
            >= 400 and < 500 => new MaxioBillingException(422, $"Billing provider refused: {reason}", inner),
            _ => new MaxioBillingException(502, "Billing provider error.", inner),
        };
    }

    private async Task<T> Call<T, TError>(Func<Task<T>> op, Func<TError, string?>? describe, bool write) where TError : class
    {
        try
        {
            return await op();
        }
        catch (ApiException<TError> ex)
        {
            string? detail = null;
            try { detail = describe?.Invoke(ex.Error); } catch (Exception) { /* detail is best effort */ }
            _log.LogWarning("Maxio {Method} answered {Status}", ex.Method, (int)ex.StatusCode);
            throw Map((int)ex.StatusCode, detail, ex);
        }
        catch (ApiException<RawError> ex)
        {
            _log.LogWarning("Maxio {Method} answered {Status}", ex.Method, (int)ex.StatusCode);
            throw Map((int)ex.StatusCode, null, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _log.LogError(ex, "Maxio returned an unreadable body");
            var s = (int)ex.StatusCode;
            if (s >= 400 && s < 500) throw Map(s, null, ex);
            throw write ? new UnknownOutcomeException(ex) : new MaxioBillingException(502, "Billing provider returned an unreadable response.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _log.LogError(ex, "Maxio timed out");
            throw write ? new UnknownOutcomeException(ex) : new MaxioBillingException(502, "Billing provider did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _log.LogError(ex, "Maxio unreachable");
            throw write ? new UnknownOutcomeException(ex) : new MaxioBillingException(502, "Billing provider unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "Maxio credentials missing or rejected");
            throw new MaxioBillingException(502, "Billing provider unavailable.", ex);
        }
    }

    private Task<T> Read<T>(Func<Task<T>> op) => Call<T, RawError>(op, null, false);
    private Task<T> ReadA<T, TE>(Func<Task<T>> op, Func<TE, string?>? d = null) where TE : class => Call(op, d, false);
    private Task<T> Write<T, TE>(Func<Task<T>> op, Func<TE, string?>? d = null) where TE : class => Call(op, d, true);

    private static string? Msgs(ErrorListResponse1? b) => b == null ? null : string.Join("; ", b.Errors);

    private static string? ListMsg(Func<ErrorListResponse1?> get) => Msgs(get());

    private static string? FromArrayMap(ErrorArrayMapResponse1? b) =>
        b?.Errors == null ? null : string.Join("; ", b.Errors.Select(kv => $"{kv.Key}: {kv.Value}"));

    /// <summary>One 30 s budget for a whole request (5xx retries on reads included).</summary>
    private static async Task<T> Bounded<T>(CancellationToken ct, Func<CancellationToken, Task<T>> body)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            return await body(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new MaxioBillingException(502, "Billing provider did not answer in time.");
        }
    }

    // ───────────────────────── helpers ─────────────────────────

    /// <summary>SQL Server raises DbUpdateException for a duplicate key; the in-memory provider raises ArgumentException.</summary>
    private static bool IsDuplicateKey(Exception ex) => ex is DbUpdateException or ArgumentException;

    private static MaxioBillingException Fail(int status, string message) => new(status, message);

    private static bool IsState(SubscriptionState? s, SubscriptionState target) => s != null && s == target;

    private static string StateOf(Subscription s) => s.State?.ToString() ?? "unknown";

    private async Task<Subscription> ReadSub(int id, CancellationToken ct)
    {
        var r = await Read(() => _client.Subscriptions.ReadSubscription(
            new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return r.Subscription ?? throw Fail(502, "Billing provider returned no subscription.");
    }

    private async Task<PlanSubscription> LoadOwned(string buyer, int id)
    {
        var row = await _db.PlanSubscriptions.AsNoTracking().FirstOrDefaultAsync(x => x.MaxioSubscriptionId == id && x.BuyerId == buyer);
        return row ?? throw Fail(404, "Subscription not found.");
    }

    private async Task<PlanSubscription> LoadManaged(int id)
    {
        var row = await _db.PlanSubscriptions.AsNoTracking().FirstOrDefaultAsync(x => x.MaxioSubscriptionId == id);
        return row ?? throw Fail(404, "Not a subscription managed by this shop.");
    }

    private async Task<Subscription> ReadOwnedSub(string buyer, int id, CancellationToken ct)
    {
        await LoadOwned(buyer, id);
        var sub = await ReadSub(id, ct);
        var link = await _db.MaxioCustomerLinks.AsNoTracking().FirstOrDefaultAsync(x => x.BuyerId == buyer);
        if (link == null || sub.Customer?.Id != link.MaxioCustomerId) throw Fail(404, "Subscription not found.");
        return sub;
    }

    // ───────────────────────── plans ─────────────────────────

    private record OfferedPlan(BillingPlan Plan, Product Product);

    /// <summary>The set of plans this shop offers: an app plan row whose Maxio product is still live. Fails rather than returning a cut-off set.</summary>
    private async Task<List<OfferedPlan>> OfferedPlans(CancellationToken ct)
    {
        var plans = await _db.BillingPlans.AsNoTracking().Where(p => p.ProductId != null).ToListAsync(ct);
        var products = new List<Product>();
        for (var page = 1; ; page++)
        {
            if (page > PageCap) throw Fail(502, "Plan catalog too large to read.");
            var batch = await Read(() => _client.Products.ListProducts(
                new MaxioAdvancedBilling.Requests.Products.ListProductsRequest { Page = page, PerPage = PageSize }, cancellationToken: ct));
            products.AddRange(batch.Select(b => b.Product));
            if (batch.Count < PageSize) break;
        }
        var byId = products.Where(p => p.Id != null && p.ArchivedAt == null).ToDictionary(p => p.Id!.Value);
        return plans.Where(p => byId.ContainsKey(p.ProductId!.Value)).Select(p => new OfferedPlan(p, byId[p.ProductId!.Value]))
            .OrderBy(o => o.Plan.Name).ToList();
    }

    public Task<List<PlanDto>> ListPlans(CancellationToken ct) => Bounded(ct, async t =>
    {
        var offered = await OfferedPlans(t);
        var brands = await _db.CatalogBrands.AsNoTracking().ToDictionaryAsync(b => b.Id, b => b.Brand, t);
        return offered.Select(o => new PlanDto(o.Plan.ProductId!.Value, o.Plan.Handle, o.Plan.Name,
            (o.Product.PriceInCents ?? 0) / 100m,
            o.Product.Interval != null ? $"{o.Product.Interval} {o.Product.IntervalUnit}" : null,
            o.Plan.CatalogBrandId, brands.GetValueOrDefault(o.Plan.CatalogBrandId))).ToList();
    });

    // ───────────────────────── customer ─────────────────────────

    private async Task<int> GetOrCreateCustomer(string buyer, CancellationToken ct)
    {
        var link = await _db.MaxioCustomerLinks.FirstOrDefaultAsync(x => x.BuyerId == buyer, ct);
        if (link != null && link.MaxioCustomerId != 0) return link.MaxioCustomerId;

        if (link == null)
        {
            link = new MaxioCustomerLink { BuyerId = buyer, MaxioCustomerId = 0 };
            _db.MaxioCustomerLinks.Add(link);
            try { await _db.SaveChangesAsync(ct); }
            catch (Exception ex) when (IsDuplicateKey(ex))
            {
                _db.Entry(link).State = EntityState.Detached;
                // lost the claim: wait for the winner to finish
                for (var i = 0; i < 20; i++)
                {
                    var other = await _db.MaxioCustomerLinks.AsNoTracking().FirstOrDefaultAsync(x => x.BuyerId == buyer, ct);
                    if (other != null && other.MaxioCustomerId != 0) return other.MaxioCustomerId;
                    await Task.Delay(500, ct);
                }
                throw Fail(409, "Your billing account is being set up; try again.");
            }
        }

        // Look the reference up first, never create a second customer.
        int? customerId = null;
        try
        {
            var found = await Read(() => _client.Customers.ReadCustomerByReference(
                new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = buyer }, cancellationToken: ct));
            customerId = found.Customer?.Id;
        }
        catch (MaxioBillingException ex) when (ex.StatusCode == 404 && ex.InnerException is ApiException<RawError>) { /* a real miss */ }

        if (customerId == null)
        {
            var user = await _users.FindByNameAsync(buyer);
            var email = user?.Email ?? (buyer.Contains('@') ? buyer : null);
            if (string.IsNullOrWhiteSpace(email))
            {
                _db.MaxioCustomerLinks.Remove(link);
                await _db.SaveChangesAsync(ct);
                throw Fail(422, "Your account has no e-mail address, so a billing account cannot be created.");
            }
            var local = email.Split('@')[0];
            try
            {
                var created = await Write<CustomerResponse, CreateCustomerError>(() => _client.Customers.CreateCustomer(
                    new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer { FirstName = local, LastName = local, Email = email, Reference = buyer }
                        }
                    }, NoRetry, ct), e => null);
                customerId = created.Customer?.Id;
            }
            catch (UnknownOutcomeException)
            {
                // settle by re-reading with the reference
                try
                {
                    var found = await Read(() => _client.Customers.ReadCustomerByReference(
                        new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = buyer }, cancellationToken: ct));
                    customerId = found.Customer?.Id;
                }
                catch (MaxioBillingException) { }
                if (customerId == null) throw;
            }
            catch (MaxioBillingException)
            {
                _db.MaxioCustomerLinks.Remove(link);
                await _db.SaveChangesAsync(ct);
                throw;
            }
        }
        if (customerId == null) throw Fail(502, "Billing provider returned no customer.");
        link.MaxioCustomerId = customerId.Value;
        await _db.SaveChangesAsync(ct);
        return customerId.Value;
    }

    // ───────────────────────── subscribe ─────────────────────────

    public Task<SubscriptionDto> Subscribe(string buyer, string? planHandle, CancellationToken ct) => Bounded(ct, async t =>
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw Fail(400, "planHandle is required.");
        var handle = planHandle.Trim();
        var offered = (await OfferedPlans(t)).FirstOrDefault(o => o.Plan.Handle == handle)
                      ?? throw Fail(422, "That plan is not offered.");

        var customerId = await GetOrCreateCustomer(buyer, t);

        // Claim first (PK refuses the second); a claim left by an unknown outcome is settled before deciding.
        var claim = new PlanSubscriptionClaim { BuyerId = buyer, PlanHandle = handle };
        _db.PlanSubscriptionClaims.Add(claim);
        try { await _db.SaveChangesAsync(t); }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            _db.Entry(claim).State = EntityState.Detached;
            var existing = await _db.PlanSubscriptionClaims.FirstOrDefaultAsync(c => c.BuyerId == buyer && c.PlanHandle == handle, t);
            if (existing?.MaxioSubscriptionId == null && existing != null)
            {
                var settled = await FindSubscription(customerId, handle, t);
                if (settled == null) throw Fail(409, "A subscription to this plan is being created; check again shortly.");
                await RecordSubscription(buyer, handle, settled.Id!.Value, t);
                return await BuildDto(settled, handle, offered.Plan.Name, t);
            }
            throw Fail(409, "You already hold a subscription to this plan (restart or switch it instead).");
        }

        var site = await Read(() => _client.Sites.ReadSite(cancellationToken: t));
        var method = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        Subscription sub;
        try
        {
            var resp = await Write<SubscriptionResponse, CreateSubscriptionError>(() => _client.Subscriptions.CreateSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method
                        }
                    }
                }, NoRetry, t), e => e.TryGetErrorListResponse1(out var b) ? Msgs(b) : null);
            sub = resp.Subscription ?? throw Fail(502, "Billing provider returned no subscription.");
        }
        catch (UnknownOutcomeException)
        {
            var settled = await TrySettle(() => FindSubscription(customerId, handle, t));
            if (settled == null) throw; // claim stays in the unknown state
            await RecordSubscription(buyer, handle, settled.Id!.Value, t);
            return await BuildDto(settled, handle, offered.Plan.Name, t);
        }
        catch (MaxioBillingException)
        {
            _db.PlanSubscriptionClaims.Remove(await _db.PlanSubscriptionClaims.FirstAsync(c => c.BuyerId == buyer && c.PlanHandle == handle, t));
            await _db.SaveChangesAsync(t);
            throw;
        }
        await RecordSubscription(buyer, handle, sub.Id!.Value, t);
        return await BuildDto(sub, handle, offered.Plan.Name, t);
    });

    private static async Task<Subscription?> TrySettle(Func<Task<Subscription?>> f)
    {
        try { return await f(); } catch (MaxioBillingException) { return null; }
    }

    private async Task<Subscription?> FindSubscription(int customerId, string handle, CancellationToken ct)
    {
        var list = await Read(() => _client.Customers.ListCustomerSubscriptions(
            new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct));
        var known = await _db.PlanSubscriptions.AsNoTracking().Select(p => p.MaxioSubscriptionId).ToListAsync(ct);
        return list.Select(l => l.Subscription).Where(s => s?.Id != null && s.Product?.Handle == handle && !known.Contains(s.Id.Value))
            .OrderByDescending(s => s!.CreatedAt).FirstOrDefault();
    }

    private async Task RecordSubscription(string buyer, string handle, int subscriptionId, CancellationToken ct)
    {
        _db.PlanSubscriptions.Add(new PlanSubscription { MaxioSubscriptionId = subscriptionId, BuyerId = buyer, PlanHandle = handle, CreatedAt = DateTimeOffset.UtcNow });
        var claim = await _db.PlanSubscriptionClaims.FirstAsync(c => c.BuyerId == buyer && c.PlanHandle == handle, ct);
        claim.MaxioSubscriptionId = subscriptionId;
        await _db.SaveChangesAsync(ct);
    }

    // ───────────────────────── paid / dto ─────────────────────────

    private static readonly SubscriptionState[] OwingStates =
    {
        SubscriptionState.PastDue, SubscriptionState.Unpaid, SubscriptionState.SoftFailure, SubscriptionState.Suspended,
        SubscriptionState.Pending, SubscriptionState.FailedToCreate
    };

    private async Task<bool> IsPaid(Subscription sub, CancellationToken ct)
    {
        if (sub.BalanceInCents is not 0) return false;
        if (sub.State == null || OwingStates.Any(s => sub.State == s)) return false;
        for (var page = 1; ; page++)
        {
            if (page > PageCap) throw Fail(502, "Could not read all invoices to decide whether the subscription is paid.");
            var r = await Read(() => _client.Invoices.ListInvoices(new MaxioAdvancedBilling.Requests.Invoices.ListInvoicesRequest
            {
                SubscriptionId = sub.Id, Status = InvoiceStatus.Open, Page = page, PerPage = PageSize
            }, cancellationToken: ct));
            foreach (var inv in r.Invoices)
            {
                if (!decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) || due > 0) return false;
            }
            if (r.Invoices.Count < PageSize) break;
        }
        return true;
    }

    private async Task<SubscriptionDto> BuildDto(Subscription sub, string planHandle, string? planName, CancellationToken ct)
    {
        var paid = await IsPaid(sub, ct);
        return new SubscriptionDto(sub.Id!.Value, sub.Product?.Handle ?? planHandle, sub.Product?.Name ?? planName, sub.State?.ToString(), paid,
            sub.BalanceInCents, sub.CurrentPeriodEndsAt, IsState(sub.State, SubscriptionState.Canceled), IsState(sub.State, SubscriptionState.OnHold));
    }

    public Task<SubscriptionDto> GetSubscription(string buyer, int id, CancellationToken ct) => Bounded(ct, async t =>
    {
        var sub = await ReadOwnedSub(buyer, id, t);
        return await BuildDto(sub, "", null, t);
    });

    // ───────────────────────── status changes ─────────────────────────

    private static string? CancelMsg(CancelSubscriptionError e) => null;

    public Task<SubscriptionDto> Pause(string buyer, int id, CancellationToken ct) => Bounded(ct, async t =>
    {
        var sub = await ReadOwnedSub(buyer, id, t);
        if (!(IsState(sub.State, SubscriptionState.Active) || IsState(sub.State, SubscriptionState.Trialing)))
            throw Fail(409, $"A subscription in state '{StateOf(sub)}' cannot be paused.");
        if (sub.CurrentPeriodEndsAt != null && sub.CurrentPeriodEndsAt.Value - DateTimeOffset.UtcNow < TimeSpan.FromHours(24))
            throw Fail(409, "A subscription cannot be paused within 24 hours of its renewal.");
        return await AfterStatusCall(id, t, () => Write<SubscriptionResponse, PauseSubscriptionError>(() => _client.SubscriptionStatus.PauseSubscription(
            new MaxioAdvancedBilling.Requests.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, NoRetry, t),
            e => e.TryGetErrorListResponse1(out var b) ? Msgs(b) : null));
    });

    public Task<SubscriptionDto> Resume(string buyer, int id, CancellationToken ct) => Bounded(ct, async t =>
    {
        var sub = await ReadOwnedSub(buyer, id, t);
        if (!IsState(sub.State, SubscriptionState.OnHold))
            throw Fail(409, IsState(sub.State, SubscriptionState.Canceled)
                ? "A cancelled subscription cannot be resumed; restart it instead."
                : $"Only a paused subscription can be resumed (state is '{StateOf(sub)}').");
        return await AfterStatusCall(id, t, () => Write<SubscriptionResponse, ResumeSubscriptionError>(() => _client.SubscriptionStatus.ResumeSubscription(
            new MaxioAdvancedBilling.Requests.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, t),
            e => e.TryGetErrorListResponse1(out var b) ? Msgs(b) : null));
    });

    public Task<SubscriptionDto> Cancel(string buyer, int id, CancellationToken ct) => Bounded(ct, async t =>
    {
        var sub = await ReadOwnedSub(buyer, id, t);
        if (IsState(sub.State, SubscriptionState.Canceled)) throw Fail(409, "The subscription is already cancelled.");
        return await AfterStatusCall(id, t, () => Write<SubscriptionResponse, CancelSubscriptionError>(() => _client.SubscriptionStatus.CancelSubscription(
            new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, NoRetry, t), null));
    });

    public Task<SubscriptionDto> Restart(string buyer, int id, CancellationToken ct) => Bounded(ct, async t =>
    {
        var sub = await ReadOwnedSub(buyer, id, t);
        if (!IsState(sub.State, SubscriptionState.Canceled))
            throw Fail(409, IsState(sub.State, SubscriptionState.OnHold)
                ? "The subscription is paused; resume it instead."
                : $"Only a cancelled subscription can be restarted (state is '{StateOf(sub)}').");
        return await AfterStatusCall(id, t, () => Write<SubscriptionResponse, ReactivateSubscriptionError>(() => _client.SubscriptionStatus.ReactivateSubscription(
            new MaxioAdvancedBilling.Requests.SubscriptionStatus.ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true, Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true) }
            }, NoRetry, t), e => e.TryGetErrorListResponse1(out var b) ? Msgs(b) : null));
    });

    private async Task<SubscriptionDto> AfterStatusCall(int id, CancellationToken t, Func<Task<SubscriptionResponse>> call)
    {
        try { await call(); }
        catch (UnknownOutcomeException) { /* settled below by re-reading */ }
        var sub = await ReadSub(id, t);
        var row = await _db.PlanSubscriptions.AsNoTracking().FirstAsync(p => p.MaxioSubscriptionId == id, t);
        return await BuildDto(sub, row.PlanHandle, null, t);
    }

    // ───────────────────────── switch ─────────────────────────

    public Task<SubscriptionDto> Switch(string buyer, int id, string? planHandle, CancellationToken ct) => Bounded(ct, async t =>
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw Fail(400, "planHandle is required.");
        var target = planHandle.Trim();
        var row = await LoadOwned(buyer, id);
        var offered = (await OfferedPlans(t)).FirstOrDefault(o => o.Plan.Handle == target) ?? throw Fail(422, "That plan is not offered.");
        var sub = await ReadOwnedSub(buyer, id, t);
        if (sub.Product?.Handle == target) throw Fail(409, "The subscription is already on that plan.");

        var claim = new PlanSubscriptionClaim { BuyerId = buyer, PlanHandle = target, MaxioSubscriptionId = id };
        _db.PlanSubscriptionClaims.Add(claim);
        try { await _db.SaveChangesAsync(t); }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw Fail(409, "You already hold a subscription to that plan.");
        }

        try
        {
            if (IsState(sub.State, SubscriptionState.Active) || IsState(sub.State, SubscriptionState.Trialing))
            {
                await Write<SubscriptionResponse, MigrateSubscriptionProductError>(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = target } }
                    }, NoRetry, t), e => e.TryGetErrorListResponse1(out var b) ? Msgs(b) : null);
            }
            else
            {
                await Write<SubscriptionResponse, UpdateSubscriptionError>(() => _client.Subscriptions.UpdateSubscription(
                    new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = target } }
                    }, NoRetry, t), e => e.TryGetErrorListResponse1(out var b) ? Msgs(b) : null);
            }
        }
        catch (UnknownOutcomeException) { /* verified by the re-read below */ }
        catch (MaxioBillingException)
        {
            await ReleaseClaim(buyer, target);
            throw;
        }

        var after = await ReadSub(id, t);
        if (after.Product?.Handle != target)
        {
            await ReleaseClaim(buyer, target);
            throw Fail(502, "The plan change was not applied by the billing provider.");
        }
        var tracked = await _db.PlanSubscriptions.FirstAsync(p => p.MaxioSubscriptionId == id, t);
        var oldHandle = tracked.PlanHandle;
        tracked.PlanHandle = target;
        var old = await _db.PlanSubscriptionClaims.FirstOrDefaultAsync(c => c.BuyerId == buyer && c.PlanHandle == oldHandle, t);
        if (old != null) _db.PlanSubscriptionClaims.Remove(old);
        await _db.SaveChangesAsync(t);
        return await BuildDto(after, target, offered.Plan.Name, t);
    });

    private async Task ReleaseClaim(string buyer, string handle)
    {
        var c = await _db.PlanSubscriptionClaims.FirstOrDefaultAsync(x => x.BuyerId == buyer && x.PlanHandle == handle);
        if (c != null) { _db.PlanSubscriptionClaims.Remove(c); await _db.SaveChangesAsync(); }
    }

    // ───────────────────────── usage ─────────────────────────

    public Task<UsageDto> Usage(string buyer, int id, string? date, CancellationToken ct) => Bounded(ct, async t =>
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw Fail(400, "date is required, formatted yyyy-MM-dd.");
        await ReadOwnedSub(buyer, id, t);

        var comps = await Read(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t));
        var result = new List<ComponentUsageDto>();
        var anyTruncated = false;
        foreach (var c in comps.Select(c => c.Component).Where(c => c?.ComponentId != null && c.Kind == ComponentKind.MeteredComponent))
        {
            var entries = new List<UsageEntryDto>();
            var truncated = false;
            decimal total = 0; var partial = false;
            for (var page = 1; ; page++)
            {
                if (page > PageCap) { truncated = true; break; }
                var batch = await Read(() => _client.SubscriptionComponents.ListUsages(
                    new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = c!.ComponentId!.Value,
                        SinceDate = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                        UntilDate = new DateTimeOffset(day.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                        Page = page,
                        PerPage = PageSize
                    }, cancellationToken: t));
                foreach (var u in batch.Select(b => b.Usage))
                {
                    // site-local calendar day; drops the inclusive until_date overlap
                    if (u?.CreatedAt == null || DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day) continue;
                    string? q = null;
                    if (u.Quantity != null && u.Quantity.TryGetInt(out var qi)) { q = qi.ToString(CultureInfo.InvariantCulture); total += qi; }
                    else if (u.Quantity != null && u.Quantity.TryGetString(out var qs) && decimal.TryParse(qs, NumberStyles.Number, CultureInfo.InvariantCulture, out var qd)) { q = qs; total += qd; }
                    else { partial = true; }
                    entries.Add(new UsageEntryDto(u.Id, u.CreatedAt, q, u.Memo));
                }
                if (batch.Count < PageSize) break;
            }
            anyTruncated |= truncated;
            result.Add(new ComponentUsageDto(c!.ComponentId!.Value, c.Name, c.UnitName, total, partial, truncated, entries));
        }
        return new UsageDto(id, day.ToString("yyyy-MM-dd"), "The day is the billing site's local calendar day.", anyTruncated, result);
    });

    // ───────────────────────── admin: plans ─────────────────────────

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.Trim().ToLowerInvariant())
        {
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        var s = sb.ToString().Trim('-');
        return s.Length > 60 ? s[..60].Trim('-') : s;
    }

    private async Task<int> EnsureFamily(CancellationToken ct)
    {
        async Task<int?> Find()
        {
            var fams = await Read(() => _client.ProductFamilies.ListProductFamilies(
                new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct));
            return fams.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == FamilyHandle && f.ArchivedAt == null)?.Id;
        }
        var id = await Find();
        if (id != null) return id.Value;
        try
        {
            var created = await Write<ProductFamilyResponse, CreateProductFamilyError>(() => _client.ProductFamilies.CreateProductFamily(
                new MaxioAdvancedBilling.Requests.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = "eShop plans", Handle = FamilyHandle } }
                }, NoRetry, ct), e => e.TryGetErrorListResponse1(out var b) ? Msgs(b) : null);
            if (created.ProductFamily?.Id != null) return created.ProductFamily.Id.Value;
        }
        catch (MaxioBillingException) { /* raced or unknown: re-list below */ }
        return await Find() ?? throw Fail(502, "Could not find or create the plan family at the billing provider.");
    }

    public Task<PlanDto> CreatePlan(string? name, decimal? price, int? catalogBrandId, string? brand, CancellationToken ct) => Bounded(ct, async t =>
    {
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 100) throw Fail(400, "name is required (max 100 characters).");
        if (price == null || price < 0 || decimal.Round(price.Value, 2) != price.Value) throw Fail(400, "price must be a non-negative amount with at most 2 decimals.");
        if ((catalogBrandId == null) == string.IsNullOrWhiteSpace(brand)) throw Fail(400, "Provide exactly one of catalogBrandId or brand.");
        var handle = Slug(name);
        if (handle.Length == 0) throw Fail(400, "name must contain letters or digits.");

        var brandRow = catalogBrandId != null
            ? await _db.CatalogBrands.AsNoTracking().FirstOrDefaultAsync(b => b.Id == catalogBrandId, t)
            : (await _db.CatalogBrands.AsNoTracking().ToListAsync(t)).FirstOrDefault(b => string.Equals(b.Brand, brand!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brandRow == null) throw Fail(422, "That brand is not in the catalog.");

        var plan = new BillingPlan { Handle = handle, Name = name.Trim(), CatalogBrandId = brandRow.Id, CreatedAt = DateTimeOffset.UtcNow };
        _db.BillingPlans.Add(plan);
        try { await _db.SaveChangesAsync(t); }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            _db.Entry(plan).State = EntityState.Detached;
            throw new DuplicateException("A plan with this name already exists.");
        }

        try
        {
            var familyId = await EnsureFamily(t);
            Product product;
            try
            {
                var resp = await Write<ProductResponse, CreateProductError>(() => _client.Products.CreateProduct(
                    new MaxioAdvancedBilling.Requests.Products.CreateProductRequest
                    {
                        ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = plan.Name, Description = plan.Name, Handle = handle,
                                PriceInCents = (long)(price.Value * 100m), Interval = 1, IntervalUnit = IntervalUnit.Month
                            }
                        }
                    }, NoRetry, t), e => e.TryGetErrorListResponse1(out var b) ? Msgs(b) : null);
                product = resp.Product;
            }
            catch (UnknownOutcomeException)
            {
                var found = await Read(() => _client.Products.ReadProductByHandle(
                    new MaxioAdvancedBilling.Requests.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t));
                product = found.Product;
            }
            plan.ProductId = product.Id ?? throw Fail(502, "Billing provider returned no product id.");
            _db.BillingPlans.Update(plan);
            await _db.SaveChangesAsync(t);
            return new PlanDto(plan.ProductId.Value, handle, plan.Name, price.Value, "1 Month", brandRow.Id, brandRow.Brand);
        }
        catch (MaxioBillingException ex) when (ex is not UnknownOutcomeException)
        {
            _db.BillingPlans.Remove(plan);
            await _db.SaveChangesAsync(t);
            throw;
        }
    });

    public Task<CurrencyPriceDto> SetCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct) => Bounded(ct, async t =>
    {
        var plan = await _db.BillingPlans.AsNoTracking().FirstOrDefaultAsync(p => p.ProductId == planId, t) ?? throw Fail(404, "Plan not found.");
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3) throw Fail(400, "currency must be a 3-letter code.");
        if (price == null || price <= 0 || decimal.Round(price.Value, 2) != price.Value) throw Fail(400, "price must be greater than 0 with at most 2 decimals.");
        var cur = currency.Trim().ToUpperInvariant();

        var site = (await Read(() => _client.Sites.ReadSite(cancellationToken: t))).Site;
        if (string.Equals(site.Currency, cur, StringComparison.OrdinalIgnoreCase)) throw Fail(422, "That is the plan's base currency.");
        var allowed = site.NonPrimaryCurrencies ?? new List<string>();
        if (!allowed.Contains(cur, StringComparer.OrdinalIgnoreCase))
            throw Fail(422, $"The billing site does not define that currency. Allowed: {(allowed.Count == 0 ? "none" : string.Join(", ", allowed))}.");

        var product = (await Read(() => _client.Products.ReadProduct(
            new MaxioAdvancedBilling.Requests.Products.ReadProductRequest { ProductId = planId }, cancellationToken: t))).Product;
        var ppId = product.DefaultProductPricePointId ?? throw Fail(502, "The plan has no default price point.");

        async Task<IReadOnlyList<CurrencyPrice>> Prices()
        {
            var pp = await Read(() => _client.ProductPricePoints.ReadProductPricePoint(
                new MaxioAdvancedBilling.Requests.ProductPricePoints.ReadProductPricePointRequest
                { ProductId = planId, PricePointId = ppId, CurrencyPrices = true }, cancellationToken: t));
            return pp.PricePoint.CurrencyPrices ?? new List<CurrencyPrice>();
        }

        var existing = (await Prices()).FirstOrDefault(c => string.Equals(c.Currency, cur, StringComparison.OrdinalIgnoreCase));
        int? priceId = existing?.Id;
        if (priceId == null)
        {
            var created = await Write<CurrencyPricesResponse, CreateProductCurrencyPricesError>(() => _client.ProductPricePoints.CreateProductCurrencyPrices(
                new MaxioAdvancedBilling.Requests.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = ppId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new List<CreateProductCurrencyPrice>
                        {
                            new() { Currency = cur, Price = (int)Math.Floor(price.Value), Role = CurrencyPriceRole.Baseline }
                        }
                    }
                }, NoRetry, t), e => e.TryGetErrorArrayMapResponse1(out var b) ? FromArrayMap(b) : null);
            priceId = created.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, cur, StringComparison.OrdinalIgnoreCase))?.Id;
        }
        if (priceId != null)
        {
            await Write<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(() => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                new MaxioAdvancedBilling.Requests.ProductPricePoints.UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = ppId,
                    Body = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = new List<UpdateCurrencyPrice> { new() { Id = priceId.Value, Price = (double)price.Value } }
                    }
                }, NoRetry, t), e => e.TryGetErrorArrayMapResponse1(out var b) ? FromArrayMap(b) : null);
        }
        var stored = (await Prices()).FirstOrDefault(c => string.Equals(c.Currency, cur, StringComparison.OrdinalIgnoreCase));
        if (stored?.Price == null || Math.Abs((decimal)stored.Price.Value - price.Value) > 0.0001m)
            throw Fail(502, "The billing provider did not store the requested price.");
        return new CurrencyPriceDto(planId, cur, price.Value);
    });

    // ───────────────────────── admin: next billing date ─────────────────────────

    public Task<NextBillingDto> SetNextBillingDate(int id, string? date, CancellationToken ct) => Bounded(ct, async t =>
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw Fail(400, "date is required, formatted yyyy-MM-dd.");
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        if (day <= today) throw Fail(400, "date must be in the future.");
        if (day > today.AddYears(5)) throw Fail(400, "date must be within 5 years.");
        await LoadManaged(id);
        var sub = await ReadSub(id, t);
        if (!(IsState(sub.State, SubscriptionState.Active) || IsState(sub.State, SubscriptionState.Trialing)))
            throw Fail(409, $"The next billing date can only be set on an active or trialing subscription (state is '{StateOf(sub)}').");

        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
        try
        {
            await Write<SubscriptionResponse, UpdateSubscriptionError>(() => _client.Subscriptions.UpdateSubscription(
                new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
                }, NoRetry, t), e => e.TryGetErrorListResponse1(out var b) ? Msgs(b) : null);
        }
        catch (UnknownOutcomeException) { /* verified below */ }
        var after = await ReadSub(id, t);
        if (after.CurrentPeriodEndsAt == null || DateOnly.FromDateTime(after.CurrentPeriodEndsAt.Value.DateTime) != day)
            throw Fail(502, "The billing provider did not apply the date.");
        return new NextBillingDto(id, after.CurrentPeriodEndsAt, "The subscriber is billed when Maxio processes the renewal on that date.");
    });
}
