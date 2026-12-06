using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using R = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>A refusal (4xx) or provider failure (5xx) with a caller-safe reason.</summary>
public class MaxioFailure : Exception
{
    public int Status { get; }
    /// <summary>True when the write may or may not have reached Maxio (connection failure, timeout, unreadable 2xx, 5xx).</summary>
    public bool Ambiguous { get; }
    public MaxioFailure(int status, string message, bool ambiguous = false) : base(message)
    {
        Status = status;
        Ambiguous = ambiguous;
    }
}

public record PlanDto(int Id, string Handle, string Name, int BrandId, string Brand, decimal Price, long PriceInCents, int? Interval, string? IntervalUnit);

public record SubscriptionDto(int Id, string State, string? PlanHandle, string? PlanName, bool Paid, bool PaidVerified,
    long? BalanceInCents, DateTimeOffset? NextBillingDate, DateTimeOffset? CanceledAt, DateTimeOffset? CurrentPeriodEndsAt);

public record UsageComponentDto(int ComponentId, string? Name, string? UnitName, decimal Quantity);

public record UsageDto(int SubscriptionId, string Date, decimal TotalQuantity, List<UsageComponentDto> Components, bool Truncated);

/// <summary>All Maxio-facing logic for the PublicApi subscription endpoints.</summary>
public class MaxioBilling
{
    private const int PageSize = 200;
    private const int MaxPages = 50;
    private const string FamilyPrefix = "eshop-brand-";

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioClaims _claims;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<MaxioBilling> _logger;

    public MaxioBilling(MaxioAdvancedBillingClient client, MaxioClaims claims, IReadRepository<CatalogBrand> brands, ILogger<MaxioBilling> logger)
    {
        _client = client;
        _claims = claims;
        _brands = brands;
        _logger = logger;
    }

    // ---------- error translation ----------

    private static string? Detail(ApiException ex) => ex switch
    {
        ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError> r => Safe(() => r.Error.ReadAsString()),
        ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> e => ErrList(e.Error.TryGetErrorListResponse1(out var l) ? l : null),
        ApiException<MaxioAdvancedBilling.Errors.UpdateSubscriptionError> e => ErrList(e.Error.TryGetErrorListResponse1(out var l) ? l : null),
        ApiException<MaxioAdvancedBilling.Errors.PauseSubscriptionError> e => ErrList(e.Error.TryGetErrorListResponse1(out var l) ? l : null),
        ApiException<MaxioAdvancedBilling.Errors.ResumeSubscriptionError> e => ErrList(e.Error.TryGetErrorListResponse1(out var l) ? l : null),
        ApiException<MaxioAdvancedBilling.Errors.ReactivateSubscriptionError> e => ErrList(e.Error.TryGetErrorListResponse1(out var l) ? l : null),
        ApiException<MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError> e => ErrList(e.Error.TryGetErrorListResponse1(out var l) ? l : null),
        ApiException<MaxioAdvancedBilling.Errors.CreateProductFamilyError> e => ErrList(e.Error.TryGetErrorListResponse1(out var l) ? l : null),
        ApiException<MaxioAdvancedBilling.Errors.CreateProductError> e => ErrList(e.Error.TryGetErrorListResponse1(out var l) ? l : null),
        ApiException<MaxioAdvancedBilling.Errors.CancelSubscriptionError> e =>
            e.Error.TryGetCancelSubscriptionErrorResponse(out var c) && c.TryGetErrorListResponse1(out var l2) ? ErrList(l2) : null,
        _ => null,
    };

    private static string? ErrList(ErrorListResponse1? l) => l == null ? null : string.Join("; ", l.Errors);

    private static string? Safe(Func<string?> f)
    {
        try { return f(); } catch { return null; }
    }

