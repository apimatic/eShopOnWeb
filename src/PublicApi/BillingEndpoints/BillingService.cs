using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using SdkSubscription = MaxioAdvancedBilling.Models.Subscription;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record PlanDto(int Id, string Handle, string Name, decimal MonthlyPrice, string? Brand);
public record ListPlansResponse(List<PlanDto> Plans, bool Truncated);
public record SubscriptionDto(int Id, string? State, string? PlanHandle, string? PlanName, bool Paid, DateTimeOffset? NextBillingAt);
public record UsageItemDto(int ComponentId, string? ComponentHandle, string? ComponentName, decimal Quantity, int Records);
public record DayUsageResponse(int SubscriptionId, string Date, List<UsageItemDto> Usage, bool Truncated);

/// <summary>All Maxio-backed billing operations. Maxio failures come back as an Outcome with a 4xx/5xx and a reason.</summary>
public class BillingService
{
    private const int PER_PAGE = 200;
    private const int MAX_PAGES = 100;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly ClaimStore _claims;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, ClaimStore claims, IReadRepository<CatalogBrand> brands, ILogger<BillingService> logger)
    {
        _client = client;
        _claims = claims;
        _brands = brands;
        _logger = logger;
    }

    // ---------- error boundary ----------

    private async Task<Outcome> Guard(Func<CancellationToken, Task<Outcome>> work, CancellationToken requestAborted, string op)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (BillingUnavailableException b)
        {
            return b.Outcome;
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio {Op}: unreadable response (HTTP {Status})", op, (int)ex.StatusCode);
            return Outcome.Fail(502, "Maxio returned a response that could not be processed.");
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            var reason = Reason(ex);
            _logger.LogWarning("Maxio {Op} refused: HTTP {Status} {Reason}", op, status, reason);
            if (status == 404) return Outcome.Fail(404, "Not found in Maxio: " + reason);
            if (status == 429) return Outcome.Fail(503, "Billing system is busy, retry later.");
            if (status is 401 or 403) return Outcome.Fail(502, "Billing system is unavailable.");
            if (status is >= 400 and < 500) return Outcome.Fail(422, reason);
            return Outcome.Fail(502, "Billing system error.");
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio {Op}: timeout", op);
            return Outcome.Fail(504, "Billing system did not answer in time; the outcome may be unknown, check before retrying.");
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio {Op}: connection failure", op);
            return Outcome.Fail(502, "Billing system is unreachable; the outcome may be unknown, check before retrying.");
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio {Op}: credentials missing or rejected", op);
            return Outcome.Fail(502, "Billing system is unavailable.");
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            return Outcome.Fail(504, "Billing system did not answer in time; the outcome may be unknown, check before retrying.");
        }
    }

    private static string Reason(ApiException ex)
    {
        static string J(IEnumerable<string> e) => string.Join("; ", e);
        static string Raw(RawError r)
        {
            try { var s = r.ReadAsString(); return string.IsNullOrWhiteSpace(s) ? $"HTTP {(int)r.StatusCode}" : s; }
            catch { return $"HTTP {(int)r.StatusCode}"; }
        }
        static string Map(IReadOnlyDictionary<string, System.Text.Json.JsonElement>? m) =>
            m == null ? "invalid request" : string.Join("; ", m.Select(k => k.Key + ": " + k.Value));
        try
        {
            switch (ex)
            {
                case ApiException<RawError> r: return Raw(r.Error);
                case ApiException<CreateSubscriptionError> e: return e.Error.Match(x => J(x.Errors), Raw);
                case ApiException<UpdateSubscriptionError> e: return e.Error.Match(x => J(x.Errors), Raw);
                case ApiException<PauseSubscriptionError> e: return e.Error.Match(x => J(x.Errors), Raw);
                case ApiException<ResumeSubscriptionError> e: return e.Error.Match(x => J(x.Errors), Raw);
                case ApiException<ReactivateSubscriptionError> e: return e.Error.Match(x => J(x.Errors), Raw);
                case ApiException<CreateProductError> e: return e.Error.Match(x => J(x.Errors), Raw);
                case ApiException<CreateProductFamilyError> e: return e.Error.Match(x => J(x.Errors), Raw);
                case ApiException<CreateProductCurrencyPricesError> e: return e.Error.Match(x => Map(x.Errors), Raw);
                case ApiException<UpdateProductCurrencyPricesError> e: return e.Error.Match(x => Map(x.Errors), Raw);
                case ApiException<CreateCustomerError> e: return e.Error.Match(x => x.Errors?.ToString() ?? "invalid customer", Raw);
            }
        }
        catch { /* fall through to the generic message */ }
        return $"Maxio refused the request (HTTP {(int)ex.StatusCode}).";
    }

    private sealed class BillingUnavailableException : Exception
    {
        public Outcome Outcome { get; }
        public BillingUnavailableException(Outcome o) : base(o.Error) { Outcome = o; }
    }

    // ---------- identity / ownership ----------

    public static string OwnerRef(string userName) => "eshop:" + userName.Trim().ToLowerInvariant();

    private async Task<(SdkSubscription? Sub, Outcome? Fail)> LoadOwned(int id, string userName, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
            var sub = r.Subscription;
            if (sub == null || !string.Equals(sub.Customer?.Reference, OwnerRef(userName), StringComparison.Ordinal))
                return (null, Outcome.Fail(404, "Subscription not found."));
            return (sub, null);
        }
        catch (ApiException ex) when ((int)ex.StatusCode == 404)
        {
            return (null, Outcome.Fail(404, "Subscription not found."));
        }
    }

    private Task<Outcome> Owned(int id, string? userName, CancellationToken requestAborted, string op,
        Func<SdkSubscription, CancellationToken, Task<Outcome>> work)
    {
        if (string.IsNullOrWhiteSpace(userName)) return Task.FromResult(Outcome.Fail(401, "No identity."));
        return Guard(async t =>
        {
            var (sub, fail) = await LoadOwned(id, userName, t);
            if (fail != null) return fail;
            return await work(sub!, t);
        }, requestAborted, op);
    }

    // ---------- plans ----------

    private async Task<(List<Product> Plans, bool Truncated)> VisiblePlans(CancellationToken ct)
    {
        var plans = new List<Product>();
        for (var page = 1; page <= MAX_PAGES; page++)
        {
            var items = await _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PER_PAGE }, cancellationToken: ct);
            plans.AddRange(items.Select(i => i.Product).Where(p => p.ArchivedAt == null));
            if (items.Count < PER_PAGE) return (plans, false);
        }
        return (plans, true);
    }

    private static PlanDto ToDto(Product p) =>
        new(p.Id ?? 0, p.Handle ?? "", p.Name ?? "", (p.PriceInCents ?? 0) / 100m, p.ProductFamily?.Name);

    public Task<Outcome> ListPlans(CancellationToken ct) => Guard(async t =>
    {
        var (plans, truncated) = await VisiblePlans(t);
        return Outcome.Ok(new ListPlansResponse(plans.Select(ToDto).ToList(), truncated));
    }, ct, "ListPlans");

    private async Task<(Product? Plan, Outcome? Fail)> FindPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) return (null, Outcome.Fail(400, "planHandle is required."));
        var (plans, truncated) = await VisiblePlans(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (plan != null) return (plan, null);
        return truncated
            ? (null, Outcome.Fail(502, "Plan catalogue too large to verify."))
            : (null, Outcome.Fail(404, $"Plan '{handle}' is not available."));
    }

    // ---------- subscribe ----------

    public Task<Outcome> Subscribe(string? userName, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(userName)) return Task.FromResult(Outcome.Fail(401, "No identity."));
        var owner = OwnerRef(userName);
        return _claims.RunAsync($"sub:{owner}:{planHandle?.Trim()}", () => Guard(async t =>
        {
            var (plan, fail) = await FindPlan(planHandle, t);
            if (fail != null) return fail;

            var (custId, cfail) = await EnsureCustomer(userName, owner, t);
            if (cfail != null) return cfail;

            var created = await CreateSub(CollectionMethod.Remittance, plan!.Handle!, custId, t);
            return Outcome.Ok(await ToSubDto(created.Subscription!, t), 201);
        }, ct, "Subscribe"), ct);
    }

    private async Task<SubscriptionResponse> CreateSub(CollectionMethod method, string handle, int custId, CancellationToken ct)
    {
        try
        {
            return await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = handle,
                        CustomerId = custId,
                        PaymentCollectionMethod = method
                    }
                }
            }, cancellationToken: ct);
        }
        catch (ApiException<CreateSubscriptionError> ex) when ((int)ex.StatusCode == 422 && method == CollectionMethod.Remittance
            && Reason(ex).Contains("collection", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning("Maxio refused remittance collection; retrying once with invoice collection");
            return await CreateSub(CollectionMethod.Invoice, handle, custId, ct);
        }
    }

    private async Task<(int Id, Outcome? Fail)> EnsureCustomer(string userName, string owner, CancellationToken ct)
    {
        try
        {
            var existing = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = owner }, cancellationToken: ct);
            if (existing.Customer.Id is int eid) return (eid, null);
        }
        catch (ApiException ex) when ((int)ex.StatusCode == 404) { }

        var name = userName.Trim();
        if (!Regex.IsMatch(name, @"^[^@\s]+@[^@\s]+\.[^@\s]+$"))
            return (0, Outcome.Fail(400, "Your account has no usable email address for billing."));
        try
        {
            var c = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = name.Split('@')[0], LastName = "Shopper", Email = name, Reference = owner }
                }
            }, cancellationToken: ct);
            return (c.Customer.Id ?? 0, null);
        }
        catch (ApiException<CreateCustomerError> ex) when ((int)ex.StatusCode == 422)
        {
            // already exists (race / earlier attempt): re-read by reference
            var again = await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = owner }, cancellationToken: ct);
            return (again.Customer.Id ?? 0, null);
        }
    }

    // ---------- read / paid ----------

    private async Task<bool> IsPaid(SdkSubscription sub, CancellationToken ct)
    {
        if (sub.BalanceInCents == null) throw new BillingUnavailableException(Outcome.Fail(502, "Billing balance unavailable."));
        if (sub.BalanceInCents > 0) return false;
        for (var page = 1; page <= MAX_PAGES; page++)
        {
            var inv = await _client.Invoices.ListInvoices(new ListInvoicesRequest
            { SubscriptionId = sub.Id, Status = InvoiceStatus.Open, Page = page, PerPage = PER_PAGE }, cancellationToken: ct);
            foreach (var i in inv.Invoices)
                if (decimal.TryParse(i.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0)
                    return false;
            if (inv.Invoices.Count < PER_PAGE) return true;
        }
        throw new BillingUnavailableException(Outcome.Fail(502, "Too many open invoices to verify payment status."));
    }

    private async Task<SubscriptionDto> ToSubDto(SdkSubscription sub, CancellationToken ct) =>
        new(sub.Id ?? 0, sub.State?.ToString(), sub.Product?.Handle, sub.Product?.Name, await IsPaid(sub, ct), sub.NextAssessmentAt);

    public Task<Outcome> GetSubscription(int id, string? user, CancellationToken ct) =>
        Owned(id, user, ct, "GetSubscription", async (s, t) => Outcome.Ok(await ToSubDto(s, t)));

    // ---------- state transitions ----------

    private Task<Outcome> Transition(int id, string? user, string op, Func<SdkSubscription, (bool Ok, string Why)> precheck,
        Func<CancellationToken, Task<SdkSubscription>> act, CancellationToken ct) =>
        string.IsNullOrWhiteSpace(user) ? Task.FromResult(Outcome.Fail(401, "No identity.")) :
        _claims.RunAsync($"st:{id}:{op}", () => Owned(id, user, ct, op, async (s, t) =>
        {
            var (ok, why) = precheck(s);
            if (!ok) return Outcome.Fail(409, why);
            var updated = await act(t);
            return Outcome.Ok(await ToSubDto(updated, t));
        }), ct);

    private static bool Is(SdkSubscription s, params SubscriptionState[] states) => s.State != null && states.Any(x => x == s.State);

    public Task<Outcome> Pause(int id, string? user, CancellationToken ct) => Transition(id, user, "pause",
        s => !Is(s, SubscriptionState.Active, SubscriptionState.Trialing) ? (false, "Only an active subscription can be paused.")
            : s.NextAssessmentAt is { } n && n - DateTimeOffset.UtcNow < TimeSpan.FromHours(24) ? (false, "A subscription can only be paused at least 24 hours before its next billing date.")
            : (true, ""),
        async t => (await _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription!, ct);

    public Task<Outcome> Resume(int id, string? user, CancellationToken ct) => Transition(id, user, "resume",
        s => Is(s, SubscriptionState.OnHold, SubscriptionState.Paused) ? (true, "") : (false, "Only a paused subscription can be resumed."),
        async t => (await _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription!, ct);

    public Task<Outcome> Cancel(int id, string? user, CancellationToken ct) => Transition(id, user, "cancel",
        s => Is(s, SubscriptionState.Canceled, SubscriptionState.Expired) ? (false, "Subscription is already cancelled.") : (true, ""),
        async t => (await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
        {
            SubscriptionId = id,
            Body = new CancellationRequest { Subscription = new CancellationOptions { CancellationMessage = "Cancelled by shopper" } }
        }, cancellationToken: t)).Subscription!, ct);

    public Task<Outcome> Restart(int id, string? user, CancellationToken ct) => Transition(id, user, "restart",
        s => Is(s, SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded) ? (true, "") : (false, "Only a cancelled subscription can be restarted."),
        async t => (await _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new ReactivateSubscriptionRequest { Resume = true, PreserveBalance = true }
        }, cancellationToken: t)).Subscription!, ct);

    // ---------- switch ----------

    public Task<Outcome> Switch(int id, string? user, string? planHandle, CancellationToken ct) =>
        string.IsNullOrWhiteSpace(user) ? Task.FromResult(Outcome.Fail(401, "No identity.")) :
        _claims.RunAsync($"sw:{id}:{planHandle?.Trim()}", () => Owned(id, user, ct, "switch", async (s, t) =>
        {
            var (plan, fail) = await FindPlan(planHandle, t);
            if (fail != null) return fail;
            if (string.Equals(s.Product?.Handle, plan!.Handle, StringComparison.Ordinal))
                return Outcome.Fail(409, "Subscription is already on that plan.");
            await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } }
            }, cancellationToken: t);
            var after = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription!;
            if (!string.Equals(after.Product?.Handle, plan.Handle, StringComparison.Ordinal))
                return Outcome.Fail(502, "Billing system did not apply the plan change.");
            return Outcome.Ok(await ToSubDto(after, t));
        }), ct);

    // ---------- usage ----------

    public Task<Outcome> Usage(int id, string? user, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            return Task.FromResult(Outcome.Fail(400, "date must be in the format YYYY-MM-DD."));
        return Owned(id, user, ct, "usage", async (s, t) =>
        {
            var offset = (s.CreatedAt ?? s.CurrentPeriodEndsAt ?? DateTimeOffset.UtcNow).Offset;
            var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), offset);
            var until = since.AddDays(1);
            var comps = await _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: t);
            var result = new List<UsageItemDto>();
            var truncated = false;
            foreach (var c in comps.Select(x => x.Component).Where(x => x != null && x.Kind == ComponentKind.MeteredComponent && x.ComponentId != null))
            {
                decimal total = 0;
                var count = 0;
                for (var page = 1; page <= MAX_PAGES; page++)
                {
                    var usages = await _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                        ComponentId = ComponentIdModel.Int(c!.ComponentId!.Value),
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PER_PAGE
                    }, cancellationToken: t);
                    foreach (var u in usages.Select(x => x.Usage))
                    {
                        if (u.CreatedAt is { } ca && DateOnly.FromDateTime(ca.ToOffset(offset).DateTime) != day) continue;
                        count++;
                        if (u.Quantity == null) continue;
                        if (u.Quantity.TryGetInt(out var qi)) total += qi;
                        else if (u.Quantity.TryGetString(out var qs) && decimal.TryParse(qs, NumberStyles.Number, CultureInfo.InvariantCulture, out var qd)) total += qd;
                    }
                    if (usages.Count < PER_PAGE) break;
                    if (page == MAX_PAGES) truncated = true;
                }
                result.Add(new UsageItemDto(c!.ComponentId!.Value, c.ComponentHandle, c.Name, total, count));
            }
            return Outcome.Ok(new DayUsageResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated));
        });
    }

    // ---------- admin: plans ----------

    private static string Slug(string name) => Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    public Task<Outcome> CreatePlan(string? name, decimal? monthlyPrice, string? brand, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name) || Slug(name).Length == 0) return Task.FromResult(Outcome.Fail(400, "name is required."));
        if (monthlyPrice is null or <= 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice)
            return Task.FromResult(Outcome.Fail(400, "monthlyPrice must be greater than zero with at most 2 decimals."));
        if (string.IsNullOrWhiteSpace(brand)) return Task.FromResult(Outcome.Fail(400, "brand is required."));
        var handle = Slug(name);
        return _claims.RunAsync($"plan:{handle}", async () =>
        {
            var brands = await _brands.ListAsync(ct);
            var match = brands.FirstOrDefault(b => string.Equals(b.Brand, brand.Trim(), StringComparison.Ordinal));
            if (match == null)
                return Outcome.Fail(400, $"Unknown brand '{brand}'. Valid brands: {string.Join(", ", brands.Select(b => b.Brand))}.");
            var cents = (long)decimal.Round(monthlyPrice.Value * 100m);
            return await Guard(async t =>
            {
                var famHandle = $"eshop-brand-{match.Id}";
                var families = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t);
                var fam = families.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == famHandle);
                int famId;
                if (fam?.Id is int fid) famId = fid;
                else
                {
                    var cf = await _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = match.Brand, Handle = famHandle } }
                    }, cancellationToken: t);
                    famId = cf.ProductFamily!.Id!.Value;
                }

                Product? existing = null;
                try { existing = (await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t)).Product; }
                catch (ApiException ex) when ((int)ex.StatusCode == 404) { }
                if (existing != null)
                {
                    return existing.PriceInCents == cents && existing.Name == name.Trim() && existing.ProductFamily?.Id == famId
                        ? Outcome.Ok(ToDto(existing), 201)
                        : Outcome.Fail(409, $"A plan with handle '{handle}' already exists with different attributes.");
                }

                var p = await _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = famId.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Handle = handle,
                            Description = name.Trim(),
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month
                        }
                    }
                }, cancellationToken: t);
                return Outcome.Ok(ToDto(p.Product), 201);
            }, ct, "CreatePlan");
        }, ct);
    }

    public Task<Outcome> SetCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
            return Task.FromResult(Outcome.Fail(400, "currency must be a 3-letter ISO code."));
        if (price is null or <= 0 || decimal.Round(price.Value, 2) != price)
            return Task.FromResult(Outcome.Fail(400, "price must be greater than zero with at most 2 decimals."));
        var cur = currency.Trim().ToUpperInvariant();
        return _claims.RunAsync($"ccy:{planId}:{cur}", () => Guard(async t =>
        {
            var product = (await _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: t)).Product;
            if (product.ArchivedAt != null || product.DefaultProductPricePointId is not int ppId)
                return Outcome.Fail(404, "Plan not found.");
            var site = (await _client.Sites.ReadSite(cancellationToken: t)).Site;
            if (string.Equals(site.Currency, cur, StringComparison.OrdinalIgnoreCase))
                return Outcome.Fail(409, $"{cur} is the site's primary currency; it is the plan's own price.");
            if (site.NonPrimaryCurrencies == null || !site.NonPrimaryCurrencies.Any(c => string.Equals(c, cur, StringComparison.OrdinalIgnoreCase)))
                return Outcome.Fail(409, $"Currency {cur} is not enabled on the billing site (multi-currency must be enabled with {cur} defined).");

            var read = new ReadProductPricePointRequest { ProductId = product.Id!.Value, PricePointId = ppId, CurrencyPrices = true };
            var pp = (await _client.ProductPricePoints.ReadProductPricePoint(read, cancellationToken: t)).PricePoint;
            if (pp.UseSiteExchangeRate == true)
                return Outcome.Fail(409, "This plan's price follows the site exchange rate; a fixed currency price cannot be set.");

            var existing = pp.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, cur, StringComparison.OrdinalIgnoreCase) && c.Role == CurrencyPriceRole.Baseline);
            if (existing?.Id is int cid)
            {
                await _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = ppId,
                    Body = new UpdateCurrencyPricesRequest { CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = cid, Price = (double)price.Value } } }
                }, cancellationToken: t);
            }
            else
            {
                await _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = ppId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new[] { new CreateProductCurrencyPrice { Currency = cur, Price = (int)price.Value, Role = CurrencyPriceRole.Baseline } }
                    }
                }, cancellationToken: t);
            }

            // Re-read to confirm the stored price equals what was requested.
            pp = (await _client.ProductPricePoints.ReadProductPricePoint(read, cancellationToken: t)).PricePoint;
            var stored = pp.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, cur, StringComparison.OrdinalIgnoreCase) && c.Role == CurrencyPriceRole.Baseline);
            if (stored?.Id is int sid && stored.Price != null && (decimal)stored.Price.Value != price.Value)
            {
                // Create takes a whole number; set the exact (fractional) price through update, then re-verify.
                await _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = ppId,
                    Body = new UpdateCurrencyPricesRequest { CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = sid, Price = (double)price.Value } } }
                }, cancellationToken: t);
                pp = (await _client.ProductPricePoints.ReadProductPricePoint(read, cancellationToken: t)).PricePoint;
                stored = pp.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, cur, StringComparison.OrdinalIgnoreCase) && c.Role == CurrencyPriceRole.Baseline);
            }
            if (stored?.Price == null || (decimal)stored.Price.Value != price.Value)
                return Outcome.Fail(502, "Billing system did not store the requested currency price.");
            return Outcome.Ok(new { planId, currency = cur, price = price.Value });
        }, ct, "SetCurrencyPrice"), ct);
    }

    // ---------- admin: next billing date ----------

    public Task<Outcome> SetNextBillingDate(int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            return Task.FromResult(Outcome.Fail(400, "date must be a real calendar date in the format YYYY-MM-DD."));
        return _claims.RunAsync($"nbd:{id}:{date}", () => Guard(async t =>
        {
            SdkSubscription sub;
            try { sub = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription!; }
            catch (ApiException ex) when ((int)ex.StatusCode == 404) { return Outcome.Fail(404, "Subscription not found."); }

            if (!Is(sub, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue, SubscriptionState.Unpaid, SubscriptionState.SoftFailure))
                return Outcome.Fail(409, $"A subscription in state '{sub.State}' is not billed; its next billing date cannot be set.");
            var offset = (sub.CreatedAt ?? sub.NextAssessmentAt ?? DateTimeOffset.UtcNow).Offset;
            var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
            if (day <= today) return Outcome.Fail(400, "The next billing date must be in the future.");
            var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
            await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
            }, cancellationToken: t);
            var after = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription!;
            var next = after.NextAssessmentAt;
            if (next == null || DateOnly.FromDateTime(next.Value.ToOffset(offset).DateTime) != day)
                return Outcome.Fail(502, "Billing system did not apply the next billing date.");
            return Outcome.Ok(new { subscriptionId = id, nextBillingDate = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) });
        }, ct, "SetNextBillingDate"), ct);
    }
}
