using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MaxioProduct = MaxioAdvancedBilling.Models.Product;
using MaxioSubscription = MaxioAdvancedBilling.Models.Subscription;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Billing facade over the Maxio SDK. Every failure becomes a <see cref="BillingException"/> carrying a 4xx
/// (the app cannot do what was asked) or 5xx (Maxio / transport) status and a caller-safe reason.
/// </summary>
public class BillingService
{
    private const int MaxPages = 50;
    private const int PerPage = 200;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, CatalogContext db, UserManager<ApplicationUser> users,
        ILogger<BillingService> logger)
    {
        _client = client;
        _db = db;
        _users = users;
        _logger = logger;
    }

    // ───────────────────────── plumbing ─────────────────────────

    private static CancellationTokenSource Bounded(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return cts;
    }

    private static string Raw(RawError r)
    {
        try
        {
            var s = r.ReadAsString();
            return s.Length > 300 ? s[..300] : s;
        }
        catch { return $"HTTP {(int)r.StatusCode}"; }
    }

    private static string Errs(ErrorListResponse1 e) => string.Join("; ", e.Errors);

    /// <summary>One catch ladder for every SDK call.</summary>
    private async Task<T> Run<T, TE>(string op, Func<Task<T>> call, Func<TE, string> describe, int refusedStatus = 422,
        Func<Task<T?>>? settle = null) where TE : class
    {
        try
        {
            return await call();
        }
        catch (ApiException<TE> ex)
        {
            throw Translate(op, (int)ex.StatusCode, describe(ex.Error), refusedStatus, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio {Op}: unreadable response (HTTP {Status})", op, (int)ex.StatusCode);
            throw new BillingException(502, "The billing system returned a response that could not be processed.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio {Op}: no usable response", op);
            if (settle != null)
            {
                T? settled = default;
                try { settled = await settle(); }
                catch (Exception sx) { _logger.LogError(sx, "Maxio {Op}: could not settle unknown outcome", op); }
                if (settled != null) return settled;
                throw new BillingException(504, "The billing system did not answer; the outcome is unknown. Check the current state before retrying.", ex);
            }
            throw new BillingException(504, "The billing system did not answer in time.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio {Op}: credentials not usable", op);
            throw new BillingException(502, "The billing system is unavailable.", ex);
        }
    }

    private BillingException Translate(string op, int status, string reason, int refusedStatus, Exception ex)
    {
        _logger.LogWarning("Maxio {Op} answered HTTP {Status}: {Reason}", op, status, reason);
        return status switch
        {
            404 => new BillingException(404, "Not found.", ex),
            422 => new BillingException(refusedStatus, string.IsNullOrWhiteSpace(reason) ? "The billing system refused the request." : reason, ex),
            _ => new BillingException(502, "The billing system is unavailable.", ex),
        };
    }

    private Task<T> RunB<T>(string op, Func<Task<T>> call, int refusedStatus = 422, Func<Task<T?>>? settle = null) =>
        Run<T, RawError>(op, call, Raw, refusedStatus, settle);

    // claims: a write of its own, made before the SDK call; the primary key refuses a second claimant
    private async Task<BillingClaim> Claim(string key)
    {
        var claim = new BillingClaim { Key = key, ClaimedAtUtc = DateTime.UtcNow };
        try
        {
            _db.BillingClaims.Add(claim);
            await _db.SaveChangesAsync();
            return claim;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new BillingException(409, "An identical request is already in progress.", ex);
        }
    }

    private async Task Release(BillingClaim claim)
    {
        try
        {
            _db.BillingClaims.Remove(claim);
            await _db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not release billing claim");
        }
    }

    // ───────────────────────── plans ─────────────────────────

    private async Task<(List<MaxioProduct> Products, bool Truncated)> ListAllProducts(CancellationToken ct)
    {
        var all = new List<MaxioProduct>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var p = page;
            var batch = await RunB("ListProducts", () => _client.Products.ListProducts(
                new ListProductsRequest { Page = p, PerPage = PerPage }, cancellationToken: ct));
            if (batch.Count == 0) return (all, false);
            all.AddRange(batch.Where(b => b.Product != null).Select(b => b.Product!));
            if (batch.Count < PerPage) return (all, false);
        }
        return (all, true);
    }

    private static PlanDto ToDto(MaxioProduct p) =>
        new(p.Id ?? 0, p.Handle, p.Name, p.Description, p.PriceInCents, p.ProductFamily?.Name);

    public async Task<PlansResponse> ListPlans(CancellationToken ct)
    {
        using var cts = Bounded(ct);
        var (products, truncated) = await ListAllProducts(cts.Token);
        return new PlansResponse(products.Where(p => p.ArchivedAt == null).Select(ToDto).ToList(), truncated);
    }

    private async Task<MaxioProduct> RequireOfferedPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "planHandle is required.");
        var (products, truncated) = await ListAllProducts(ct);
        var match = products.FirstOrDefault(p => p.ArchivedAt == null &&
                                                 string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (match != null) return match;
        if (truncated) throw new BillingException(503, "Cannot confirm the plan is offered right now.");
        throw new BillingException(400, $"'{handle}' is not a plan that is offered.");
    }

    // ───────────────────────── shopper → customer ─────────────────────────

    private async Task<int> EnsureCustomer(string shopper, CancellationToken ct)
    {
        try
        {
            var found = await RunB("ReadCustomerByReference", () => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = shopper }, cancellationToken: ct));
            if (found.Customer?.Id is int id) return id;
        }
        catch (BillingException ex) when (ex.StatusCode == 404) { /* no such customer: create below */ }

        var email = (await _users.FindByNameAsync(shopper))?.Email ?? shopper;
        var local = email.Split('@')[0];
        var created = await Run<CustomerResponse, CreateCustomerError>("CreateCustomer",
            () => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                        LastName = "Shopper",
                        Email = email,
                        Reference = shopper,
                    }
                }
            }, cancellationToken: ct),
            e => e.Match(onCustomerErrorResponse1: _ => "Customer details were refused by the billing system.",
                         otherwise: Raw),
            settle: async () => await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = shopper }, cancellationToken: ct));
        return created.Customer?.Id ?? throw new BillingException(502, "The billing system did not return the customer.");
    }

    // ───────────────────────── subscriptions ─────────────────────────

    private static bool IsPaid(MaxioSubscription s)
    {
        if (s.BalanceInCents is not long balance)
            throw new BillingException(502, "The billing system did not report a balance for this subscription.");
        var state = s.State;
        if (state != null && (state == SubscriptionState.PastDue || state == SubscriptionState.Unpaid ||
                              state == SubscriptionState.SoftFailure))
            return false;
        return balance <= 0;
    }

    private static SubscriptionDto ToDto(MaxioSubscription s) =>
        new(s.Id ?? 0, s.State?.Value, IsPaid(s), s.BalanceInCents, s.Product?.Handle, s.Product?.Name,
            s.CurrentPeriodEndsAt, s.CanceledAt);

    private async Task<MaxioSubscription> ReadSub(int id, CancellationToken ct)
    {
        var r = await RunB("ReadSubscription", () => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
    }

    private async Task<MaxioSubscription> ReadOwned(int id, string shopper, CancellationToken ct)
    {
        var s = await ReadSub(id, ct);
        if (!string.Equals(s.Customer?.Reference, shopper, StringComparison.Ordinal))
            throw new BillingException(404, "Not found.");
        return s;
    }

    public async Task<SubscriptionDto> Subscribe(string shopper, string? planHandle, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        var token = cts.Token;
        var plan = await RequireOfferedPlan(planHandle, token);

        var claim = await Claim($"subscribe:{shopper}:{plan.Handle}");
        try
        {
            var site = await RunB("ReadSite", () => _client.Sites.ReadSite(cancellationToken: token));
            var method = site.Site?.RelationshipInvoicingEnabled == true
                ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            var customerId = await EnsureCustomer(shopper, token);
            var reference = Guid.NewGuid().ToString("N");

            var created = await Run<SubscriptionResponse, CreateSubscriptionError>("CreateSubscription",
                () => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method,
                            Reference = reference,
                        }
                    }
                }, cancellationToken: token),
                e => e.Match(onErrorListResponse1: Errs, otherwise: Raw), 422,
                settle: async () =>
                {
                    try
                    {
                        return await _client.Subscriptions.FindSubscription(
                            new FindSubscriptionRequest { Reference = reference }, cancellationToken: token);
                    }
                    catch (ApiException<FindSubscriptionError>) { return null; }
                });
            return ToDto(created.Subscription ?? throw new BillingException(502, "The billing system returned no subscription."));
        }
        finally
        {
            await Release(claim);
        }
    }

    public async Task<SubscriptionDto> Get(string shopper, int id, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        return ToDto(await ReadOwned(id, shopper, cts.Token));
    }

    private static bool Is(SubscriptionState? s, SubscriptionState x) => s != null && s == x;

    public async Task<SubscriptionDto> Pause(string shopper, int id, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        var token = cts.Token;
        var s = await ReadOwned(id, shopper, token);
        if (!Is(s.State, SubscriptionState.Active) && !Is(s.State, SubscriptionState.Trialing))
            throw new BillingException(409, $"A subscription that is {s.State?.Value} cannot be paused.");
        var next = s.NextAssessmentAt ?? s.CurrentPeriodEndsAt;
        if (next != null && next.Value < DateTimeOffset.UtcNow.AddHours(24))
            throw new BillingException(409, "A subscription cannot be paused within 24 hours of its next billing.");

        var r = await Run<SubscriptionResponse, PauseSubscriptionError>("PauseSubscription",
            () => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id },
                cancellationToken: token),
            e => e.Match(onErrorListResponse1: Errs, otherwise: Raw), 409,
            settle: async () =>
            {
                var cur = await ReadSub(id, token);
                return Is(cur.State, SubscriptionState.OnHold) ? new SubscriptionResponse { Subscription = cur } : null;
            });
        return ToDto(r.Subscription ?? await ReadSub(id, token));
    }

    public async Task<SubscriptionDto> Resume(string shopper, int id, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        var token = cts.Token;
        var s = await ReadOwned(id, shopper, token);
        if (!Is(s.State, SubscriptionState.OnHold))
            throw new BillingException(409, "Only a paused subscription can be resumed.");

        var r = await Run<SubscriptionResponse, ResumeSubscriptionError>("ResumeSubscription",
            () => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id },
                cancellationToken: token),
            e => e.Match(onErrorListResponse1: Errs, otherwise: Raw), 409,
            settle: async () =>
            {
                var cur = await ReadSub(id, token);
                return !Is(cur.State, SubscriptionState.OnHold) ? new SubscriptionResponse { Subscription = cur } : null;
            });
        return ToDto(r.Subscription ?? await ReadSub(id, token));
    }

    public async Task<SubscriptionDto> Cancel(string shopper, int id, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        var token = cts.Token;
        var s = await ReadOwned(id, shopper, token);
        if (Is(s.State, SubscriptionState.Canceled))
            throw new BillingException(409, "The subscription is already canceled.");

        // DELETE would be resent by the SDK; a resend could answer "already canceled" over a success.
        var r = await Run<SubscriptionResponse, CancelSubscriptionError>("CancelSubscription",
            () => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id },
                NoRetry, token),
            e => e.Match(onNoContent: _ => "Not found.",
                         onCancelSubscriptionErrorResponse: c => c.Match(
                             onErrorListResponse1: Errs, onSingleErrorResponse1: x => "Refused: " + x.Error,
                             otherwise: _ => "Refused."),
                         otherwise: Raw), 409,
            settle: async () =>
            {
                var cur = await ReadSub(id, token);
                return Is(cur.State, SubscriptionState.Canceled) ? new SubscriptionResponse { Subscription = cur } : null;
            });
        return ToDto(r.Subscription ?? await ReadSub(id, token));
    }

    private Task<SubscriptionResponse> Reactivate(int id, CancellationToken token) =>
        Run<SubscriptionResponse, ReactivateSubscriptionError>("ReactivateSubscription",
            () => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true), PreserveBalance = true },
            }, NoRetry, token),
            e => e.Match(onErrorListResponse1: Errs, otherwise: Raw), 409,
            settle: async () =>
            {
                var cur = await ReadSub(id, token);
                return !Is(cur.State, SubscriptionState.Canceled) ? new SubscriptionResponse { Subscription = cur } : null;
            });

    public async Task<SubscriptionDto> Restart(string shopper, int id, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        var token = cts.Token;
        var s = await ReadOwned(id, shopper, token);
        if (!Is(s.State, SubscriptionState.Canceled))
            throw new BillingException(409, "Only a canceled subscription can be restarted.");
        var r = await Reactivate(id, token);
        return ToDto(r.Subscription ?? await ReadSub(id, token));
    }

    public async Task<SubscriptionDto> Switch(string shopper, int id, string? planHandle, CancellationToken ct)
    {
        using var cts = Bounded(ct);
        var token = cts.Token;
        var plan = await RequireOfferedPlan(planHandle, token);
        var s = await ReadOwned(id, shopper, token);
        if (string.Equals(s.Product?.Handle, plan.Handle, StringComparison.Ordinal))
            throw new BillingException(409, "The subscription is already on that plan.");

        if (Is(s.State, SubscriptionState.Active) || Is(s.State, SubscriptionState.Trialing))
        {
            var r = await Run<SubscriptionResponse, MigrateSubscriptionProductError>("MigrateSubscriptionProduct",
                () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle, PreservePeriod = true }
                    }
                }, cancellationToken: token),
                e => e.Match(onErrorListResponse1: Errs, otherwise: Raw), 409,
                settle: async () =>
                {
                    var cur = await ReadSub(id, token);
                    return cur.Product?.Handle == plan.Handle ? new SubscriptionResponse { Subscription = cur } : null;
                });
            return ToDto(r.Subscription ?? await ReadSub(id, token));
        }

        if (Is(s.State, SubscriptionState.Canceled))
        {
            // change the product first, so reactivation charges the NEW plan, never the old one
            await Run<SubscriptionResponse, UpdateSubscriptionError>("UpdateSubscription",
                () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest
                    {
                        Subscription = new UpdateSubscription { ProductHandle = plan.Handle }
                    }
                }, NoRetry, token),
                e => e.Match(onErrorListResponse1: Errs, otherwise: Raw), 409,
                settle: async () =>
                {
                    var cur = await ReadSub(id, token);
                    return cur.Product?.Handle == plan.Handle ? new SubscriptionResponse { Subscription = cur } : null;
                });
            try
            {
                var r = await Reactivate(id, token);
                return ToDto(r.Subscription ?? await ReadSub(id, token));
            }
            catch (BillingException ex)
            {
                throw new BillingException(ex.StatusCode,
                    $"The subscription was moved to '{plan.Handle}' but could not be restarted: {ex.Message}", ex);
            }
        }

        throw new BillingException(409, $"A subscription that is {s.State?.Value} cannot be switched.");
    }

    // ───────────────────────── usage ─────────────────────────

    public async Task<UsageResponse> Usage(string shopper, int id, string? date, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required, formatted YYYY-MM-DD.");
        if (day.Date > DateTime.UtcNow.Date.AddDays(1))
            throw new BillingException(400, "date cannot be in the future.");

        using var cts = Bounded(ct);
        var token = cts.Token;
        await ReadOwned(id, shopper, token);

        var comps = await RunB("ListSubscriptionComponents", () => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: token));

        var since = new DateTimeOffset(day.Date, TimeSpan.Zero);
        var until = since.AddDays(1);
        var result = new List<ComponentUsageDto>();
        foreach (var c in comps.Select(x => x.Component).Where(c => c?.ComponentId != null &&
                     c.Kind != null && c.Kind == ComponentKind.MeteredComponent))
        {
            var componentId = c!.ComponentId!.Value;
            var usages = new List<UsageEntryDto>();
            var truncated = true;
            for (var page = 1; page <= MaxPages; page++)
            {
                var p = page;
                var batch = await RunB("ListUsages", () => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(componentId),
                    SinceDate = since,
                    UntilDate = until,
                    Page = p,
                    PerPage = PerPage,
                }, cancellationToken: token));
                usages.AddRange(batch.Where(u => u.Usage != null).Select(u => u.Usage!).Select(u => new UsageEntryDto(
                    u.Id, u.Memo, u.CreatedAt,
                    u.Quantity == null ? null
                        : u.Quantity.TryGetString(out var qs) ? qs
                        : u.Quantity.TryGetInt(out var qi) ? qi.ToString(CultureInfo.InvariantCulture) : null)));
                if (batch.Count < PerPage) { truncated = false; break; }
            }
            result.Add(new ComponentUsageDto(c.ComponentId, c.ComponentHandle, c.Name, c.UnitName, truncated, usages));
        }
        return new UsageResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            "Metered usage recorded in Maxio for that calendar day, as the Maxio site's clock defines the day.", result);
    }

    // ───────────────────────── staff: plans ─────────────────────────

    private static string Slug(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s.ToLowerInvariant())
            sb.Append(char.IsLetterOrDigit(ch) && ch < 128 ? ch : '-');
        return string.Join('-', sb.ToString().Split('-', StringSplitOptions.RemoveEmptyEntries));
    }

    public async Task<PlanCreatedDto> CreatePlan(CreatePlanRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Name)) throw new BillingException(400, "name is required.");
        if (req.MonthlyPrice is not decimal price || price < 0 || decimal.Round(price, 2) != price)
            throw new BillingException(400, "monthlyPrice must be zero or more with at most 2 decimals.");
        if (string.IsNullOrWhiteSpace(req.Brand)) throw new BillingException(400, "brand is required.");

        var brands = await _db.CatalogBrands.AsNoTracking().ToListAsync(ct);
        var brand = brands.FirstOrDefault(b => string.Equals(b.Brand, req.Brand.Trim(), StringComparison.OrdinalIgnoreCase))
                    ?? (int.TryParse(req.Brand, out var bid) ? brands.FirstOrDefault(b => b.Id == bid) : null);
        if (brand == null) throw new BillingException(400, $"'{req.Brand}' is not a brand of the catalog.");

        var handle = Slug(brand.Brand + "-" + req.Name);
        var cents = (long)(price * 100m);

        using var cts = Bounded(ct);
        var token = cts.Token;
        var claim = await Claim($"plan:{handle}");
        try
        {
            var familyId = await EnsureFamily(brand.Brand, token);
            var created = await Run<ProductResponse, CreateProductError>("CreateProduct",
                () => _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = req.Name.Trim(),
                            Description = string.IsNullOrWhiteSpace(req.Description) ? req.Name.Trim() : req.Description,
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            Handle = handle,
                            RequireCreditCard = false,
                        }
                    }
                }, cancellationToken: token),
                e => e.Match(onErrorListResponse1: Errs, otherwise: Raw), 422,
                settle: async () => await _client.Products.ReadProductByHandle(
                    new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: token));
            var p = created.Product ?? throw new BillingException(502, "The billing system returned no product.");
            return new PlanCreatedDto(p.Id ?? 0, p.Handle, p.Name, p.PriceInCents, brand.Brand);
        }
        finally
        {
            await Release(claim);
        }
    }

    private async Task<int> EnsureFamily(string brand, CancellationToken token)
    {
        async Task<int?> Find()
        {
            var fams = await RunB("ListProductFamilies", () => _client.ProductFamilies.ListProductFamilies(
                new ListProductFamiliesRequest(), cancellationToken: token));
            return fams.Select(f => f.ProductFamily).FirstOrDefault(f => f != null && f.ArchivedAt == null &&
                string.Equals(f.Name, brand, StringComparison.OrdinalIgnoreCase))?.Id;
        }

        if (await Find() is int existing) return existing;

        var familyHandle = Slug(brand);
        var created = await Run<ProductFamilyResponse, CreateProductFamilyError>("CreateProductFamily",
            () => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest
                {
                    ProductFamily = new CreateProductFamily { Name = brand, Handle = familyHandle }
                }
            }, cancellationToken: token),
            e => e.Match(onErrorListResponse1: Errs, otherwise: Raw), 422);
        return created.ProductFamily?.Id ?? await Find()
               ?? throw new BillingException(502, "The billing system did not return the product family.");
    }

    public async Task<CurrencyPriceDto> AddCurrencyPrice(int planId, CurrencyPriceRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Currency)) throw new BillingException(400, "currency is required.");
        if (req.Price is not decimal price || price < 0 || price != decimal.Truncate(price) || price > int.MaxValue)
            throw new BillingException(400, "price must be a whole amount of zero or more.");
        var currency = req.Currency.Trim().ToUpperInvariant();

        using var cts = Bounded(ct);
        var token = cts.Token;

        var (products, truncated) = await ListAllProducts(token);
        if (!products.Any(p => p.Id == planId))
            throw truncated ? new BillingException(503, "Cannot confirm the plan exists right now.")
                            : new BillingException(404, "Not found.");
        var product = (await RunB("ReadProduct", () => _client.Products.ReadProduct(
            new ReadProductRequest { ProductId = planId }, cancellationToken: token))).Product;
        var pricePointId = product?.DefaultProductPricePointId
                           ?? throw new BillingException(409, "The plan has no default price point.");

        var site = (await RunB("ReadSite", () => _client.Sites.ReadSite(cancellationToken: token))).Site;
        if (site?.NonPrimaryCurrencies?.Contains(currency, StringComparer.OrdinalIgnoreCase) != true)
            throw new BillingException(400,
                $"'{currency}' is not a non-primary currency of the billing site (allowed: {string.Join(", ", site?.NonPrimaryCurrencies ?? [])}).");

        var points = await RunB("ListProductPricePoints", () => _client.ProductPricePoints.ListProductPricePoints(
            new ListProductPricePointsRequest
            {
                ProductId = ProductIdModel.Int(planId), CurrencyPrices = true, PerPage = 200,
            }, cancellationToken: token));
        var point = points.PricePoints?.FirstOrDefault(p => p.Id == pricePointId);
        if (point == null) throw new BillingException(409, "The plan's default price point could not be read.");
        if (point.Type != null && point.Type == PricePointType.Custom)
            throw new BillingException(409, "Custom price points cannot take currency prices.");
        if (point.TrialPriceInCents != null || point.InitialChargeInCents != null)
            throw new BillingException(409, "Plans with a trial or initial charge are not supported for currency prices.");
        if (point.CurrencyPrices?.Any(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase)) == true)
            throw new BillingException(409, $"The plan already has a {currency} price.");

        var claim = await Claim($"currency:{pricePointId}:{currency}");
        try
        {
            var r = await Run<CurrencyPricesResponse, CreateProductCurrencyPricesError>("CreateProductCurrencyPrices",
                () => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices =
                        [
                            new CreateProductCurrencyPrice { Currency = currency, Price = (int)price, Role = CurrencyPriceRole.Baseline }
                        ]
                    }
                }, cancellationToken: token),
                e => e.Match(onErrorArrayMapResponse1: m => string.Join("; ", m.Errors?.Select(kv => $"{kv.Key}: {kv.Value}") ?? []),
                             otherwise: Raw), 422);
            var created = r.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            return new CurrencyPriceDto(planId, currency, created?.FormattedPrice);
        }
        finally
        {
            await Release(claim);
        }
    }

    // ───────────────────────── staff: next billing date ─────────────────────────

    public async Task<SubscriptionDto> SetNextBillingDate(int id, string? date, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required, formatted YYYY-MM-DD.");
        if (day.Date <= DateTime.UtcNow.Date)
            throw new BillingException(400, "date must be in the future.");

        using var cts = Bounded(ct);
        var token = cts.Token;
        var s = await ReadSub(id, token);
        if (Is(s.State, SubscriptionState.Canceled) || Is(s.State, SubscriptionState.OnHold) ||
            Is(s.State, SubscriptionState.Expired) || Is(s.State, SubscriptionState.Unpaid))
            throw new BillingException(409, $"A subscription that is {s.State?.Value} is not renewed, so it cannot be billed on a date.");
        if (!string.IsNullOrEmpty(s.SnapDay))
            throw new BillingException(409, "A calendar-billing subscription cannot be moved by a billing date.");
        // noon on that date in the site's own offset (taken from the subscription's own timestamps)
        var instant = new DateTimeOffset(day.Date.AddHours(12), s.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero);
        if (s.ExpiresAt != null && s.ExpiresAt.Value < instant)
            throw new BillingException(409, "The subscription expires before that date.");

        await Run<SubscriptionResponse, UpdateSubscriptionError>("UpdateSubscription",
            () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest
                {
                    Subscription = new UpdateSubscription { NextBillingAt = instant }
                }
            }, NoRetry, token),
            e => e.Match(onErrorListResponse1: Errs, otherwise: Raw), 422,
            settle: async () =>
            {
                var cur = await ReadSub(id, token);
                return cur.CurrentPeriodEndsAt?.Date == day.Date ? new SubscriptionResponse { Subscription = cur } : null;
            });

        var after = await ReadSub(id, token);
        if (after.CurrentPeriodEndsAt?.Date != day.Date)
            throw new BillingException(502,
                $"The billing system did not apply the date; the subscription's next billing is {after.CurrentPeriodEndsAt:O}.");
        return ToDto(after);
    }
}