    private async Task<T> Call<T>(string op, Func<Task<T>> f)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var result = await f();
            _logger.LogInformation("Maxio {Op} ok in {Ms} ms", op, sw.ElapsedMilliseconds);
            return result;
        }
        catch (MaxioFailure) { throw; }
        catch (SdkTimeoutException)
        {
            _logger.LogError("Maxio {Op} timed out", op);
            throw new MaxioFailure(504, "Billing system did not answer in time.", ambiguous: true);
        }
        catch (SdkConnectionException)
        {
            _logger.LogError("Maxio {Op} connection failure", op);
            throw new MaxioFailure(502, "Billing system is unreachable.", ambiguous: true);
        }
        catch (AuthSchemeException)
        {
            _logger.LogError("Maxio {Op}: credentials missing or not applicable", op);
            throw new MaxioFailure(502, "Billing system credentials are not usable.");
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            var detail = Detail(ex);
            _logger.LogWarning("Maxio {Op} returned {Status}: {Detail}", op, status, detail);
            if (status >= 200 && status < 300)
                throw new MaxioFailure(502, "Billing system returned an unreadable response.", ambiguous: true);
            if (status == 404) throw new MaxioFailure(404, "Not found in the billing system.");
            if (status == 409) throw new MaxioFailure(409, detail ?? "Conflict in the billing system.");
            if (status == 422 || status == 400)
                throw new MaxioFailure(422, detail ?? "The billing system rejected the request.");
            if (status == 429) throw new MaxioFailure(503, "Billing system is busy; try again later.");
            if (status >= 500) throw new MaxioFailure(502, "Billing system failed.", ambiguous: true);
            throw new MaxioFailure(502, "Billing system refused the application's request.");
        }
    }

    // ---------- plans ----------

    public async Task<(List<PlanDto> Plans, bool Truncated)> OfferedPlans(CancellationToken ct)
    {
        var brands = (await _brands.ListAsync(ct)).ToDictionary(b => FamilyPrefix + b.Id, b => b);
        var plans = new List<PlanDto>();
        var truncated = false;
        for (var page = 1; ; page++)
        {
            if (page > MaxPages) { truncated = true; break; }
            var items = await Call("ListProducts", () => _client.Products.ListProducts(
                new R.Products.ListProductsRequest { Page = page, PerPage = PageSize }, cancellationToken: ct));
            foreach (var pr in items)
            {
                var p = pr.Product;
                var fam = p.ProductFamily?.Handle;
                if (fam == null || !brands.TryGetValue(fam, out var brand) || p.Id == null || p.Handle == null) continue;
                if (p.ArchivedAt != null) continue;
                var cents = p.PriceInCents ?? 0;
                plans.Add(new PlanDto(p.Id.Value, p.Handle, p.Name ?? p.Handle, brand.Id, brand.Brand,
                    cents / 100m, cents, p.Interval, p.IntervalUnit?.ToString()));
            }
            if (items.Count < PageSize) break;
        }
        return (plans, truncated);
    }

    private async Task<(List<PlanDto> Plans, Dictionary<int, Product> Raw)> OfferedStrict(CancellationToken ct)
    {
        var (plans, truncated) = await OfferedPlans(ct);
        if (truncated) throw new MaxioFailure(503, "Plan catalog is too large to verify; try again later.");
        return (plans, null!);
    }

    private async Task<PlanDto> RequirePlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new MaxioFailure(400, "planHandle is required.");
        var (plans, _) = await OfferedStrict(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase));
        return plan ?? throw new MaxioFailure(422, $"Plan '{handle}' is not an available plan.");
    }

    // ---------- customer / subscribe ----------

    private async Task<int> EnsureCustomer(string shopper, CancellationToken ct)
    {
        async Task<int?> Find()
        {
            try
            {
                var c = await Call("ReadCustomerByReference", () => _client.Customers.ReadCustomerByReference(
                    new R.Customers.ReadCustomerByReferenceRequest { Reference = shopper }, cancellationToken: ct));
                return c.Customer.Id;
            }
            catch (MaxioFailure f) when (f.Status == 404) { return null; }
        }

        var existing = await Find();
        if (existing != null) return existing.Value;

        var key = "customer:" + shopper;
        if (!_claims.TryClaim(key)) throw new MaxioFailure(409, "A request for this shopper is already in progress.");
        try
        {
            existing = await Find();
            if (existing != null) return existing.Value;
            var email = shopper.Contains('@') && shopper.IndexOf('@') > 0 ? shopper : shopper + "@shoppers.example";
            var local = email[..email.IndexOf('@')];
            try
            {
                var created = await Call("CreateCustomer", () => _client.Customers.CreateCustomer(
                    new R.Customers.CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer { FirstName = local, LastName = "Shopper", Email = email, Reference = shopper },
                        },
                    }, cancellationToken: ct));
                return created.Customer.Id ?? throw new MaxioFailure(502, "Billing system returned no customer id.");
            }
            catch (MaxioFailure f) when (f.Ambiguous)
            {
                existing = await Find();
                if (existing != null) return existing.Value;
                throw;
            }
        }
        finally { _claims.Release(key); }
    }

    public async Task<SubscriptionDto> Subscribe(string shopper, string? planHandle, CancellationToken ct)
    {
        var plan = await RequirePlan(planHandle, ct);
        var key = $"subscribe:{shopper}:{plan.Handle}";
        if (!_claims.TryClaim(key)) throw new MaxioFailure(409, "An identical subscription request is already in progress.");
        try
        {
            var customerId = await EnsureCustomer(shopper, ct);
            var site = await Call("ReadSite", () => _client.Sites.ReadSite(cancellationToken: ct));
            var method = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            var reference = Guid.NewGuid().ToString("N");
            Subscription sub;
            try
            {
                var resp = await Call("CreateSubscription", () => _client.Subscriptions.CreateSubscription(
                    new R.Subscriptions.CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = method,
                                Reference = reference,
                            },
                        },
                    }, cancellationToken: ct));
                sub = resp.Subscription;
            }
            catch (MaxioFailure f) when (f.Ambiguous)
            {
                var found = await TryFind(reference, ct);
                if (found == null) throw new MaxioFailure(502, "Could not confirm whether the subscription was created.");
                sub = found;
            }
            return await ToDto(sub, ct);
        }
        finally { _claims.Release(key); }
    }

    private async Task<Subscription?> TryFind(string reference, CancellationToken ct)
    {
        try
        {
            var r = await Call("FindSubscription", () => _client.Subscriptions.FindSubscription(
                new R.Subscriptions.FindSubscriptionRequest { Reference = reference }, cancellationToken: ct));
            return r.Subscription;
        }
        catch (MaxioFailure) { return null; }
    }

    // ---------- subscription read / state ----------

    public async Task<Subscription> Owned(string shopper, int id, CancellationToken ct)
    {
        var s = await ReadRaw(id, ct);
        if (!string.Equals(s.Customer?.Reference, shopper, StringComparison.Ordinal))
            throw new MaxioFailure(404, "Subscription not found.");
        return s;
    }

    private async Task<Subscription> ReadRaw(int id, CancellationToken ct)
    {
        var r = await Call("ReadSubscription", () => _client.Subscriptions.ReadSubscription(
            new R.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return r.Subscription;
    }

    public async Task<SubscriptionDto> Get(string shopper, int id, CancellationToken ct)
        => await ToDto(await Owned(shopper, id, ct), ct);

    private static readonly string[] OwingStates = ["past_due", "unpaid", "soft_failure", "suspended"];

    private async Task<SubscriptionDto> ToDto(Subscription s, CancellationToken ct)
    {
        var (paid, verified) = await ComputePaid(s, ct);
        return new SubscriptionDto(s.Id ?? 0, s.State?.ToString() ?? "unknown", s.Product?.Handle, s.Product?.Name, paid, verified,
            s.BalanceInCents, s.NextAssessmentAt, s.CanceledAt, s.CurrentPeriodEndsAt);
    }

    private async Task<(bool Paid, bool Verified)> ComputePaid(Subscription s, CancellationToken ct)
    {
        if (s.BalanceInCents is not long bal) return (false, false);
        if (bal > 0) return (false, true);
        if (s.State != null && OwingStates.Contains(s.State.ToString())) return (false, true);
        if (s.Id == null) return (false, false);
        for (var page = 1; page <= MaxPages; page++)
        {
            var resp = await Call("ListInvoices", () => _client.Invoices.ListInvoices(
                new R.Invoices.ListInvoicesRequest { SubscriptionId = s.Id, Status = InvoiceStatus.Open, Page = page, PerPage = PageSize },
                cancellationToken: ct));
            foreach (var inv in resp.Invoices)
            {
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0)
                    return (false, true);
                if (inv.DueAmount != null && !decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out _))
                    return (false, false);
            }
            if (resp.Invoices.Count < PageSize) return (true, true);
        }
        return (false, false);
    }

    private async Task<SubscriptionDto> Transition(Subscription before, string op, Func<Task<SubscriptionResponse>> write,
        Func<Subscription, bool> confirmed, CancellationToken ct)
    {
        Subscription after;
        try
        {
            after = (await Call(op, write)).Subscription;
        }
        catch (MaxioFailure f) when (f.Ambiguous)
        {
            after = await ReadRaw(before.Id!.Value, ct);
            if (!confirmed(after)) throw new MaxioFailure(502, "Could not confirm whether the change was applied.");
        }
        return await ToDto(after, ct);
    }

    private static bool Is(Subscription s, params SubscriptionState[] states) => s.State != null && states.Any(x => x == s.State);

    private static MaxioFailure Conflict(string verb, Subscription s) =>
        new(409, $"Cannot {verb} a subscription that is {s.State}.");

    public async Task<SubscriptionDto> Pause(string shopper, int id, CancellationToken ct)
    {
        var s = await Owned(shopper, id, ct);
        if (!Is(s, SubscriptionState.Active, SubscriptionState.Trialing)) throw Conflict("pause", s);
        return await Transition(s, "PauseSubscription",
            () => _client.SubscriptionStatus.PauseSubscription(new R.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            x => Is(x, SubscriptionState.OnHold, SubscriptionState.Paused), ct);
    }

    public async Task<SubscriptionDto> Resume(string shopper, int id, CancellationToken ct)
    {
        var s = await Owned(shopper, id, ct);
        if (!Is(s, SubscriptionState.OnHold, SubscriptionState.Paused)) throw Conflict("resume", s);
        return await Transition(s, "ResumeSubscription",
            () => _client.SubscriptionStatus.ResumeSubscription(new R.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
            x => Is(x, SubscriptionState.Active, SubscriptionState.Trialing), ct);
    }

    public async Task<SubscriptionDto> Cancel(string shopper, int id, CancellationToken ct)
    {
        var s = await Owned(shopper, id, ct);
        if (Is(s, SubscriptionState.Canceled)) throw Conflict("cancel", s);
        return await Transition(s, "CancelSubscription",
            () => _client.SubscriptionStatus.CancelSubscription(new R.SubscriptionStatus.CancelSubscriptionRequest
            {
                SubscriptionId = id,
                Body = new CancellationRequest { Subscription = new CancellationOptions() },
            }, cancellationToken: ct),
            x => Is(x, SubscriptionState.Canceled), ct);
    }

    public async Task<SubscriptionDto> Restart(string shopper, int id, CancellationToken ct)
    {
        var s = await Owned(shopper, id, ct);
        if (!Is(s, SubscriptionState.Canceled)) throw Conflict("restart", s);
        var key = "restart:" + id;
        if (!_claims.TryClaim(key)) throw new MaxioFailure(409, "A restart for this subscription is already in progress.");
        try
        {
            return await Transition(s, "ReactivateSubscription",
                () => _client.SubscriptionStatus.ReactivateSubscription(new R.SubscriptionStatus.ReactivateSubscriptionOperationRequest { SubscriptionId = id }, cancellationToken: ct),
                x => !Is(x, SubscriptionState.Canceled), ct);
        }
        finally { _claims.Release(key); }
    }

    public async Task<SubscriptionDto> Switch(string shopper, int id, string? planHandle, CancellationToken ct)
    {
        var s = await Owned(shopper, id, ct);
        var plan = await RequirePlan(planHandle, ct);
        if (string.Equals(s.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
            throw new MaxioFailure(409, "The subscription is already on that plan.");
        var key = "switch:" + id;
        if (!_claims.TryClaim(key)) throw new MaxioFailure(409, "A plan switch for this subscription is already in progress.");
        try
        {
            Func<Subscription, bool> onPlan = x => string.Equals(x.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase);
            SubscriptionDto dto;
            if (Is(s, SubscriptionState.Active, SubscriptionState.Trialing))
            {
                dto = await Transition(s, "MigrateSubscriptionProduct",
                    () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new R.SubscriptionProducts.MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle },
                        },
                    }, cancellationToken: ct), onPlan, ct);
            }
            else
            {
                dto = await Transition(s, "UpdateSubscription",
                    () => _client.Subscriptions.UpdateSubscription(new R.Subscriptions.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } },
                    }, cancellationToken: ct), onPlan, ct);
            }
            // Verify against Maxio that the subscription really is on the new plan.
            if (!string.Equals(dto.PlanHandle, plan.Handle, StringComparison.OrdinalIgnoreCase))
            {
                var again = await ReadRaw(id, ct);
                if (!onPlan(again)) throw new MaxioFailure(502, "The billing system did not move the subscription to the new plan.");
                dto = await ToDto(again, ct);
            }
            return dto;
        }
        finally { _claims.Release(key); }
    }

    // ---------- usage ----------

    public async Task<UsageDto> Usage(string shopper, int id, DateOnly day, CancellationToken ct)
    {
        await Owned(shopper, id, ct);
        var comps = await Call("ListSubscriptionComponents", () => _client.SubscriptionComponents.ListSubscriptionComponents(
            new R.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);
        var result = new List<UsageComponentDto>();
        var truncated = false;
        foreach (var cr in comps)
        {
            var c = cr.Component;
            if (c?.ComponentId == null || c.Kind != ComponentKind.MeteredComponent) continue;
            decimal qty = 0;
            for (var page = 1; ; page++)
            {
                if (page > MaxPages) { truncated = true; break; }
                var usages = await Call("ListUsages", () => _client.SubscriptionComponents.ListUsages(new R.SubscriptionComponents.ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(c.ComponentId.Value),
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PageSize,
                }, cancellationToken: ct));
                foreach (var ur in usages)
                {
                    var u = ur.Usage;
                    // Keep only the picked calendar day (the upper bound is inclusive of the next midnight).
                    if (u.CreatedAt != null && DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != day) continue;
                    qty += QuantityOf(u.Quantity);
                }
                if (usages.Count < PageSize) break;
            }
            result.Add(new UsageComponentDto(c.ComponentId.Value, c.Name, c.UnitName, qty));
        }
        return new UsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result.Sum(x => x.Quantity), result, truncated);
    }

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ---------- admin: plans ----------

    public async Task<PlanDto> CreatePlan(string? name, decimal? price, int? brandId, string? brandName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new MaxioFailure(400, "name is required.");
        if (price == null || price <= 0 || decimal.Round(price.Value, 2) != price.Value)
            throw new MaxioFailure(400, "price must be a positive amount with at most 2 decimals.");
        var brands = await _brands.ListAsync(ct);
        CatalogBrand? brand = null;
        if (!string.IsNullOrWhiteSpace(brandName))
            brand = brands.FirstOrDefault(b => string.Equals(b.Brand, brandName.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brand == null && brandId != null) brand = brands.FirstOrDefault(b => b.Id == brandId);
        if (brand == null && brandName != null && int.TryParse(brandName, out var asId)) brand = brands.FirstOrDefault(b => b.Id == asId);
        if (brand == null) throw new MaxioFailure(422, "brand must be one of the brands in the shop catalog.");

        var handle = Slug(name);
        if (handle.Length == 0) throw new MaxioFailure(400, "name must contain letters or digits.");
        var key = "plan:" + handle;
        if (!_claims.TryClaim(key)) throw new MaxioFailure(409, "A plan with this name is already being created.");
        try
        {
            var (plans, truncated) = await OfferedPlans(ct);
            if (plans.Any(p => string.Equals(p.Handle, handle, StringComparison.OrdinalIgnoreCase)))
                throw new MaxioFailure(409, $"A plan named '{name}' already exists.");
            if (truncated) throw new MaxioFailure(503, "Plan catalog is too large to verify; try again later.");

            var familyHandle = FamilyPrefix + brand.Id;
            await EnsureFamily(familyHandle, brand.Brand, ct);
            var cents = (long)decimal.Round(price.Value * 100m, 0, MidpointRounding.AwayFromZero);
            Product product;
            try
            {
                var resp = await Call("CreateProduct", () => _client.Products.CreateProduct(new R.Products.CreateProductRequest
                {
                    ProductFamilyId = "handle:" + familyHandle,
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Description = name.Trim(),
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            Handle = handle,
                        },
                    },
                }, cancellationToken: ct));
                product = resp.Product;
            }
            catch (MaxioFailure f) when (f.Ambiguous)
            {
                var (again, _) = await OfferedPlans(ct);
                var found = again.FirstOrDefault(p => p.Handle == handle);
                if (found == null) throw new MaxioFailure(502, "Could not confirm whether the plan was created.");
                return found;
            }
            return new PlanDto(product.Id ?? 0, product.Handle ?? handle, product.Name ?? name.Trim(), brand.Id, brand.Brand,
                (product.PriceInCents ?? cents) / 100m, product.PriceInCents ?? cents, product.Interval, product.IntervalUnit?.ToString());
        }
        finally { _claims.Release(key); }
    }

    private async Task EnsureFamily(string handle, string name, CancellationToken ct)
    {
        async Task<bool> Exists()
        {
            var fams = await Call("ListProductFamilies", () => _client.ProductFamilies.ListProductFamilies(
                new R.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct));
            return fams.Any(f => f.ProductFamily?.Handle == handle);
        }
        if (await Exists()) return;
        try
        {
            await Call("CreateProductFamily", () => _client.ProductFamilies.CreateProductFamily(
                new R.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = name, Handle = handle } },
                }, cancellationToken: ct));
        }
        catch (MaxioFailure f) when (f.Ambiguous || f.Status == 422)
        {
            if (!await Exists()) throw;
        }
    }

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.Trim().ToLowerInvariant())
        {
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        return sb.ToString().Trim('-');
    }

    public async Task<object> AddCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3 || !currency.Trim().All(char.IsLetter))
            throw new MaxioFailure(400, "currency must be a 3-letter currency code.");
        if (price == null || price <= 0) throw new MaxioFailure(400, "price must be positive.");
        var code = currency.Trim().ToUpperInvariant();

        var (plans, _) = await OfferedStrict(ct);
        if (plans.All(p => p.Id != planId)) throw new MaxioFailure(404, "Plan not found.");

        var site = await Call("ReadSite", () => _client.Sites.ReadSite(cancellationToken: ct));
        var enabled = site.Site.NonPrimaryCurrencies ?? [];
        if (!enabled.Any(c => string.Equals(c, code, StringComparison.OrdinalIgnoreCase)))
            throw new MaxioFailure(422, $"Currency {code} is not enabled on the billing site.");

        var key = $"currency:{planId}:{code}";
        if (!_claims.TryClaim(key)) throw new MaxioFailure(409, "A price for this plan and currency is already being set.");
        try
        {
            var prod = await Call("ListProducts", () => _client.Products.ListProducts(
                new R.Products.ListProductsRequest { PerPage = PageSize }, cancellationToken: ct));
            // default price point of the plan
            int? ppId = null;
            for (var page = 1; page <= MaxPages && ppId == null; page++)
            {
                var items = page == 1 ? prod : await Call("ListProducts", () => _client.Products.ListProducts(
                    new R.Products.ListProductsRequest { Page = page, PerPage = PageSize }, cancellationToken: ct));
                ppId = items.FirstOrDefault(i => i.Product.Id == planId)?.Product.DefaultProductPricePointId;
                if (items.Count < PageSize) break;
            }
            if (ppId == null) throw new MaxioFailure(422, "The plan has no default price point to price.");

            CurrencyPrice? existing = null;
            var found = false;
            for (var page = 1; page <= MaxPages && !found; page++)
            {
                var pts = await Call("ListProductPricePoints", () => _client.ProductPricePoints.ListProductPricePoints(
                    new R.ProductPricePoints.ListProductPricePointsRequest
                    {
                        ProductId = ProductIdModel.Int(planId),
                        CurrencyPrices = true,
                        Page = page,
                        PerPage = 10,
                    }, cancellationToken: ct));
                var pt = pts.PricePoints.FirstOrDefault(x => x.Id == ppId);
                if (pt != null)
                {
                    found = true;
                    existing = pt.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase)
                                                                      && c.Role == CurrencyPriceRole.Baseline);
                }
                if (pts.PricePoints.Count < 10) break;
            }
            if (!found) throw new MaxioFailure(502, "Could not read the plan's price point.");

            CurrencyPrice saved;
            if (existing?.Id != null)
            {
                var r = await Call("UpdateProductCurrencyPrices", () => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                    new R.ProductPricePoints.UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = ppId.Value,
                        Body = new UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = [new UpdateCurrencyPrice { Id = existing.Id.Value, Price = (double)price.Value }],
                        },
                    }, cancellationToken: ct));
                saved = r.CurrencyPrices.First();
            }
            else
            {
                var r = await Call("CreateProductCurrencyPrices", () => _client.ProductPricePoints.CreateProductCurrencyPrices(
                    new R.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = ppId.Value,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = [new CreateProductCurrencyPrice
                            {
                                Currency = code,
                                Price = (int)decimal.Round(price.Value, 0, MidpointRounding.AwayFromZero),
                                Role = CurrencyPriceRole.Baseline,
                            }],
                        },
                    }, cancellationToken: ct));
                saved = r.CurrencyPrices.First();
                if (price.Value != decimal.Truncate(price.Value) && saved.Id != null)
                {
                    // The SDK's create accepts whole units only; set the exact fractional price.
                    var u = await Call("UpdateProductCurrencyPrices", () => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                        new R.ProductPricePoints.UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = ppId.Value,
                            Body = new UpdateCurrencyPricesRequest
                            {
                                CurrencyPrices = [new UpdateCurrencyPrice { Id = saved.Id.Value, Price = (double)price.Value }],
                            },
                        }, cancellationToken: ct));
                    saved = u.CurrencyPrices.First();
                }
            }
            return new { planId, currency = code, price = saved.Price ?? (double)price.Value, currencyPriceId = saved.Id };
        }
        finally { _claims.Release(key); }
    }

    // ---------- admin: next billing date ----------

    public async Task<object> SetNextBillingDate(int id, DateOnly date, CancellationToken ct)
    {
        if (date <= DateOnly.FromDateTime(DateTime.UtcNow.Date))
            throw new MaxioFailure(400, "date must be in the future.");
        var s = await ReadRaw(id, ct);
        if (!Is(s, SubscriptionState.Active, SubscriptionState.Trialing))
            throw new MaxioFailure(409, $"Cannot change the billing date of a subscription that is {s.State}.");
        // Midday UTC keeps the calendar date in every site time zone.
        var at = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
        var r = await Call("UpdateSubscription", () => _client.Subscriptions.UpdateSubscription(
            new R.Subscriptions.UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
            }, cancellationToken: ct));
        var after = await ReadRaw(id, ct);
        return new { subscriptionId = id, requestedDate = date.ToString("yyyy-MM-dd"), nextBillingDate = after.NextAssessmentAt ?? r.Subscription.NextAssessmentAt };
    }
}
