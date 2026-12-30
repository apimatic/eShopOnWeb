using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Claims;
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
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Req = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing on top of Maxio (the billing system of record).
/// One instance per HTTP request; the whole request is bounded by one budget.
/// </summary>
public sealed class BillingService : IDisposable
{
    private const string BRAND_HANDLE_PREFIX = "eshop-brand-";
    private const int PAGE_SIZE = 200;
    private const int MAX_PAGES = 10;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly BillingTurns _turns;
    private readonly ILogger<BillingService> _log;
    private readonly CancellationTokenSource _budget = new(Budget);
    private CancellationToken Ct => _budget.Token;

    public BillingService(MaxioAdvancedBillingClient client, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, BillingTurns turns, ILogger<BillingService> log)
    {
        _client = client;
        _brands = brands;
        _users = users;
        _turns = turns;
        _log = log;
    }

    public void Dispose() => _budget.Dispose();

    // ---------------------------------------------------------------- error translation

    private static BillingException Translate(int status, string? detail, bool write)
    {
        return status switch
        {
            404 => new BillingException(404, detail ?? "Not found in the billing system."),
            401 or 403 => new BillingException(502, "The billing system is unavailable."),
            429 => new BillingException(503, "The billing system is busy, try again later."),
            >= 400 and < 500 => new BillingException(status, detail ?? "The billing system refused the request."),
            _ => new BillingException(502, write
                ? "The billing system failed; the outcome of the request is unknown."
                : "The billing system failed.")
        };
    }

