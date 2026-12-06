using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Req = MaxioAdvancedBilling.Requests;
using Brand = Microsoft.eShopWeb.ApplicationCore.Entities.CatalogBrand;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public class BillingService
{
    private const int MaxPages = 50;
    private const int PerPage = 200;

    private readonly MaxioAdvancedBillingClient _maxio;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IReadRepository<Brand> _brands;
    private readonly ClaimService _claims;
    private readonly ILogger<BillingService> _log;

    public BillingService(MaxioAdvancedBillingClient maxio, UserManager<ApplicationUser> users,
        IReadRepository<Brand> brands, ClaimService claims, ILogger<BillingService> log)
    {
        _maxio = maxio;
        _users = users;
        _brands = brands;
        _claims = claims;
        _log = log;
    }

    private static string FamilyHandle(int brandId) => $"eshop-brand-{brandId}";

    // ---------- identity ----------

    public string CallerReference(ClaimsPrincipal user)
    {
        var name = user.FindFirst(ClaimTypes.Name)?.Value;
        if (string.IsNullOrWhiteSpace(name))
            throw new BillingException(401, "The token carries no user name.");
        return _users.NormalizeName(name) ?? name.ToUpperInvariant();
    }

    // ---------- plans ----------

    public record OfferedPlans(List<PlanDto> Plans, bool Truncated);

    public async Task<OfferedPlans> ListOfferedPlans(bool includeCardRequired, CancellationToken ct)
    {
        var plans = new List<PlanDto>();
        var truncated = false;
        foreach (var brand in await _brands.ListAsync(ct))
        {
            for (var page = 1; ; page++)
            {
                if (page > MaxPages) { truncated = true; break; }
                var pageNo = page;
                IReadOnlyList<ProductResponse> products;
                try
                {
                    products = await MaxioCall.Run(() => _maxio.ProductFamilies.ListProductsForProductFamily(
                        new Req.ProductFamilies.ListProductsForProductFamilyRequest
                        {
                            ProductFamilyId = $"handle:{FamilyHandle(brand.Id)}",
                            Page = pageNo,
                            PerPage = PerPage,
                        }, cancellationToken: ct), _log);
                }
                catch (BillingException be) when (be.StatusCode == 404)
                {
                    break; // brand has no family yet -> no plans
                }

                if (products.Count == 0) break;
                foreach (var pr in products)
                {
                    var p = pr.Product;
                    if (p?.Id is null || p.Handle is null || p.ArchivedAt is not null) continue;
                    if (!includeCardRequired && p.RequireCreditCard == true) continue;
                    plans.Add(new PlanDto(p.Id.Value, p.Handle, p.Name ?? p.Handle, (p.PriceInCents ?? 0) / 100m,
                        p.Interval, p.IntervalUnit?.ToString(), brand.Id, brand.Brand));
                }
                if (products.Count < PerPage) break;
            }
        }
        return new OfferedPlans(plans, truncated);
    }

    private async Task<PlanDto> RequireOfferedPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "planHandle is required.");
        var offered = await ListOfferedPlans(false, ct);
        var plan = offered.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan is not null) return plan;
        if (offered.Truncated)
            throw new BillingException(503, "The plan list is incomplete; cannot verify the plan.");
        throw new BillingException(404, $"Plan '{handle}' is not offered.");
    }

    // ---------- customer / ownership ----------

    private async Task<int?> FindCustomer(string reference, CancellationToken ct)
    {
        try
        {
            var found = await MaxioCall.Run(() => _maxio.Customers.ReadCustomerByReference(
                new Req.Customers.ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct), _log);
            return found.Customer?.Id;
        }
        catch (BillingException be) when (be.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<int> GetOrCreateCustomer(ClaimsPrincipal user, string reference, CancellationToken ct)
    {
        if (await FindCustomer(reference, ct) is int existing) return existing;

        var appUser = await _users.FindByNameAsync(user.FindFirst(ClaimTypes.Name)!.Value);
        var email = appUser?.Email;
        if (string.IsNullOrWhiteSpace(email))
            throw new BillingException(400, "The shopper has no email address on file.");
        using var claim = _claims.Claim($"customer:{reference}");
        try
        {
            var created = await MaxioCall.Run(() => _maxio.Customers.CreateCustomer(
                new Req.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new MaxioAdvancedBilling.Models.CreateCustomer
                        {
                            FirstName = email.Split('@')[0],
                            LastName = "Shopper",
                            Email = email,
                            Reference = reference,
                        }
                    }
                }, cancellationToken: ct), _log);
            return created.Customer?.Id ?? throw new BillingException(502, "Maxio returned no customer id.");
        }
        catch (BillingException be) when (be.InnerException is SdkConnectionException)
        {
            // unknown outcome: settle by re-reading with the reference
            return await FindCustomer(reference, ct) ?? throw be;
        }
    }

    public async Task<Subscription> LoadOwned(ClaimsPrincipal user, int subscriptionId, CancellationToken ct)
    {
        var reference = CallerReference(user);
        Subscription? s;
        try
        {
            s = await Read(subscriptionId, ct);
        }
        catch (BillingException be) when (be.StatusCode == 404)
        {
            throw new BillingException(404, "Subscription not found.");
        }
        if (!string.Equals(s.Customer?.Reference, reference, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return s;
    }

    private async Task<Subscription> Read(int id, CancellationToken ct) =>
        (await MaxioCall.Run(() => _maxio.Subscriptions.ReadSubscription(
            new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct), _log)).Subscription
        ?? throw new BillingException(502, "Maxio returned no subscription.");

    private static bool Is(Subscription s, SubscriptionState st) => s.State is not null && s.State.Equals(st);

    private static string? Errs(ApiException ex) => ex switch
    {
        ApiException<CreateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? MaxioCall.ErrorList(b) : null,
        ApiException<UpdateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? MaxioCall.ErrorList(b) : null,
        ApiException<PauseSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? MaxioCall.ErrorList(b) : null,
        ApiException<ResumeSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? MaxioCall.ErrorList(b) : null,
        ApiException<ReactivateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? MaxioCall.ErrorList(b) : null,
        ApiException<CreateProductError> e => e.Error.TryGetErrorListResponse1(out var b) ? MaxioCall.ErrorList(b) : null,
        ApiException<CreateProductFamilyError> e => e.Error.TryGetErrorListResponse1(out var b) ? MaxioCall.ErrorList(b) : null,
        ApiException<CreateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var b) ? b.Errors?.ToString() : null,
        ApiException<UpdateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var b) ? b.Errors?.ToString() : null,
        _ => null,
    };

    // ---------- subscribe ----------

    public async Task<SubscriptionDto> Subscribe(ClaimsPrincipal user, string? planHandle, CancellationToken ct)
    {
        var reference = CallerReference(user);
        var plan = await RequireOfferedPlan(planHandle, ct);
        var customerId = await GetOrCreateCustomer(user, reference, ct);
        var site = (await MaxioCall.Run(() => _maxio.Sites.ReadSite(cancellationToken: ct), _log)).Site;
        var method = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        using var claim = _claims.Claim($"subscribe:{reference}:{plan.Handle}");
        var subReference = $"eshop-{Guid.NewGuid():N}";
        try
        {
            var created = await MaxioCall.Run(() => _maxio.Subscriptions.CreateSubscription(
                new Req.Subscriptions.CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new MaxioAdvancedBilling.Models.CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method,
                            Reference = subReference,
                        }
                    }
                }, cancellationToken: ct), _log, Errs);
            return await ToDto(created.Subscription ?? throw new BillingException(502, "Maxio returned no subscription."), ct);
        }
        catch (BillingException be) when (be.InnerException is SdkConnectionException)
        {
            // unknown outcome: did Maxio create it? search by our own reference.
            SubscriptionResponse? found = null;
            try
            {
                found = await _maxio.Subscriptions.FindSubscription(
                    new Req.Subscriptions.FindSubscriptionRequest { Reference = subReference }, cancellationToken: ct);
            }
            catch (SdkException) { }
            if (found?.Subscription is not null) return await ToDto(found.Subscription, ct);
            throw;
        }
    }

    // ---------- read ----------

    private async Task<SubscriptionDto> ToDto(Subscription s, CancellationToken ct)
    {
        bool? paid = s.BalanceInCents is null ? null : s.BalanceInCents == 0;
        var determinable = paid is not null;
        if (paid == true && s.Id is int sid)
        {
            var site = (await MaxioCall.Run(() => _maxio.Sites.ReadSite(cancellationToken: ct), _log)).Site;
            if (site?.RelationshipInvoicingEnabled == true)
            {
                decimal due = 0;
                var complete = false;
                for (var page = 1; page <= MaxPages; page++)
                {
                    var pageNo = page;
                    var res = await MaxioCall.Run(() => _maxio.Invoices.ListInvoices(
                        new Req.Invoices.ListInvoicesRequest { SubscriptionId = sid, Page = pageNo, PerPage = PerPage }, cancellationToken: ct), _log);
                    foreach (var inv in res.Invoices)
                    {
                        if (inv.Status is null) continue;
                        if (inv.Status.Equals(InvoiceStatus.Open) || inv.Status.Equals(InvoiceStatus.Pending) || inv.Status.Equals(InvoiceStatus.Processing))
                            if (decimal.TryParse(inv.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) due += d;
                    }
                    if (res.Invoices.Count < PerPage) { complete = true; break; }
                }
                if (!complete) { paid = null; determinable = false; }
                else paid = due == 0;
            }
        }
        return new SubscriptionDto(s.Id ?? 0, s.State?.ToString(), s.Product?.Handle, s.Product?.Name, s.BalanceInCents,
            paid, determinable, s.CurrentPeriodEndsAt);
    }

    public async Task<SubscriptionDto> Get(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        var s = await LoadOwned(user, id, ct);
        if (s.BalanceInCents is null)
            throw new BillingException(502, "Maxio did not report a balance, so paid status is unknown.");
        return await ToDto(s, ct);
    }

    // ---------- state changes ----------

    /// <summary>Runs a write under a claim; if the connection fails afterwards, re-reads the subscription and
    /// accepts the result when it already shows the expected outcome.</summary>
    private async Task<SubscriptionDto> Write(int id, string op, Func<Task> call, Func<Subscription, bool> done, CancellationToken ct)
    {
        using var claim = _claims.Claim($"sub:{id}:{op}");
        try
        {
            await call();
        }
        catch (BillingException be) when (be.InnerException is SdkConnectionException)
        {
            Subscription now;
            try { now = await Read(id, ct); } catch (BillingException) { throw be; }
            if (!done(now)) throw;
        }
        return await ToDto(await Read(id, ct), ct);
    }

    public async Task<SubscriptionDto> Pause(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        var s = await LoadOwned(user, id, ct);
        if (Is(s, SubscriptionState.OnHold)) throw new BillingException(409, "Subscription is already paused.");
        if (Is(s, SubscriptionState.Canceled) || Is(s, SubscriptionState.Expired))
            throw new BillingException(409, $"A {s.State} subscription cannot be paused.");
        return await Write(id, "pause", () => MaxioCall.Run(() => _maxio.SubscriptionStatus.PauseSubscription(
            new Req.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct), _log, Errs),
            n => Is(n, SubscriptionState.OnHold), ct);
    }

    public async Task<SubscriptionDto> Resume(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        var s = await LoadOwned(user, id, ct);
        if (!Is(s, SubscriptionState.OnHold)) throw new BillingException(409, "Only a paused subscription can be resumed.");
        return await Write(id, "resume", () => MaxioCall.Run(() => _maxio.SubscriptionStatus.ResumeSubscription(
            new Req.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct), _log, Errs),
            n => !Is(n, SubscriptionState.OnHold), ct);
    }

    public async Task<SubscriptionDto> Cancel(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        var s = await LoadOwned(user, id, ct);
        if (Is(s, SubscriptionState.Canceled)) throw new BillingException(409, "Subscription is already canceled.");
        return await Write(id, "cancel", () => MaxioCall.Run(() => _maxio.SubscriptionStatus.CancelSubscription(
            new Req.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct), _log),
            n => Is(n, SubscriptionState.Canceled), ct);
    }

    public async Task<SubscriptionDto> Restart(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        var s = await LoadOwned(user, id, ct);
        if (!Is(s, SubscriptionState.Canceled)) throw new BillingException(409, "Only a canceled subscription can be restarted.");
        return await Write(id, "restart", () => MaxioCall.Run(() => _maxio.SubscriptionStatus.ReactivateSubscription(
            new Req.SubscriptionStatus.ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true), PreserveBalance = true },
            }, cancellationToken: ct), _log, Errs),
            n => !Is(n, SubscriptionState.Canceled), ct);
    }

    public async Task<SubscriptionDto> Switch(ClaimsPrincipal user, int id, string? planHandle, CancellationToken ct)
    {
        var s = await LoadOwned(user, id, ct);
        var plan = await RequireOfferedPlan(planHandle, ct);
        if (string.Equals(s.Product?.Handle, plan.Handle, StringComparison.Ordinal))
            throw new BillingException(409, "Subscription is already on that plan.");
        var dto = await Write(id, "switch", () => MaxioCall.Run(() => _maxio.Subscriptions.UpdateSubscription(
            new Req.Subscriptions.UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest
                {
                    Subscription = new MaxioAdvancedBilling.Models.UpdateSubscription { ProductHandle = plan.Handle }
                },
            }, cancellationToken: ct), _log, Errs),
            n => n.Product?.Handle == plan.Handle, ct);
        if (dto.PlanHandle != plan.Handle)
            throw new BillingException(502, "Maxio did not move the subscription to the requested plan.");
        return dto;
    }

    // ---------- usage ----------

    public async Task<UsageResponse> Usage(ClaimsPrincipal user, int id, string? dateText, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            throw new BillingException(400, "date must be given as YYYY-MM-DD.");
        await LoadOwned(user, id, ct);
        var comps = await MaxioCall.Run(() => _maxio.SubscriptionComponents.ListSubscriptionComponents(
            new Req.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct), _log);

        var since = new DateTimeOffset(DateTime.SpecifyKind(date, DateTimeKind.Utc));
        var until = since.AddDays(1);
        var entries = new List<UsageEntryDto>();
        var truncated = false;
        foreach (var c in comps)
        {
            var comp = c.Component;
            if (comp?.ComponentId is not int cid || comp.ArchivedAt is not null) continue;
            if (comp.Kind is null || !(comp.Kind.Equals(ComponentKind.MeteredComponent) || comp.Kind.Equals(ComponentKind.PrepaidUsageComponent))) continue;
            for (var page = 1; ; page++)
            {
                if (page > MaxPages) { truncated = true; break; }
                var pageNo = page;
                var usages = await MaxioCall.Run(() => _maxio.SubscriptionComponents.ListUsages(
                    new Req.SubscriptionComponents.ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = cid,
                        SinceDate = since,
                        UntilDate = until,
                        Page = pageNo,
                        PerPage = PerPage,
                    }, cancellationToken: ct), _log);
                foreach (var ur in usages)
                {
                    var u = ur.Usage;
                    if (u?.CreatedAt is not DateTimeOffset at || at.Date != date.Date) continue;
                    var qty = u.Quantity?.Match(s => s, i => i.ToString(CultureInfo.InvariantCulture), j => j.ToString());
                    entries.Add(new UsageEntryDto(u.Id, cid, comp.Name, u.Memo, at, qty));
                }
                if (usages.Count < PerPage) break;
            }
        }
        return new UsageResponse(date.ToString("yyyy-MM-dd"), entries, truncated);
    }

    // ---------- staff ----------

    private static string Slug(string name)
    {
        var chars = name.Trim().ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) ? ch : '-').ToArray();
        return string.Join("-", new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
    }

    public async Task<CreatePlanResponse> CreatePlan(CreatePlanRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Name)) throw new BillingException(400, "name is required.");
        if (req.Price is null || req.Price <= 0) throw new BillingException(400, "price must be greater than zero.");
        if (req.BrandId is null) throw new BillingException(400, "brandId is required.");
        var brand = await _brands.GetByIdAsync(req.BrandId.Value, ct)
            ?? throw new BillingException(404, $"Brand {req.BrandId} is not in the shop's catalog.");
        var name = req.Name.Trim();
        var handle = $"{Slug(name)}-b{brand.Id}";
        var cents = (long)Math.Round(req.Price.Value * 100m, MidpointRounding.AwayFromZero);

        using var claim = _claims.Claim($"plan:{brand.Id}:{handle}");
        await EnsureFamily(brand, ct);

        try
        {
            var created = await MaxioCall.Run(() => _maxio.Products.CreateProduct(
                new Req.Products.CreateProductRequest
                {
                    ProductFamilyId = $"handle:{FamilyHandle(brand.Id)}",
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name,
                            Description = name,
                            Handle = handle,
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false,
                        }
                    }
                }, cancellationToken: ct), _log, Errs);
            return ToPlan(created.Product, brand.Id, name, req.Price.Value, handle);
        }
        catch (BillingException be) when (be.InnerException is SdkConnectionException)
        {
            var found = await MaxioCall.Run(() => _maxio.Products.ReadProductByHandle(
                new Req.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct), _log);
            return ToPlan(found.Product, brand.Id, name, req.Price.Value, handle);
        }
        catch (BillingException be) when (be.StatusCode == 422)
        {
            throw new BillingException(409, be.Message, be);
        }
    }

    private static CreatePlanResponse ToPlan(Product? p, int brandId, string name, decimal price, string handle) =>
        new(p?.Id ?? throw new BillingException(502, "Maxio returned no product."), p.Handle ?? handle, name, price, brandId);

    private async Task EnsureFamily(Brand brand, CancellationToken ct)
    {
        var handle = FamilyHandle(brand.Id);
        var families = await MaxioCall.Run(() => _maxio.ProductFamilies.ListProductFamilies(
            new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct), _log);
        if (families.Any(f => f.ProductFamily?.Handle == handle)) return;
        try
        {
            await MaxioCall.Run(() => _maxio.ProductFamilies.CreateProductFamily(
                new Req.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new MaxioAdvancedBilling.Models.CreateProductFamily { Name = brand.Brand, Handle = handle }
                    }
                }, cancellationToken: ct), _log, Errs);
        }
        catch (BillingException be) when (be.InnerException is SdkConnectionException || be.StatusCode == 422)
        {
            var again = await MaxioCall.Run(() => _maxio.ProductFamilies.ListProductFamilies(
                new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct), _log);
            if (!again.Any(f => f.ProductFamily?.Handle == handle)) throw;
        }
    }

    public async Task<CurrencyPriceResponse> AddCurrencyPrice(int planId, CurrencyPriceRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Currency)) throw new BillingException(400, "currency is required.");
        if (req.Price is null || req.Price <= 0) throw new BillingException(400, "price must be greater than zero.");
        var currency = req.Currency.Trim().ToUpperInvariant();

        _ = (await ListOfferedPlans(true, ct)).Plans.FirstOrDefault(p => p.PlanId == planId)
            ?? throw new BillingException(404, $"Plan {planId} not found.");

        var site = (await MaxioCall.Run(() => _maxio.Sites.ReadSite(cancellationToken: ct), _log)).Site;
        if (string.Equals(site?.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(400, $"{currency} is the site's primary currency; use the plan price.");
        if (site?.NonPrimaryCurrencies is null || !site.NonPrimaryCurrencies.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(400, $"{currency} is not enabled for the billing site.");

        var product = (await MaxioCall.Run(() => _maxio.Products.ReadProduct(
            new Req.Products.ReadProductRequest { ProductId = planId }, cancellationToken: ct), _log)).Product
            ?? throw new BillingException(502, "Maxio returned no product.");
        if (product.TrialPriceInCents is > 0 || product.InitialChargeInCents is > 0)
            throw new BillingException(409, "Plans with a trial or initial charge cannot be priced here.");
        var pricePointId = product.DefaultProductPricePointId
            ?? throw new BillingException(409, "The plan has no default price point.");

        using var claim = _claims.Claim($"currency:{planId}:{currency}");
        var existing = (await MaxioCall.Run(() => _maxio.ProductPricePoints.ReadProductPricePoint(
            new Req.ProductPricePoints.ReadProductPricePointRequest
            { ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true }, cancellationToken: ct), _log)).PricePoint;
        if (existing?.UseSiteExchangeRate == true)
            throw new BillingException(409, "The plan's price follows the site exchange rate and cannot be priced explicitly.");
        var current = existing?.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));

        var whole = (int)Math.Round(req.Price.Value, MidpointRounding.AwayFromZero);
        var id = current?.Id;
        if (current is null)
        {
            var created = await MaxioCall.Run(() => _maxio.ProductPricePoints.CreateProductCurrencyPrices(
                new Req.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = whole, Role = CurrencyPriceRole.Baseline }]
                    }
                }, cancellationToken: ct), _log, Errs);
            id = created.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase))?.Id;
        }
        if (id is int cpId)
        {
            await MaxioCall.Run(() => _maxio.ProductPricePoints.UpdateProductCurrencyPrices(
                new Req.ProductPricePoints.UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = [new UpdateCurrencyPrice { Id = cpId, Price = (double)req.Price.Value }]
                    }
                }, cancellationToken: ct), _log, Errs);
        }
        return new CurrencyPriceResponse(planId, currency, req.Price.Value);
    }

    public async Task<NextBillingDateResponse> SetNextBillingDate(int id, NextBillingDateRequest req, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(req.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            throw new BillingException(400, "date must be given as YYYY-MM-DD.");
        if (date.Date <= DateTime.UtcNow.Date)
            throw new BillingException(400, "date must be in the future.");
        var s = await Read(id, ct);
        if (!(Is(s, SubscriptionState.Active) || Is(s, SubscriptionState.Trialing) || Is(s, SubscriptionState.PastDue)))
            throw new BillingException(409, $"A subscription in state '{s.State}' has no next billing date to change.");
        var offset = s.CurrentPeriodEndsAt?.Offset ?? s.NextAssessmentAt?.Offset ?? TimeSpan.Zero;
        var at = new DateTimeOffset(date.Year, date.Month, date.Day, 12, 0, 0, offset);

        using var claim = _claims.Claim($"sub:{id}:nextbilling");
        Func<Subscription, bool> done = n => (n.NextAssessmentAt ?? n.CurrentPeriodEndsAt)?.ToOffset(offset).Date == date.Date;
        try
        {
            await MaxioCall.Run(() => _maxio.Subscriptions.UpdateSubscription(
                new Req.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest
                    {
                        Subscription = new MaxioAdvancedBilling.Models.UpdateSubscription { NextBillingAt = at }
                    }
                }, cancellationToken: ct), _log, Errs);
        }
        catch (BillingException be) when (be.InnerException is SdkConnectionException)
        {
            if (!done(await Read(id, ct))) throw;
        }
        var after = await Read(id, ct);
        if (!done(after))
            throw new BillingException(502, "Maxio accepted the update but the next billing date did not change.");
        return new NextBillingDateResponse(id, date.ToString("yyyy-MM-dd"));
    }
}
