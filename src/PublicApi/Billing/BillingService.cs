using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Text.RegularExpressions;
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

/// <summary>Subscription billing on top of Maxio (system of record) through the Maxio SDK.</summary>
public class BillingService
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    private readonly MaxioAdvancedBillingClient _maxio;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient maxio, CatalogContext db,
        UserManager<ApplicationUser> users, ILogger<BillingService> logger)
    {
        _maxio = maxio;
        _db = db;
        _users = users;
        _logger = logger;
    }

    // ------------------------------------------------------------------ plans

    public async Task<ListPlansResponse> ListPlansAsync(CancellationToken ct)
    {
        var brands = await _db.CatalogBrands.AsNoTracking().ToDictionaryAsync(b => b.Id, b => b.Brand, ct);
        var plans = await _db.BillingPlans.AsNoTracking().OrderBy(p => p.Name).ToListAsync(ct);
        return new ListPlansResponse(plans.Select(p =>
            new PlanDto(p.Id, p.Handle, p.Name, p.MonthlyPrice, p.CatalogBrandId, brands.GetValueOrDefault(p.CatalogBrandId))).ToList());
    }

    // -------------------------------------------------------------- subscribe

    public async Task<SubscriptionDto> SubscribeAsync(ClaimsPrincipal principal, SubscribeRequest request, CancellationToken requestCt)
    {
        using var cts = Bounded(requestCt);
        var ct = cts.Token;
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
            throw new BillingException(400, "planHandle is required.");
        var plan = await _db.BillingPlans.AsNoTracking().FirstOrDefaultAsync(p => p.Handle == request.PlanHandle, ct)
            ?? throw new BillingException(404, $"No plan with handle '{request.PlanHandle}' is offered.");
        var user = await ResolveUserAsync(principal);

        // claim -> SDK call -> release: the claim row's primary key refuses a concurrent duplicate before Maxio is reached
        var claim = new BillingSubscriptionClaim { UserId = user.Id, PlanHandle = plan.Handle, Reference = $"{user.Id}:{plan.Handle}:{Guid.NewGuid():N}" };
        _db.BillingSubscriptionClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new BillingException(409, "A subscription to this plan is already being created for this user.");
        }

        try
        {
            var customerId = await EnsureCustomerAsync(user, ct);
            var existing = await ListSubscriptionsAsync(customerId, ct);
            if (existing.Any(s => s.Product?.Handle == plan.Handle && !IsEnded(s.State)))
                throw new BillingException(409, "You already hold a subscription to this plan.");

            var created = await CreateSubscriptionAsync(customerId, plan.Handle, claim.Reference, CollectionMethod.Remittance, ct);
            _logger.LogInformation("Maxio subscription {SubscriptionId} created for plan {Plan}", created.Id, plan.Handle);
            return await ToDtoAsync(created, ct);
        }
        finally
        {
            await ReleaseAsync(claim);
        }
    }

    private async Task<Subscription> CreateSubscriptionAsync(int customerId, string planHandle, string reference, CollectionMethod method, CancellationToken ct)
    {
        var request = new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = planHandle,
                    CustomerId = customerId,
                    PaymentCollectionMethod = method,
                    Reference = reference
                }
            }
        };
        try
        {
            var response = await _maxio.Subscriptions.CreateSubscription(request, cancellationToken: ct);
            return response.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
        }
        catch (ApiException<CreateSubscriptionError> ex) when (ex.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity && method == CollectionMethod.Remittance)
        {
            // The site may not accept remittance collection; invoice collection is the other no-card method.
            _logger.LogWarning("Maxio refused remittance collection ({Reason}); retrying with invoice collection", ListText(ex.Error));
            return await CreateSubscriptionAsync(customerId, planHandle, reference, CollectionMethod.Invoice, ct);
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            throw Translate(ex.StatusCode, ListText(ex.Error), ex);
        }
        catch (SdkConnectionException ex)
        {
            // outcome unknown: the write may have landed. Settle by looking the reference up.
            var found = (await ListSubscriptionsAsync(customerId, ct)).FirstOrDefault(s => s.Reference == reference);
            if (found != null) return found;
            throw new BillingException(503, "Maxio did not answer and the subscription could not be confirmed; try again later.", ex);
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw Translate(ex);
        }
    }

    // ------------------------------------------------------------- read / paid

    public async Task<SubscriptionDto> GetSubscriptionAsync(ClaimsPrincipal principal, int subscriptionId, CancellationToken requestCt)
    {
        using var cts = Bounded(requestCt);
        await EnsureOwnerAsync(principal, subscriptionId, cts.Token);
        var sub = await ReadSubscriptionAsync(subscriptionId, cts.Token);
        return await ToDtoAsync(sub, cts.Token);
    }

    private async Task<SubscriptionDto> ToDtoAsync(Subscription sub, CancellationToken ct)
    {
        var paid = await IsPaidAsync(sub, ct);
        var planName = sub.Product?.Name;
        if (sub.Product?.Handle is { } h)
        {
            var plan = await _db.BillingPlans.AsNoTracking().FirstOrDefaultAsync(p => p.Handle == h, ct);
            planName = plan?.Name ?? planName;
        }
        return new SubscriptionDto(sub.Id ?? 0, sub.State?.Value, sub.Product?.Handle, planName, paid,
            sub.BalanceInCents, sub.CurrentPeriodEndsAt, sub.CanceledAt);
    }

    /// <summary>paid = true only when nothing is owed: no balance, no past-due state and no open invoice with an amount due.</summary>
    private async Task<bool> IsPaidAsync(Subscription sub, CancellationToken ct)
    {
        if (sub.BalanceInCents is null || sub.BalanceInCents > 0) return false;
        if (sub.State == SubscriptionState.PastDue || sub.State == SubscriptionState.Unpaid || sub.State == SubscriptionState.SoftFailure)
            return false;

        const int perPage = 100;
        for (var page = 1; ; page++)
        {
            ListInvoicesResponse invoices;
            try
            {
                invoices = await _maxio.Invoices.ListInvoices(new MaxioAdvancedBilling.Requests.Invoices.ListInvoicesRequest
                {
                    SubscriptionId = sub.Id,
                    Status = InvoiceStatus.Open,
                    Page = page,
                    PerPage = perPage
                }, cancellationToken: ct);
            }
            catch (Exception ex) when (ex is SdkException)
            {
                throw Translate(ex);
            }
            foreach (var invoice in invoices.Invoices)
            {
                if (decimal.TryParse(invoice.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) ? due > 0 : invoice.DueAmount != null)
                    return false;
            }
            if (invoices.Invoices.Count < perPage) return true;
        }
    }

    // ----------------------------------------------------- state transitions

    public Task<SubscriptionDto> PauseAsync(ClaimsPrincipal p, int id, CancellationToken ct) =>
        Transition(p, id, ct, new[] { SubscriptionState.Active, SubscriptionState.Trialing }, null, "paused",
            s => s.State == SubscriptionState.OnHold,
            async token =>
            {
                var r = await _maxio.SubscriptionStatus.PauseSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.PauseSubscriptionRequest
                {
                    SubscriptionId = id,
                    Body = new PauseRequest { Hold = new AutoResume() }
                }, cancellationToken: token);
                return r.Subscription;
            }, e => e is ApiException<PauseSubscriptionError> x ? ListText(x.Error) : null);

    public Task<SubscriptionDto> ResumeAsync(ClaimsPrincipal p, int id, CancellationToken ct) =>
        Transition(p, id, ct, new[] { SubscriptionState.OnHold }, null, "resumed",
            s => s.State != SubscriptionState.OnHold,
            async token =>
            {
                var r = await _maxio.SubscriptionStatus.ResumeSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.ResumeSubscriptionRequest
                {
                    SubscriptionId = id
                }, cancellationToken: token);
                return r.Subscription;
            }, e => e is ApiException<ResumeSubscriptionError> x ? ListText(x.Error) : null);

    public Task<SubscriptionDto> CancelAsync(ClaimsPrincipal p, int id, CancellationToken ct) =>
        Transition(p, id, ct, null,
            new[] { SubscriptionState.Canceled, SubscriptionState.Expired, SubscriptionState.FailedToCreate, SubscriptionState.Pending, SubscriptionState.AwaitingSignup },
            "cancelled",
            s => s.State == SubscriptionState.Canceled,
            async token =>
            {
                var r = await _maxio.SubscriptionStatus.CancelSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest
                {
                    SubscriptionId = id
                }, new RequestOptions { MaxRetries = 0 }, token);
                return r.Subscription;
            }, e => e is ApiException<CancelSubscriptionError> x ? CancelText(x.Error) : null);

    public Task<SubscriptionDto> RestartAsync(ClaimsPrincipal p, int id, CancellationToken ct) =>
        Transition(p, id, ct, new[] { SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded }, null, "restarted",
            s => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing,
            async token =>
            {
                var r = await _maxio.SubscriptionStatus.ReactivateSubscription(new MaxioAdvancedBilling.Requests.SubscriptionStatus.ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new ReactivateSubscriptionRequest { Resume = Resume.Bool(true) }
                }, new RequestOptions { MaxRetries = 0 }, token);
                return r.Subscription;
            }, e => e is ApiException<ReactivateSubscriptionError> x ? ListText(x.Error) : null);

    /// <summary>Gate -> state precheck -> Maxio call; a lost connection is settled by re-reading the subscription.</summary>
    private async Task<SubscriptionDto> Transition(ClaimsPrincipal principal, int id, CancellationToken requestCt,
        SubscriptionState[]? allowed, SubscriptionState[]? blocked, string verb, Func<Subscription, bool> reached,
        Func<CancellationToken, Task<Subscription?>> call, Func<ApiException, string?> typedText)
    {
        using var cts = Bounded(requestCt);
        var ct = cts.Token;
        await EnsureOwnerAsync(principal, id, ct);
        var current = await ReadSubscriptionAsync(id, ct);
        if ((allowed != null && !allowed.Any(a => a == current.State)) || (blocked != null && blocked.Any(a => a == current.State)))
            throw new BillingException(409, $"A subscription in state '{current.State?.Value}' cannot be {verb}.");

        Subscription? result;
        try
        {
            result = await call(ct);
        }
        catch (SdkConnectionException ex)
        {
            result = await TrySettleAsync(id, reached, ct)
                ?? throw new BillingException(503, $"Maxio did not answer and the outcome could not be confirmed; the subscription may have been {verb}.", ex);
        }
        catch (ApiException ex)
        {
            throw Translate(ex.StatusCode, typedText(ex) ?? (ex is ApiException<RawError> raw ? RawText(raw.Error) : "Maxio refused the request."), ex);
        }
        catch (AuthSchemeException ex)
        {
            throw Translate(ex);
        }
        _logger.LogInformation("Maxio subscription {SubscriptionId} {Verb}, state {State}", id, verb, result?.State?.Value);
        return await ToDtoAsync(result ?? await ReadSubscriptionAsync(id, ct), ct);
    }

    private async Task<Subscription?> TrySettleAsync(int id, Func<Subscription, bool> reached, CancellationToken ct)
    {
        try
        {
            var s = await ReadSubscriptionAsync(id, ct);
            return reached(s) ? s : null;
        }
        catch (BillingException)
        {
            return null;
        }
    }

    // ----------------------------------------------------------------- switch

    public async Task<SubscriptionDto> SwitchAsync(ClaimsPrincipal principal, int id, SwitchRequest request, CancellationToken requestCt)
    {
        using var cts = Bounded(requestCt);
        var ct = cts.Token;
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
            throw new BillingException(400, "planHandle is required.");
        var plan = await _db.BillingPlans.AsNoTracking().FirstOrDefaultAsync(p => p.Handle == request.PlanHandle, ct)
            ?? throw new BillingException(404, $"No plan with handle '{request.PlanHandle}' is offered.");
        await EnsureOwnerAsync(principal, id, ct);
        var current = await ReadSubscriptionAsync(id, ct);
        if (current.Product?.Handle == plan.Handle)
            throw new BillingException(409, "The subscription is already on this plan.");

        var live = current.State == SubscriptionState.Active || current.State == SubscriptionState.Trialing;
        var ended = current.State == SubscriptionState.Canceled || current.State == SubscriptionState.TrialEnded;
        if (!live && !ended)
            throw new BillingException(409, $"A subscription in state '{current.State?.Value}' cannot be switched to another plan.");

        try
        {
            if (live)
            {
                await _maxio.SubscriptionProducts.MigrateSubscriptionProduct(new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle }
                    }
                }, cancellationToken: ct);
            }
            else
            {
                await _maxio.Subscriptions.UpdateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest
                    {
                        Subscription = new UpdateSubscription { ProductHandle = plan.Handle }
                    }
                }, cancellationToken: ct);
            }
        }
        catch (SdkConnectionException ex)
        {
            var settled = await TrySettleAsync(id, s => s.Product?.Handle == plan.Handle, ct);
            if (settled == null)
                throw new BillingException(503, "Maxio did not answer and the switch could not be confirmed.", ex);
        }
        catch (ApiException<MigrateSubscriptionProductError> ex) { throw Translate(ex.StatusCode, ListText(ex.Error), ex); }
        catch (ApiException<UpdateSubscriptionError> ex) { throw Translate(ex.StatusCode, ListText(ex.Error), ex); }
        catch (Exception ex) when (ex is SdkException) { throw Translate(ex); }

        var after = await ReadSubscriptionAsync(id, ct);
        if (after.Product?.Handle != plan.Handle)
            throw new BillingException(502, "Maxio did not move the subscription to the requested plan.");
        _logger.LogInformation("Maxio subscription {SubscriptionId} switched to plan {Plan}", id, plan.Handle);
        return await ToDtoAsync(after, ct);
    }

    // ------------------------------------------------------------------ usage

    public async Task<UsageDayDto> GetUsageAsync(ClaimsPrincipal principal, int id, string? date, CancellationToken requestCt)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required in the form YYYY-MM-DD.");
        using var cts = Bounded(requestCt);
        var ct = cts.Token;
        await EnsureOwnerAsync(principal, id, ct);

        var items = new List<UsageItemDto>();
        var totals = new List<UsageTotalDto>();
        try
        {
            var components = await _maxio.SubscriptionComponents.ListSubscriptionComponents(
                new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct);
            var since = new DateTimeOffset(day.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var until = new DateTimeOffset(day.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            foreach (var c in components.Select(x => x.Component).Where(x => x?.ComponentId != null && x.Kind == ComponentKind.MeteredComponent))
            {
                var sum = 0m;
                var summable = true;
                const int perPage = 200;
                for (var page = 1; ; page++)
                {
                    var usages = await _maxio.SubscriptionComponents.ListUsages(new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListUsagesRequest
                    {
                        SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                        ComponentId = ComponentIdModel.Int(c!.ComponentId!.Value),
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = perPage
                    }, cancellationToken: ct);
                    foreach (var u in usages.Select(x => x.Usage).Where(x => x?.CreatedAt != null))
                    {
                        if (DateOnly.FromDateTime(u!.CreatedAt!.Value.DateTime) != day) continue; // the timestamp's own (site) offset
                        string? q = null;
                        if (u.Quantity != null)
                        {
                            if (u.Quantity.TryGetString(out var qs)) q = qs;
                            else if (u.Quantity.TryGetInt(out var qi)) q = qi.ToString(CultureInfo.InvariantCulture);
                        }
                        if (q != null && decimal.TryParse(q, NumberStyles.Number, CultureInfo.InvariantCulture, out var qd)) sum += qd; else summable = false;
                        items.Add(new UsageItemDto(u.Id, c.ComponentId, c.ComponentHandle, q, u.OverageQuantity, u.Memo, u.CreatedAt));
                    }
                    if (usages.Count < perPage) break;
                }
                if (summable) totals.Add(new UsageTotalDto(c!.ComponentId, c.ComponentHandle, sum));
            }
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw Translate(ex);
        }
        return new UsageDayDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), items, totals, true);
    }

    // ------------------------------------------------------------- admin: plan

    public async Task<PlanDto> CreatePlanAsync(CreatePlanRequest request, CancellationToken requestCt)
    {
        using var cts = Bounded(requestCt);
        var ct = cts.Token;
        if (string.IsNullOrWhiteSpace(request.Name)) throw new BillingException(400, "name is required.");
        if (request.MonthlyPrice is null || request.MonthlyPrice <= 0 || decimal.Round(request.MonthlyPrice.Value, 2) != request.MonthlyPrice)
            throw new BillingException(400, "monthlyPrice must be a positive amount with at most 2 decimals.");

        var brands = await _db.CatalogBrands.AsNoTracking().ToListAsync(ct);
        var brand = request.BrandId != null
            ? brands.FirstOrDefault(b => b.Id == request.BrandId)
            : !string.IsNullOrWhiteSpace(request.Brand) ? brands.FirstOrDefault(b => string.Equals(b.Brand, request.Brand!.Trim(), StringComparison.OrdinalIgnoreCase)) : null;
        if (brand is null)
            throw new BillingException(422, request.BrandId == null && string.IsNullOrWhiteSpace(request.Brand)
                ? "brandId is required."
                : "The brand is not one of the shop's catalog brands.");

        var name = request.Name.Trim();
        var handle = Slug(name);
        if (handle.Length == 0) throw new BillingException(400, "name must contain letters or digits.");
        var priceCents = (long)(request.MonthlyPrice.Value * 100m);

        var claim = new BillingPlanClaim { Handle = handle };
        _db.BillingPlanClaims.Add(claim);
        try { await _db.SaveChangesAsync(ct); }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new BillingException(409, $"A plan with handle '{handle}' already exists.");
        }

        var created = false;
        try
        {
            var familyId = await EnsureFamilyAsync(brand.Brand, ct);
            var product = await CreateProductAsync(familyId, name, handle, priceCents, ct);
            var plan = new BillingPlan
            {
                Handle = product.Handle ?? handle,
                Name = name,
                MonthlyPrice = request.MonthlyPrice.Value,
                CatalogBrandId = brand.Id,
                MaxioProductId = product.Id ?? 0,
                MaxioProductFamilyId = familyId,
                MaxioDefaultPricePointId = product.DefaultProductPricePointId
            };
            _db.BillingPlans.Add(plan);
            await _db.SaveChangesAsync(ct);
            created = true;
            _logger.LogInformation("Plan {Handle} created as Maxio product {ProductId}", plan.Handle, plan.MaxioProductId);
            return new PlanDto(plan.Id, plan.Handle, plan.Name, plan.MonthlyPrice, brand.Id, brand.Brand);
        }
        finally
        {
            // the claim stays once the plan exists (it keeps the handle taken); it is released when Maxio refused
            if (!created) await ReleaseAsync(claim);
        }
    }

    private async Task<int> EnsureFamilyAsync(string brandName, CancellationToken ct)
    {
        var familyHandle = Slug("brand-" + brandName);
        try
        {
            var existing = await FindFamilyAsync(brandName, familyHandle, ct);
            if (existing != null) return existing.Value;
            try
            {
                var r = await _maxio.ProductFamilies.CreateProductFamily(new MaxioAdvancedBilling.Requests.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = brandName, Handle = familyHandle }
                    }
                }, cancellationToken: ct);
                return r.ProductFamily?.Id ?? throw new BillingException(502, "Maxio returned no product family.");
            }
            catch (Exception ex) when (ex is ApiException<CreateProductFamilyError> or SdkConnectionException)
            {
                var again = await FindFamilyAsync(brandName, familyHandle, ct); // lost race / unknown outcome
                if (again != null) return again.Value;
                if (ex is ApiException<CreateProductFamilyError> api) throw Translate(api.StatusCode, ListText(api.Error), api);
                throw;
            }
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw Translate(ex);
        }
    }

    private async Task<int?> FindFamilyAsync(string name, string handle, CancellationToken ct)
    {
        var all = await _maxio.ProductFamilies.ListProductFamilies(new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct);
        return all.Select(f => f.ProductFamily)
            .FirstOrDefault(f => f != null && f.ArchivedAt == null && (f.Handle == handle || string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)))?.Id;
    }

    private async Task<Product> CreateProductAsync(int familyId, string name, string handle, long priceCents, CancellationToken ct)
    {
        try
        {
            var r = await _maxio.Products.CreateProduct(new MaxioAdvancedBilling.Requests.Products.CreateProductRequest
            {
                ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name,
                        Handle = handle,
                        Description = name,
                        PriceInCents = priceCents,
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                        RequireCreditCard = false
                    }
                }
            }, cancellationToken: ct);
            return r.Product ?? throw new BillingException(502, "Maxio returned no product.");
        }
        catch (ApiException<CreateProductError> ex)
        {
            throw Translate(ex.StatusCode, ListText(ex.Error), ex);
        }
        catch (SdkConnectionException ex)
        {
            try
            {
                var found = await _maxio.Products.ReadProductByHandle(new MaxioAdvancedBilling.Requests.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct);
                if (found.Product != null) return found.Product;
            }
            catch (Exception inner) when (inner is SdkException) { }
            throw new BillingException(503, "Maxio did not answer and the plan could not be confirmed; try again later.", ex);
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw Translate(ex);
        }
    }

    // --------------------------------------------------- admin: currency price

    public async Task<CurrencyPriceDto> AddCurrencyPriceAsync(int planId, CurrencyPriceRequest request, CancellationToken requestCt)
    {
        using var cts = Bounded(requestCt);
        var ct = cts.Token;
        var plan = await _db.BillingPlans.AsNoTracking().FirstOrDefaultAsync(p => p.Id == planId, ct)
            ?? throw new BillingException(404, $"No plan with id {planId}.");
        var currency = request.Currency?.Trim().ToUpperInvariant();
        if (currency is null || !Regex.IsMatch(currency, "^[A-Z]{3}$"))
            throw new BillingException(400, "currency must be a 3-letter currency code.");
        // Maxio's currency-price body carries the price as an integer number of whole currency units
        // (its read-back shape is a decimal amount plus a formatted string), so fractions cannot be sent.
        if (request.Price is null || request.Price <= 0 || decimal.Truncate(request.Price.Value) != request.Price || request.Price > int.MaxValue)
            throw new BillingException(400, "price must be a positive whole number of currency units.");
        if (plan.MaxioDefaultPricePointId is null)
            throw new BillingException(409, "The plan has no price point in Maxio.");
        var units = (int)request.Price.Value;

        var claim = new BillingCurrencyPriceClaim { PlanId = planId, Currency = currency };
        _db.BillingCurrencyPriceClaims.Add(claim);
        try { await _db.SaveChangesAsync(ct); }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new BillingException(409, $"The plan is already priced in {currency}.");
        }

        var ok = false;
        try
        {
            var pricePointId = plan.MaxioDefaultPricePointId.Value;
            try
            {
                await _maxio.ProductPricePoints.CreateProductCurrencyPrices(new MaxioAdvancedBilling.Requests.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = units, Role = CurrencyPriceRole.Baseline }]
                    }
                }, cancellationToken: ct);
            }
            catch (ApiException<CreateProductCurrencyPricesError> ex)
            {
                throw Translate(ex.StatusCode, ErrorMapText(ex.Error), ex);
            }
            catch (SdkConnectionException) { /* settled by the read-back below */ }

            var read = await _maxio.ProductPricePoints.ReadProductPricePoint(new MaxioAdvancedBilling.Requests.ProductPricePoints.ReadProductPricePointRequest
            {
                ProductId = ProductIdModel.Int(plan.MaxioProductId),
                PricePointId = PricePointIdModel.Int(pricePointId),
                CurrencyPrices = true
            }, cancellationToken: ct);
            var cp = read.PricePoint?.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase))
                ?? throw new BillingException(503, "The currency price could not be confirmed in Maxio; try again later.");
            ok = true;
            _logger.LogInformation("Plan {PlanId} priced in {Currency}", planId, currency);
            return new CurrencyPriceDto(planId, currency, request.Price.Value, cp.FormattedPrice);
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw Translate(ex);
        }
        finally
        {
            if (!ok) await ReleaseCurrencyClaimAsync(claim);
        }
    }

    // ------------------------------------------------ admin: next billing date

    public async Task<NextBillingDateDto> SetNextBillingDateAsync(int id, NextBillingDateRequest request, CancellationToken requestCt)
    {
        using var cts = Bounded(requestCt);
        var ct = cts.Token;
        if (!DateOnly.TryParseExact(request.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required in the form YYYY-MM-DD and must be a real calendar date.");

        var sub = await ReadSubscriptionAsync(id, ct);
        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing && sub.State != SubscriptionState.PastDue)
            throw new BillingException(409, $"A subscription in state '{sub.State?.Value}' is not billed on a date.");
        var stamp = sub.CurrentPeriodEndsAt ?? sub.NextAssessmentAt
            ?? throw new BillingException(422, "The subscription's billing schedule has no timestamp to take the site's time offset from.");
        var offset = stamp.Offset;
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
        if (day <= today)
            throw new BillingException(422, "The next billing date must be in the future.");

        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
        try
        {
            await _maxio.Subscriptions.UpdateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
            }, cancellationToken: ct);
        }
        catch (ApiException<UpdateSubscriptionError> ex) { throw Translate(ex.StatusCode, ListText(ex.Error), ex); }
        catch (SdkConnectionException) { /* settled by the re-read below */ }
        catch (Exception ex) when (ex is SdkException) { throw Translate(ex); }

        var after = await ReadSubscriptionAsync(id, ct);
        var landed = after.CurrentPeriodEndsAt is { } end && DateOnly.FromDateTime(end.ToOffset(offset).DateTime) == day;
        if (!landed)
            throw new BillingException(503, "Maxio did not confirm the new billing date; try again later.");
        _logger.LogInformation("Maxio subscription {SubscriptionId} next billing date set to {Date}", id, day);
        return new NextBillingDateDto(id, after.State?.Value, after.CurrentPeriodEndsAt);
    }

    // --------------------------------------------------------------- plumbing

    private async Task<ApplicationUser> ResolveUserAsync(ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name ?? principal.FindFirst(ClaimTypes.Name)?.Value;
        if (string.IsNullOrEmpty(name)) throw new BillingException(401, "The token carries no user name.");
        return await _users.FindByNameAsync(name) ?? throw new BillingException(401, "The signed-in user no longer exists.");
    }

    private async Task<int> EnsureCustomerAsync(ApplicationUser user, CancellationToken ct)
    {
        var existing = await FindCustomerAsync(user.Id, ct);
        if (existing != null) return existing.Value;

        var email = user.Email ?? user.UserName ?? user.Id;
        var local = email.Contains('@') ? email[..email.IndexOf('@')] : email;
        try
        {
            var r = await _maxio.Customers.CreateCustomer(new MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = local.Length > 0 ? local : "Shopper", LastName = "Shopper", Email = email, Reference = user.Id }
                }
            }, cancellationToken: ct);
            return r.Customer?.Id ?? throw new BillingException(502, "Maxio returned no customer.");
        }
        catch (Exception ex) when (ex is ApiException<CreateCustomerError> or SdkConnectionException)
        {
            var again = await FindCustomerAsync(user.Id, ct); // lost race / unknown outcome
            if (again != null) return again.Value;
            if (ex is ApiException<CreateCustomerError> api)
                throw Translate(api.StatusCode, api.Error.TryGetRawError(out var raw) ? RawText(raw) : "Maxio refused the customer.", api);
            throw Translate(ex);
        }
        catch (Exception ex) when (ex is SdkException) { throw Translate(ex); }
    }

    private async Task<int?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _maxio.Customers.ReadCustomerByReference(new MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return r.Customer?.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex) when (ex is SdkException) { throw Translate(ex); }
    }

    private async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        try
        {
            var list = await _maxio.Customers.ListCustomerSubscriptions(new MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
            return list.Select(s => s.Subscription).Where(s => s != null).Select(s => s!).ToList();
        }
        catch (Exception ex) when (ex is SdkException) { throw Translate(ex); }
    }

    /// <summary>Ownership gate: the subscription must belong to the caller's Maxio customer, else 404.</summary>
    private async Task EnsureOwnerAsync(ClaimsPrincipal principal, int subscriptionId, CancellationToken ct)
    {
        var user = await ResolveUserAsync(principal);
        var customerId = await FindCustomerAsync(user.Id, ct);
        if (customerId != null && (await ListSubscriptionsAsync(customerId.Value, ct)).Any(s => s.Id == subscriptionId))
            return;
        throw new BillingException(404, "Subscription not found for this user.");
    }

    private async Task<Subscription> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        try
        {
            var r = await _maxio.Subscriptions.ReadSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
            return r.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            throw new BillingException(404, "Subscription not found.", ex);
        }
        catch (Exception ex) when (ex is SdkException) { throw Translate(ex); }
    }

    private static bool IsEnded(SubscriptionState? s) =>
        s == SubscriptionState.Canceled || s == SubscriptionState.Expired || s == SubscriptionState.FailedToCreate;

    private static CancellationTokenSource Bounded(CancellationToken requestCt)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestCt);
        cts.CancelAfter(Budget);
        return cts;
    }

    private async Task ReleaseAsync(BillingSubscriptionClaim claim)
    {
        try
        {
            _db.ChangeTracker.Clear();
            _db.BillingSubscriptionClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex) { _logger.LogError(ex, "Could not release subscription claim"); }
    }

    private async Task ReleaseCurrencyClaimAsync(BillingCurrencyPriceClaim claim)
    {
        try
        {
            _db.ChangeTracker.Clear();
            _db.BillingCurrencyPriceClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex) { _logger.LogError(ex, "Could not release currency claim"); }
    }

    private async Task ReleaseAsync(BillingPlanClaim claim)
    {
        try
        {
            _db.ChangeTracker.Clear();
            _db.BillingPlanClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex) { _logger.LogError(ex, "Could not release plan claim"); }
    }

    private static string Slug(string text) =>
        Regex.Replace(text.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    private static string RawText(RawError raw)
    {
        var body = raw.ReadAsString();
        return string.IsNullOrWhiteSpace(body) ? $"Maxio answered HTTP {(int)raw.StatusCode}." : body;
    }

    private static string ListText(ApiError error) =>
        error switch
        {
            CreateSubscriptionError e => Pick(e.TryGetErrorListResponse1(out var l) ? l : null, e),
            PauseSubscriptionError e => Pick(e.TryGetErrorListResponse1(out var l) ? l : null, e),
            ResumeSubscriptionError e => Pick(e.TryGetErrorListResponse1(out var l) ? l : null, e),
            ReactivateSubscriptionError e => Pick(e.TryGetErrorListResponse1(out var l) ? l : null, e),
            MigrateSubscriptionProductError e => Pick(e.TryGetErrorListResponse1(out var l) ? l : null, e),
            UpdateSubscriptionError e => Pick(e.TryGetErrorListResponse1(out var l) ? l : null, e),
            CreateProductError e => Pick(e.TryGetErrorListResponse1(out var l) ? l : null, e),
            CreateProductFamilyError e => Pick(e.TryGetErrorListResponse1(out var l) ? l : null, e),
            _ => "Maxio refused the request."
        };

    private static string Pick(ErrorListResponse1? list, ApiError error)
    {
        if (list != null && list.Errors.Count > 0) return string.Join("; ", list.Errors);
        return error.TryGetRawError(out var raw) ? RawText(raw) : "Maxio refused the request.";
    }

    private static string CancelText(CancelSubscriptionError e) =>
        e.TryGetRawError(out var raw) ? RawText(raw) : "Maxio refused the cancellation.";

    private static string ErrorMapText(CreateProductCurrencyPricesError e)
    {
        if (e.TryGetErrorArrayMapResponse1(out var map) && map.Errors != null && map.Errors.Count > 0)
            return string.Join("; ", map.Errors.Select(kv => $"{kv.Key}: {DistinctMessages(kv.Value)}"));
        return e.TryGetRawError(out var raw) ? RawText(raw) : "Maxio refused the currency price.";
    }

    private static string DistinctMessages(System.Text.Json.JsonElement value) =>
        value.ValueKind == System.Text.Json.JsonValueKind.Array
            ? string.Join(", ", value.EnumerateArray().Select(e => e.ToString()).Distinct())
            : value.ToString();

    private BillingException Translate(Exception ex) => ex switch
    {
        BillingException b => b,
        ApiException api => Translate(api.StatusCode, api is ApiException<RawError> raw ? RawText(raw.Error) : "Maxio refused the request.", api),
        SdkTimeoutException => new BillingException(503, "Maxio did not answer in time.", ex),
        SdkConnectionException => new BillingException(503, "Maxio is unreachable.", ex),
        AuthSchemeException => LogAndWrap(ex, 502, "The billing system rejected this application's credentials."),
        _ => new BillingException(502, "Unexpected billing system failure.", ex)
    };

    private BillingException LogAndWrap(Exception ex, int status, string message)
    {
        _logger.LogError(ex, "Maxio credential problem");
        return new BillingException(status, message, ex);
    }

    /// <summary>Maxio 4xx the caller can act on stay 4xx; our own credentials/quota and Maxio 5xx become 5xx.</summary>
    private BillingException Translate(System.Net.HttpStatusCode status, string reason, Exception inner)
    {
        var code = (int)status;
        _logger.LogWarning("Maxio answered {Status}: {Reason}", code, reason);
        return code switch
        {
            401 or 403 => new BillingException(502, "The billing system rejected this application's credentials.", inner),
            429 => new BillingException(503, "The billing system is busy; try again shortly.", inner),
            404 => new BillingException(404, reason, inner),
            >= 400 and < 500 => new BillingException(code is 400 or 409 or 422 ? code : 422, reason, inner),
            _ => new BillingException(502, "The billing system failed to process the request.", inner)
        };
    }
}