    private BillingException TranslateCommon(Exception ex, bool write)
    {
        switch (ex)
        {
            case ResponseDeserializationException d:
                _log.LogError("Maxio response not understood ({Status}) at {Call}", (int)d.StatusCode, d.Method);
                return (int)d.StatusCode is >= 200 and < 300
                    ? new BillingException(502, "The billing system answered with something unreadable; the outcome is unknown.", ex)
                    : Translate((int)d.StatusCode, null, write);
            case ApiException a:
                _log.LogWarning("Maxio refused {Method} with {Status}", a.Method, (int)a.StatusCode);
                return Translate((int)a.StatusCode, null, write);
            case SdkTimeoutException:
                _log.LogError(ex, "Maxio timed out");
                return new BillingException(503, write ? "The billing system did not answer; the outcome is unknown." : "The billing system did not answer.", ex);
            case SdkConnectionException:
                _log.LogError(ex, "Maxio unreachable");
                return new BillingException(503, write ? "The billing system could not be reached; the outcome is unknown." : "The billing system could not be reached.", ex);
            case AuthSchemeException:
                _log.LogError(ex, "Maxio credentials rejected or missing");
                return new BillingException(502, "The billing system is unavailable.", ex);
            case OperationCanceledException when _budget.IsCancellationRequested:
                return new BillingException(503, write ? "The request took too long; the outcome is unknown." : "The request took too long.", ex);
            default:
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex).Throw();
                throw ex;
        }
    }

    private static string? ErrorList(ErrorListResponseModel? m) =>
        m == null ? null : string.Join("; ", m.Errors.Distinct());

    private static string? ErrorMap(ErrorArrayMapResponseModel m) =>
        m.Errors == null ? null : string.Join("; ", m.Errors.Select(kv => kv.Key + ": " + string.Join(", ",
            (kv.Value.ValueKind == System.Text.Json.JsonValueKind.Array ? kv.Value.EnumerateArray().Select(x => x.ToString()) : new[] { kv.Value.ToString() }).Distinct())));

    private static string? Trim(string? s) => string.IsNullOrWhiteSpace(s) ? null : (s.Length > 300 ? s[..300] : s);

    /// <summary>A read, or a write whose error body is not typed (Case B).</summary>
    private async Task<T> Raw<T>(Func<Task<T>> call, bool write = false)
    {
        try { return await call(); }
        catch (ApiException<RawError> ex)
        {
            string? detail = null;
            try { detail = ex.Error.ReadAsString(); } catch { }
            _log.LogWarning("Maxio refused {Method} with {Status}", ex.Method, (int)ex.StatusCode);
            throw Translate((int)ex.StatusCode, ex.StatusCode == HttpStatusCode.NotFound ? null : Trim(detail), write);
        }
        catch (Exception ex) when (ex is not BillingException) { throw TranslateCommon(ex, write); }
    }

    /// <summary>A write with a typed (Case A) error; describe pulls the reason out of the typed body.</summary>
    private async Task<T> Typed<T, TError>(Func<Task<T>> call, Func<TError, string?> describe) where TError : ApiError
    {
        try { return await call(); }
        catch (ApiException<TError> ex)
        {
            string? detail = null;
            if (ex.Error.TryGetRawError(out var raw)) { try { detail = Trim(raw.ReadAsString()); } catch { } }
            else detail = describe(ex.Error);
            _log.LogWarning("Maxio refused {Method} with {Status}", ex.Method, (int)ex.StatusCode);
            throw Translate((int)ex.StatusCode, detail, true);
        }
        catch (Exception ex) when (ex is not BillingException) { throw TranslateCommon(ex, true); }
    }

    private static bool IsUnknownOutcome(Exception? ex) =>
        ex is SdkConnectionException || (ex is ResponseDeserializationException d && (int)d.StatusCode is >= 200 and < 300);

    /// <summary>After a dropped connection or a timeout: one read; a match is the success, else the error stands.</summary>
    private async Task<T> Settle<T>(Func<Task<T>> write, Func<Task<T?>> verify) where T : class
    {
        try { return await write(); }
        catch (BillingException b) when (IsUnknownOutcome(b.InnerException))
        {
            T? found = null;
            try { found = await verify(); } catch (Exception) { }
            if (found != null) return found;
            throw;
        }
    }

    // ---------------------------------------------------------------- identity

    public static string CustomerReference(ClaimsPrincipal user)
    {
        var name = user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
            throw new BillingException(401, "The token carries no user name.");
        return name.Trim().ToLowerInvariant();
    }

    // ---------------------------------------------------------------- plans

    private sealed record Offered(Product Product, CatalogBrand Brand);

    private static string BrandHandle(int brandId) => BRAND_HANDLE_PREFIX + brandId.ToString(CultureInfo.InvariantCulture);

    private static int? BrandIdFromHandle(string? handle) =>
        handle != null && handle.StartsWith(BRAND_HANDLE_PREFIX, StringComparison.Ordinal)
        && int.TryParse(handle[BRAND_HANDLE_PREFIX.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    private async Task<(List<Offered> Plans, bool Truncated)> OfferedPlans()
    {
        var brands = (await _brands.ListAsync()).ToDictionary(b => b.Id);
        var families = await Raw(() => _client.ProductFamilies.ListProductFamilies(new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: Ct));
        var plans = new List<Offered>();
        var truncated = false;
        foreach (var fam in families.Select(f => f.ProductFamily).Where(f => f != null && f.ArchivedAt == null))
        {
            var brandId = BrandIdFromHandle(fam!.Handle);
            if (brandId is null || !brands.TryGetValue(brandId.Value, out var brand) || fam.Id is null) continue;
            var familyId = fam.Id.Value.ToString(CultureInfo.InvariantCulture);
            for (var page = 1; ; page++)
            {
                if (page > MAX_PAGES) { truncated = true; break; }
                var pageNo = page;
                var products = await Raw(() => _client.ProductFamilies.ListProductsForProductFamily(
                    new Req.ProductFamilies.ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = familyId,
                        Page = pageNo,
                        PerPage = PAGE_SIZE
                    }, cancellationToken: Ct));
                plans.AddRange(products.Select(p => p.Product).Where(p => p.ArchivedAt == null).Select(p => new Offered(p, brand)));
                if (products.Count < PAGE_SIZE) break;
            }
        }
        return (plans, truncated);
    }

    private static PlanDto ToPlan(Product p, CatalogBrand b) => new(
        p.Id ?? 0, p.Handle ?? "", p.Name ?? "", p.Description, (p.PriceInCents ?? 0) / 100m,
        p.Interval, p.IntervalUnit?.Value, b.Id, b.Brand);

    public async Task<PlansResponse> ListPlans()
    {
        var (plans, truncated) = await OfferedPlans();
        return new PlansResponse(plans.Select(o => ToPlan(o.Product, o.Brand)).ToList(), truncated);
    }

    private async Task<Offered> RequireOffered(string? handle)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var (plans, truncated) = await OfferedPlans();
        var match = plans.FirstOrDefault(o => string.Equals(o.Product.Handle, handle.Trim(), StringComparison.Ordinal));
        if (match != null) return match;
        if (truncated) throw new BillingException(503, "The plan list is too long to check; try again later.");
        throw new BillingException(404, $"Plan '{handle}' is not available.");
    }

    // ---------------------------------------------------------------- subscriptions

    private static bool IsLive(Subscription s) =>
        s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired && s.State != SubscriptionState.FailedToCreate;

    private async Task<Subscription> Reread(int id)
    {
        var res = await Raw(() => _client.Subscriptions.ReadSubscription(new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: Ct));
        return res.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
    }

    private async Task<Subscription> Own(int subscriptionId, string reference)
    {
        Subscription sub;
        try { sub = await Reread(subscriptionId); }
        catch (BillingException b) when (b.Status == 404) { throw new BillingException(404, "Subscription not found."); }
        if (sub.Customer?.Reference == null || !string.Equals(sub.Customer.Reference, reference, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    private async Task<bool> IsPaid(Subscription sub)
    {
        if (sub.BalanceInCents is > 0) return false;
        for (var page = 1; ; page++)
        {
            if (page > MAX_PAGES) throw new BillingException(503, "Could not determine whether the subscription is paid; try again later.");
            var pageNo = page;
            var res = await Raw(() => _client.Invoices.ListInvoices(new Req.Invoices.ListInvoicesRequest
            {
                SubscriptionId = sub.Id,
                Status = InvoiceStatus.Open,
                Page = pageNo,
                PerPage = PAGE_SIZE
            }, cancellationToken: Ct));
            foreach (var inv in res.Invoices)
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0)
                    return false;
            if (res.Invoices.Count < PAGE_SIZE) return true;
        }
    }

    private async Task<SubscriptionDto> Dto(Subscription s, bool withPaid)
    {
        bool? paid = withPaid ? await IsPaid(s) : null;
        return new SubscriptionDto(s.Id ?? 0, s.State?.Value, s.Product?.Handle, s.Product?.Name, paid,
            s.CurrentPeriodEndsAt, s.CanceledAt, s.PaymentCollectionMethod?.Value);
    }

    public async Task<(SubscriptionDto Dto, bool Created)> Subscribe(ClaimsPrincipal user, string? planHandle)
    {
        var reference = CustomerReference(user);
        var plan = await RequireOffered(planHandle);
        var handle = plan.Product.Handle!;
        return await _turns.Take("subscribe:" + reference + ":" + handle, async () =>
        {
            var existing = await FindLive(reference, handle);
            if (existing != null) return (await Dto(existing, false), false);

            var site = (await Raw(() => _client.Sites.ReadSite(cancellationToken: Ct))).Site;
            var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

            var customer = await FindCustomer(reference);
            var create = customer != null
                ? new CreateSubscription { ProductHandle = handle, PaymentCollectionMethod = method, CustomerReference = reference }
                : new CreateSubscription { ProductHandle = handle, PaymentCollectionMethod = method, CustomerAttributes = await NewCustomer(user, reference) };

            var created = await Settle(
                () => Typed<SubscriptionResponse, CreateSubscriptionError>(
                    () => _client.Subscriptions.CreateSubscription(
                        new Req.Subscriptions.CreateSubscriptionOperationRequest { Body = new CreateSubscriptionRequest { Subscription = create } },
                        MaxioServiceCollectionExtensions.WriteOnce, Ct),
                    e => e.TryGetErrorListResponseModel(out var m) ? ErrorList(m) : null),
                async () =>
                {
                    var s = await FindLive(reference, handle);
                    return s == null ? null : new SubscriptionResponse { Subscription = s };
                });
            return (await Dto(created.Subscription ?? throw new BillingException(502, "The billing system returned no subscription."), false), true);
        }, Ct);
    }

    private async Task<Customer?> FindCustomer(string reference)
    {
        try
        {
            return (await Raw(() => _client.Customers.ReadCustomerByReference(new Req.Customers.ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: Ct))).Customer;
        }
        catch (BillingException b) when (b.Status == 404) { return null; }
    }

    private async Task<Subscription?> FindLive(string reference, string planHandle)
    {
        var customer = await FindCustomer(reference);
        if (customer?.Id == null) return null;
        var customerId = customer.Id.Value;
        var subs = await Raw(() => _client.Customers.ListCustomerSubscriptions(new Req.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: Ct));
        return subs.Select(s => s.Subscription).FirstOrDefault(s => s != null && IsLive(s)
            && s.Product?.Handle == planHandle && s.Customer?.Reference == reference);
    }

    private async Task<CustomerAttributes> NewCustomer(ClaimsPrincipal user, string reference)
    {
        var name = user.FindFirstValue(ClaimTypes.Name) ?? reference;
        var appUser = await _users.FindByNameAsync(name);
        var email = appUser?.Email;
        if (string.IsNullOrWhiteSpace(email) && name.Contains('@')) email = name;
        if (string.IsNullOrWhiteSpace(email))
            throw new BillingException(422, "Cannot create a billing customer: the account has no e-mail address.");
        var local = email.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
        var first = parts.Length > 0 ? parts[0] : "Shopper";
        var last = parts.Length > 1 ? string.Join(' ', parts.Skip(1)) : "Shopper";
        return new CustomerAttributes { Reference = reference, Email = email, FirstName = first, LastName = last };
    }

    public async Task<SubscriptionDto> GetSubscription(ClaimsPrincipal user, int id) =>
        await Dto(await Own(id, CustomerReference(user)), true);

    public async Task<SubscriptionDto> Pause(ClaimsPrincipal user, int id)
    {
        var reference = CustomerReference(user);
        return await _turns.Take("sub:" + id, async () =>
        {
            var sub = await Own(id, reference);
            if (sub.State == SubscriptionState.OnHold) return await Dto(sub, false);
            if (!IsLive(sub)) throw new BillingException(409, "A cancelled subscription cannot be paused.");
            var res = await Settle(
                () => Typed<SubscriptionResponse, PauseSubscriptionError>(
                    () => _client.SubscriptionStatus.PauseSubscription(new Req.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, MaxioServiceCollectionExtensions.WriteOnce, Ct),
                    e => e.TryGetErrorListResponseModel(out var m) ? ErrorList(m) : null),
                async () => { var s = await Reread(id); return s.State == SubscriptionState.OnHold ? new SubscriptionResponse { Subscription = s } : null; });
            return await Dto(res.Subscription ?? await Reread(id), false);
        }, Ct);
    }

    public async Task<SubscriptionDto> Resume(ClaimsPrincipal user, int id)
    {
        var reference = CustomerReference(user);
        return await _turns.Take("sub:" + id, async () =>
        {
            var sub = await Own(id, reference);
            if (sub.State != SubscriptionState.OnHold)
                throw new BillingException(409, "Only a paused subscription can be resumed.");
            var res = await Settle(
                () => Typed<SubscriptionResponse, ResumeSubscriptionError>(
                    () => _client.SubscriptionStatus.ResumeSubscription(new Req.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, MaxioServiceCollectionExtensions.WriteOnce, Ct),
                    e => e.TryGetErrorListResponseModel(out var m) ? ErrorList(m) : null),
                async () => { var s = await Reread(id); return s.State != SubscriptionState.OnHold ? new SubscriptionResponse { Subscription = s } : null; });
            return await Dto(res.Subscription ?? await Reread(id), false);
        }, Ct);
    }

    public async Task<SubscriptionDto> Cancel(ClaimsPrincipal user, int id)
    {
        var reference = CustomerReference(user);
        return await _turns.Take("sub:" + id, async () =>
        {
            var sub = await Own(id, reference);
            if (sub.State == SubscriptionState.Canceled) return await Dto(sub, false);
            var res = await Settle(
                () => Typed<SubscriptionResponse, CancelSubscriptionError>(
                    () => _client.SubscriptionStatus.CancelSubscription(
                        new Req.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id, Body = new CancellationRequest { Subscription = new CancellationOptions() } },
                        MaxioServiceCollectionExtensions.WriteOnce, Ct),
                    e => e.TryGetCancelSubscriptionErrorResponse(out var m) ? DescribeCancel(m) : null),
                async () => { var s = await Reread(id); return s.State == SubscriptionState.Canceled ? new SubscriptionResponse { Subscription = s } : null; });
            return await Dto(res.Subscription ?? await Reread(id), false);
        }, Ct);
    }

    private static string? DescribeCancel(CancelSubscriptionErrorResponse m) =>
        m.TryGetErrorListResponseModel(out var l) ? ErrorList(l) : null;

    public async Task<SubscriptionDto> Restart(ClaimsPrincipal user, int id)
    {
        var reference = CustomerReference(user);
        return await _turns.Take("sub:" + id, async () =>
        {
            var sub = await Own(id, reference);
            if (sub.State != SubscriptionState.Canceled && sub.State != SubscriptionState.Unpaid && sub.State != SubscriptionState.TrialEnded)
                throw new BillingException(409, "Only a cancelled subscription can be restarted.");
            var res = await Settle(
                () => Typed<SubscriptionResponse, ReactivateSubscriptionError>(
                    () => _client.SubscriptionStatus.ReactivateSubscription(
                        new Req.SubscriptionStatus.ReactivateSubscriptionOperationRequest { SubscriptionId = id, Body = new ReactivateSubscriptionRequest { PreserveBalance = true } },
                        MaxioServiceCollectionExtensions.WriteOnce, Ct),
                    e => e.TryGetErrorListResponseModel(out var m) ? ErrorList(m) : null),
                async () => { var s = await Reread(id); return s.State != SubscriptionState.Canceled ? new SubscriptionResponse { Subscription = s } : null; });
            return await Dto(res.Subscription ?? await Reread(id), false);
        }, Ct);
    }

    public async Task<SubscriptionDto> Switch(ClaimsPrincipal user, int id, string? planHandle)
    {
        var reference = CustomerReference(user);
        var plan = await RequireOffered(planHandle);
        var target = plan.Product.Handle!;
        return await _turns.Take("sub:" + id, async () =>
        {
            var sub = await Own(id, reference);
            if (sub.Product?.Handle == target) return await Dto(sub, false);
            await Settle(
                () => Typed<SubscriptionResponse, UpdateSubscriptionError>(
                    () => _client.Subscriptions.UpdateSubscription(
                        new Req.Subscriptions.UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = id,
                            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = target } }
                        }, MaxioServiceCollectionExtensions.WriteOnce, Ct),
                    e => e.TryGetErrorListResponseModel(out var m) ? ErrorList(m) : null),
                async () => { var s = await Reread(id); return s.Product?.Handle == target ? new SubscriptionResponse { Subscription = s } : null; });
            // Read the record back: it is what proves the switch took effect.
            var after = await Reread(id);
            if (after.Product?.Handle != target)
                throw new BillingException(502, "The billing system did not switch the plan.");
            return await Dto(after, false);
        }, Ct);
    }

    // ---------------------------------------------------------------- usage

    public async Task<UsageResponse> Usage(ClaimsPrincipal user, int id, string? dateText)
    {
        if (!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required, formatted YYYY-MM-DD.");
        var sub = await Own(id, CustomerReference(user));
        var offset = (sub.CurrentPeriodEndsAt ?? sub.NextAssessmentAt ?? sub.CreatedAt)?.Offset ?? TimeSpan.Zero;
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), offset);
        var until = since.AddDays(1);

        var comps = await Raw(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new Req.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: Ct));
        var result = new List<UsageComponentDto>();
        var truncated = false;
        foreach (var c in comps.Select(x => x.Component).Where(c => c != null && c.ArchivedAt == null && c.Kind == ComponentKind.MeteredComponent && c.ComponentId != null))
        {
            var componentId = c!.ComponentId!.Value;
            var entries = new List<UsageEntryDto>();
            for (var page = 1; ; page++)
            {
                if (page > MAX_PAGES) { truncated = true; break; }
                var pageNo = page;
                var usages = await Raw(() => _client.SubscriptionComponents.ListUsages(new Req.SubscriptionComponents.ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdCloneComponentPricePoint.Int(componentId),
                    SinceDate = since,
                    UntilDate = until,
                    Page = pageNo,
                    PerPage = PAGE_SIZE
                }, cancellationToken: Ct));
                foreach (var u in usages.Select(x => x.Usage))
                {
                    if (u?.CreatedAt == null) continue;
                    if (DateOnly.FromDateTime(u.CreatedAt.Value.ToOffset(offset).DateTime) != day) continue;
                    entries.Add(new UsageEntryDto(u.Id, QuantityOf(u), u.Memo, u.CreatedAt));
                }
                if (usages.Count < PAGE_SIZE) break;
            }
            result.Add(new UsageComponentDto(componentId, c.ComponentHandle, c.Name, c.UnitName, entries.Sum(e => e.Quantity), entries));
        }
        return new UsageResponse(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated);
    }

    private static decimal QuantityOf(Usage u)
    {
        if (u.Quantity is null) return 0m;
        if (u.Quantity.TryGetInt(out var i)) return i;
        if (u.Quantity.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0m;
    }

    // ---------------------------------------------------------------- staff: plans

    private async Task<ProductFamily> EnsureFamily(CatalogBrand brand)
    {
        var handle = BrandHandle(brand.Id);
        return await _turns.Take("family:" + handle, async () =>
        {
            async Task<ProductFamily?> Find() =>
                (await Raw(() => _client.ProductFamilies.ListProductFamilies(new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: Ct)))
                .Select(f => f.ProductFamily).FirstOrDefault(f => f != null && f.Handle == handle && f.ArchivedAt == null);

            var existing = await Find();
            if (existing != null) return existing;
            var created = await Settle(
                () => Typed<ProductFamilyResponse, CreateProductFamilyError>(
                    () => _client.ProductFamilies.CreateProductFamily(new Req.ProductFamilies.CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle } }
                    }, MaxioServiceCollectionExtensions.WriteOnce, Ct),
                    e => e.TryGetErrorListResponseModel(out var m) ? ErrorList(m) : null),
                async () => { var f = await Find(); return f == null ? null : new ProductFamilyResponse { ProductFamily = f }; });
            return created.ProductFamily ?? await Find() ?? throw new BillingException(502, "The billing system returned no product family.");
        }, Ct);
    }

    public async Task<PlanDto> CreatePlan(string? name, decimal? monthlyPrice, int? brandId, string? brandName)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (monthlyPrice is null || monthlyPrice <= 0) throw new BillingException(400, "monthlyPrice must be greater than zero.");
        if (decimal.Round(monthlyPrice.Value, 2) != monthlyPrice.Value) throw new BillingException(400, "monthlyPrice can have at most two decimals.");
        if (brandId is null && string.IsNullOrWhiteSpace(brandName)) throw new BillingException(400, "brandId is required: a plan belongs to one of the catalog brands.");

        var all = await _brands.ListAsync();
        var brand = brandId != null
            ? all.FirstOrDefault(b => b.Id == brandId)
            : all.FirstOrDefault(b => string.Equals(b.Brand, brandName!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brand == null) throw new BillingException(400, "Unknown brand: a plan must belong to a brand of the catalog.");

        var family = await EnsureFamily(brand);
        var familyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture);
        var cents = (long)decimal.Round(monthlyPrice.Value * 100m);
        var cleanName = name.Trim();
        var started = DateTimeOffset.UtcNow.AddMinutes(-1);
        // Maxio leaves the handle empty unless one is given, so build a unique one: shop prefix, brand, name slug, random tail.
        var slug = new string(cleanName.ToLowerInvariant().Select(ch => char.IsAsciiLetterOrDigit(ch) ? ch : '-').ToArray()).Trim('-');
        if (slug.Length > 30) slug = slug[..30].Trim('-');
        var planHandle = $"eshop-plan-{brand.Id}-{slug}-{Guid.NewGuid().ToString("N")[..8]}";
        var created = await Settle(
            () => Typed<ProductResponse, CreateProductError>(
                () => _client.Products.CreateProduct(new Req.Products.CreateProductRequest
                {
                    ProductFamilyId = familyId,
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = cleanName,
                            Description = $"{cleanName} ({brand.Brand})",
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false,
                            Handle = planHandle
                        }
                    }
                }, MaxioServiceCollectionExtensions.WriteOnce, Ct),
                e => e.TryGetErrorListResponseModel(out var m) ? ErrorList(m) : null),
            async () =>
            {
                var list = await Raw(() => _client.ProductFamilies.ListProductsForProductFamily(new Req.ProductFamilies.ListProductsForProductFamilyRequest
                { ProductFamilyId = familyId, PerPage = PAGE_SIZE }, cancellationToken: Ct));
                var p = list.Select(x => x.Product).FirstOrDefault(p => p.Name == cleanName && p.PriceInCents == cents && p.CreatedAt >= started);
                return p == null ? null : new ProductResponse { Product = p };
            });
        var product = created.Product;
        if (string.IsNullOrEmpty(product.Handle) && product.Id is { } newId)
            product = (await Raw(() => _client.Products.ReadProduct(new Req.Products.ReadProductRequest { ProductId = newId }, cancellationToken: Ct))).Product;
        return ToPlan(product, brand);
    }

    private async Task<Product> OfferedById(int planId)
    {
        Product? product;
        try { product = (await Raw(() => _client.Products.ReadProduct(new Req.Products.ReadProductRequest { ProductId = planId }, cancellationToken: Ct))).Product; }
        catch (BillingException b) when (b.Status == 404) { throw new BillingException(404, "Plan not found."); }
        var brandId = BrandIdFromHandle(product?.ProductFamily?.Handle);
        var brand = brandId == null ? null : (await _brands.ListAsync()).FirstOrDefault(b => b.Id == brandId);
        if (product == null || product.ArchivedAt != null || brand == null) throw new BillingException(404, "Plan not found.");
        return product;
    }

    public async Task<CurrencyPriceDto> SetCurrencyPrice(int planId, string? currencyText, decimal? price)
    {
        if (string.IsNullOrWhiteSpace(currencyText)) throw new BillingException(400, "currency is required.");
        if (price is null || price <= 0) throw new BillingException(400, "price must be greater than zero.");
        var wanted = price.Value;
        var currency = currencyText.Trim().ToUpperInvariant();
        var product = await OfferedById(planId);

        var site = (await Raw(() => _client.Sites.ReadSite(cancellationToken: Ct))).Site;
        var allowed = site.NonPrimaryCurrencies ?? new List<string>();
        if (allowed.Count > 0 && !allowed.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(400, $"Unsupported currency. Allowed: {string.Join(", ", allowed)}.");
        if (product.DefaultProductPricePointId is not { } pricePointId) throw new BillingException(409, "The plan has no default price point.");

        return await _turns.Take("currency:" + planId + ":" + currency, async () =>
        {
            async Task<CurrencyPrice?> Current() =>
                (await Raw(() => _client.ProductPricePoints.ReadProductPricePoint(new Req.ProductPricePoints.ReadProductPricePointRequest
                {
                    ProductId = ProductId.Int(planId),
                    PricePointId = PricePointIdCloneComponentPricePoint.Int(pricePointId),
                    CurrencyPrices = true
                }, cancellationToken: Ct))).PricePoint.CurrencyPrices?
                .FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase) && c.Role == CurrencyPriceRole.Baseline);

            bool Matches(CurrencyPrice? c) => c?.Price is { } p && (decimal)p == wanted;

            var cur = await Current();
            if (Matches(cur)) return new CurrencyPriceDto(planId, currency, wanted, cur!.FormattedPrice);

            if (cur?.Id is { } existingId)
            {
                await Settle(
                    () => Typed<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
                        () => _client.ProductPricePoints.UpdateProductCurrencyPrices(new Req.ProductPricePoints.UpdateProductCurrencyPricesRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new UpdateCurrencyPricesRequest { CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = existingId, Price = (double)wanted } } }
                        }, MaxioServiceCollectionExtensions.WriteOnce, Ct),
                        e => e.TryGetErrorArrayMapResponseModel(out var m) ? ErrorMap(m) : null),
                    async () => Matches(await Current()) ? new CurrencyPricesResponse { CurrencyPrices = new List<CurrencyPrice>() } : null);
            }
            else
            {
                // The create call takes whole currency units (an int); a fractional price is then set exactly through update.
                await Settle(
                    () => Typed<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                        () => _client.ProductPricePoints.CreateProductCurrencyPrices(new Req.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices = new[] { new CreateProductCurrencyPrice { Currency = currency, Price = (int)decimal.Truncate(wanted), Role = CurrencyPriceRole.Baseline } }
                            }
                        }, MaxioServiceCollectionExtensions.WriteOnce, Ct),
                        e => e.TryGetErrorArrayMapResponseModel(out var m) ? ErrorMap(m) : null),
                    async () => (await Current()) != null ? new CurrencyPricesResponse { CurrencyPrices = new List<CurrencyPrice>() } : null);
                var made = await Current();
                if (!Matches(made) && made?.Id is { } madeId)
                {
                    await Settle(
                        () => Typed<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
                            () => _client.ProductPricePoints.UpdateProductCurrencyPrices(new Req.ProductPricePoints.UpdateProductCurrencyPricesRequest
                            {
                                ProductPricePointId = pricePointId,
                                Body = new UpdateCurrencyPricesRequest { CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = madeId, Price = (double)wanted } } }
                            }, MaxioServiceCollectionExtensions.WriteOnce, Ct),
                            e => e.TryGetErrorArrayMapResponseModel(out var m) ? ErrorMap(m) : null),
                        async () => Matches(await Current()) ? new CurrencyPricesResponse { CurrencyPrices = new List<CurrencyPrice>() } : null);
                }
            }
            var stored = await Current() ?? throw new BillingException(502, "The currency price could not be read back.");
            return new CurrencyPriceDto(planId, currency, stored.Price.HasValue ? (decimal)stored.Price.Value : wanted, stored.FormattedPrice);
        }, Ct);
    }

    // ---------------------------------------------------------------- staff: next billing date

    public async Task<SubscriptionDto> SetNextBillingDate(int id, string? dateText)
    {
        if (!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required, formatted YYYY-MM-DD.");
        return await _turns.Take("sub:" + id, async () =>
        {
            Subscription sub;
            try { sub = await Reread(id); }
            catch (BillingException b) when (b.Status == 404) { throw new BillingException(404, "Subscription not found."); }
            if (!IsLive(sub)) throw new BillingException(409, "A cancelled or expired subscription has no next billing date.");
            var offset = (sub.CurrentPeriodEndsAt ?? sub.NextAssessmentAt ?? sub.CreatedAt)?.Offset ?? TimeSpan.Zero;
            var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
            if (day <= today) throw new BillingException(400, "The next billing date must be in the future.");
            bool OnDay(Subscription s) => s.NextAssessmentAt is { } n && DateOnly.FromDateTime(n.ToOffset(offset).DateTime) == day;
            if (OnDay(sub)) return await Dto(sub, false);

            var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
            await Settle(
                () => Typed<SubscriptionResponse, UpdateSubscriptionError>(
                    () => _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
                    }, MaxioServiceCollectionExtensions.WriteOnce, Ct),
                    e => e.TryGetErrorListResponseModel(out var m) ? ErrorList(m) : null),
                async () => { var s = await Reread(id); return OnDay(s) ? new SubscriptionResponse { Subscription = s } : null; });
            var after = await Reread(id);
            if (!OnDay(after))
                throw new BillingException(502, "The billing system did not apply the new billing date.");
            return await Dto(after, false);
        }, Ct);
    }
}
