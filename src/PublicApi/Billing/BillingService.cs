using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using E = MaxioAdvancedBilling.Models.Enums;
using M = MaxioAdvancedBilling.Models;
using R = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int PlanId, string Handle, string Name, decimal Price, int? Interval, string? IntervalUnit, int BrandId, string Brand);
public record PlanListDto(IReadOnlyList<PlanDto> Plans, bool Truncated);
public record SubscriptionDto(
    int Id, string? PlanHandle, string? PlanName, string? State, long? BalanceInCents, bool Paid, bool PaidUnknown,
    DateTimeOffset? NextBillingAt, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? CanceledAt);
public record UsageEntryDto(long? Id, string? Quantity, string? Memo, DateTimeOffset? CreatedAt);
public record UsageComponentDto(int ComponentId, string? Handle, string? Name, string? UnitName, IReadOnlyList<UsageEntryDto> Entries, decimal TotalQuantity);
public record UsageDto(string Date, IReadOnlyList<UsageComponentDto> Components, bool Truncated);
public record AdminPlanDto(int PlanId, string Handle, string Name, decimal Price, int BrandId, string Brand);
public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);
public record NextBillingDateDto(int SubscriptionId, string Date, string State);

/// <summary>
/// All Maxio calls of the subscription-billing features. Maxio is the system of record;
/// the only thing stored locally is a short-lived claim that stops duplicate creates.
/// </summary>
public class BillingService
{
    private const string FAMILY_PREFIX = "eshop-brand-";
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    private const int MAX_PAGES = 25;

    private readonly MaxioAdvancedBillingClient _maxio;
    private readonly CatalogContext _db;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IAppLogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient maxio, CatalogContext db, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, IAppLogger<BillingService> logger)
    {
        _maxio = maxio;
        _db = db;
        _brands = brands;
        _users = users;
        _logger = logger;
    }

    // ------------------------------------------------------------------ plans

    public async Task<PlanListDto> ListPlansAsync(CancellationToken ct)
    {
        using var budget = Bounded(ct);
        return await Guard(() => ReadOfferedPlans(budget.Token));
    }

    private async Task<PlanListDto> ReadOfferedPlans(CancellationToken ct)
    {
        var brands = await _brands.ListAsync(ct);
        var plans = new List<PlanDto>();
        var truncated = false;
        foreach (var brand in brands)
        {
            var page = 1;
            while (true)
            {
                IReadOnlyList<M.ProductResponse> items;
                try
                {
                    items = await _maxio.ProductFamilies.ListProductsForProductFamily(
                        new R.ProductFamilies.ListProductsForProductFamilyRequest
                        {
                            ProductFamilyId = FamilyRef(brand.Id),
                            Page = page,
                            PerPage = 200
                        }, cancellationToken: ct);
                }
                catch (ApiException<ListProductsForProductFamilyError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    break; // the brand has no family yet: no plans
                }

                foreach (var p in items.Select(i => i.Product).Where(p => p != null && p.ArchivedAt == null && p.Id != null && p.Handle != null))
                {
                    plans.Add(new PlanDto(p!.Id!.Value, p.Handle!, p.Name ?? p.Handle!, (p.PriceInCents ?? 0) / 100m,
                        p.Interval, p.IntervalUnit?.Value, brand.Id, brand.Brand));
                }

                if (items.Count < 200) break;
                if (++page > MAX_PAGES) { truncated = true; break; }
            }
        }
        return new PlanListDto(plans, truncated);
    }

    // -------------------------------------------------------------- subscribe

    public async Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(string identity, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
        planHandle = planHandle.Trim();
        using var budget = Bounded(ct);
        var token = budget.Token;
        return await Guard(async () =>
        {
            var offered = await ReadOfferedPlans(token);
            if (offered.Plans.All(p => p.Handle != planHandle))
                throw new BillingException(422, $"'{planHandle}' is not a plan that can be subscribed to.");

            var site = await _maxio.Sites.ReadSite(cancellationToken: token);
            var method = site.Site.RelationshipInvoicingEnabled == true ? E.CollectionMethod.Remittance : E.CollectionMethod.Invoice;

            var customerId = await EnsureCustomer(identity, token);

            var key = $"subscribe:{identity.ToLowerInvariant()}:{planHandle}";
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var existing = await _db.BillingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, token);
                if (existing?.Result != null)
                {
                    var live = await TryReadRecorded(existing.Result, token);
                    if (live != null) return (await ToDto(live, token), false);
                    await ReleaseClaim(key); // the earlier subscription ended: a new one is a new intent
                    continue;
                }

                var claim = new BillingClaim { Key = key, Reference = $"eshop-{Guid.NewGuid():N}" };
                if (!await TryClaim(claim, token))
                {
                    var recorded = await WaitForResult(key, token);
                    if (recorded == null) continue; // the first request released its claim: try again ourselves
                    var sub = await TryReadRecorded(recorded, token)
                              ?? throw new BillingException(409, "The subscription for this plan has ended; try again.");
                    return (await ToDto(sub, token), false);
                }

                M.Subscription created;
                try
                {
                    created = (await _maxio.Subscriptions.CreateSubscription(new R.Subscriptions.CreateSubscriptionOperationRequest
                    {
                        Body = new M.CreateSubscriptionRequest
                        {
                            Subscription = new M.CreateSubscription
                            {
                                ProductHandle = planHandle,
                                CustomerId = customerId,
                                PaymentCollectionMethod = method,
                                Reference = claim.Reference
                            }
                        }
                    }, cancellationToken: token)).Subscription!;
                }
                catch (SdkConnectionException)
                {
                    // Unknown outcome: the write may have landed. Settle it by the reference we sent.
                    var found = await FindByReference(claim.Reference, token);
                    if (found?.Id == null)
                    {
                        await ReleaseClaim(key);
                        throw new BillingException(504, "Maxio did not answer and the subscription was not created; please try again.");
                    }
                    created = found;
                }
                catch
                {
                    await ReleaseClaim(key);
                    throw;
                }

                await CompleteClaim(key, created.Id!.Value.ToString(CultureInfo.InvariantCulture));
                _logger.LogInformation("Maxio subscription {Id} created for {Identity} on {Plan}", created.Id!, identity, planHandle);
                return (await ToDto(created, token), true);
            }
            throw new BillingException(409, "Could not complete the subscription; please try again.");
        });
    }

    private async Task<int> EnsureCustomer(string identity, CancellationToken ct)
    {
        var existing = await FindCustomer(identity, ct);
        if (existing != null) return existing.Value;

        var key = $"customer:{identity.ToLowerInvariant()}";
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var claim = new BillingClaim { Key = key, Reference = identity };
            if (!await TryClaim(claim, ct))
            {
                var recorded = await WaitForResult(key, ct);
                if (recorded != null) return int.Parse(recorded, CultureInfo.InvariantCulture);
                continue;
            }
            try
            {
                var user = await _users.FindByNameAsync(identity);
                var email = !string.IsNullOrWhiteSpace(user?.Email) ? user!.Email! : identity;
                var local = email.Split('@')[0];
                int id;
                try
                {
                    var resp = await _maxio.Customers.CreateCustomer(new R.Customers.CreateCustomerOperationRequest
                    {
                        Body = new M.CreateCustomerRequest
                        {
                            Customer = new M.CreateCustomer { FirstName = local, LastName = "Shopper", Email = email, Reference = identity }
                        }
                    }, cancellationToken: ct);
                    id = resp.Customer.Id!.Value;
                }
                catch (Exception ex) when (ex is ApiException<CreateCustomerError> || ex is SdkConnectionException)
                {
                    // The customer may already exist (earlier attempt / other instance / unknown outcome).
                    var again = await FindCustomer(identity, ct);
                    if (again == null) throw;
                    id = again.Value;
                }
                await CompleteClaim(key, id.ToString(CultureInfo.InvariantCulture));
                return id;
            }
            catch
            {
                await ReleaseClaim(key);
                throw;
            }
        }
        throw new BillingException(409, "Could not create the billing customer; please try again.");
    }

    private async Task<int?> FindCustomer(string identity, CancellationToken ct)
    {
        try
        {
            var r = await _maxio.Customers.ReadCustomerByReference(new R.Customers.ReadCustomerByReferenceRequest { Reference = identity }, cancellationToken: ct);
            return r.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<M.Subscription?> FindByReference(string reference, CancellationToken ct)
    {
        try
        {
            return (await _maxio.Subscriptions.FindSubscription(new R.Subscriptions.FindSubscriptionRequest { Reference = reference }, cancellationToken: ct)).Subscription;
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (SdkConnectionException)
        {
            return null;
        }
    }

    private async Task<M.Subscription?> TryReadRecorded(string recorded, CancellationToken ct)
    {
        if (!int.TryParse(recorded, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)) return null;
        try
        {
            var sub = (await _maxio.Subscriptions.ReadSubscription(new R.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription;
            if (sub == null || sub.State == E.SubscriptionState.Canceled || sub.State == E.SubscriptionState.Expired) return null;
            return sub;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    // ------------------------------------------------------------ read / state

    public async Task<SubscriptionDto> GetSubscriptionAsync(string identity, int id, CancellationToken ct)
    {
        using var budget = Bounded(ct);
        return await Guard(async () => await ToDto(await ReadOwned(identity, id, budget.Token), budget.Token));
    }

    public async Task<SubscriptionDto> PauseAsync(string identity, int id, CancellationToken ct)
    {
        using var budget = Bounded(ct);
        var token = budget.Token;
        return await Guard(async () =>
        {
            var sub = await ReadOwned(identity, id, token);
            if (sub.State != E.SubscriptionState.Active && sub.State != E.SubscriptionState.Trialing)
                throw new BillingException(409, $"Only an active or trialing subscription can be paused (this one is {sub.State?.Value}).");
            var soon = DateTimeOffset.UtcNow.AddHours(24);
            if ((sub.NextAssessmentAt ?? sub.CurrentPeriodEndsAt) is { } next && next <= soon)
                throw new BillingException(409, "A subscription cannot be paused within 24 hours of its next renewal.");
            var after = await Settle(() => _maxio.SubscriptionStatus.PauseSubscription(
                new R.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: token),
                id, s => s.State == E.SubscriptionState.OnHold, token);
            return await ToDto(after, token);
        });
    }

    public async Task<SubscriptionDto> ResumeAsync(string identity, int id, CancellationToken ct)
    {
        using var budget = Bounded(ct);
        var token = budget.Token;
        return await Guard(async () =>
        {
            var sub = await ReadOwned(identity, id, token);
            if (sub.State != E.SubscriptionState.OnHold)
                throw new BillingException(409, $"Only a paused (on hold) subscription can be resumed (this one is {sub.State?.Value}).");
            var after = await Settle(() => _maxio.SubscriptionStatus.ResumeSubscription(
                new R.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: token),
                id, s => s.State != E.SubscriptionState.OnHold, token);
            return await ToDto(after, token);
        });
    }

    public async Task<SubscriptionDto> CancelAsync(string identity, int id, CancellationToken ct)
    {
        using var budget = Bounded(ct);
        var token = budget.Token;
        return await Guard(async () =>
        {
            var sub = await ReadOwned(identity, id, token);
            if (sub.State == E.SubscriptionState.Canceled)
                throw new BillingException(409, "This subscription is already cancelled.");
            var after = await Settle(() => _maxio.SubscriptionStatus.CancelSubscription(
                new R.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: token),
                id, s => s.State == E.SubscriptionState.Canceled, token);
            return await ToDto(after, token);
        });
    }

    public async Task<SubscriptionDto> RestartAsync(string identity, int id, CancellationToken ct)
    {
        using var budget = Bounded(ct);
        var token = budget.Token;
        return await Guard(async () =>
        {
            var sub = await ReadOwned(identity, id, token);
            if (sub.State != E.SubscriptionState.Canceled)
                throw new BillingException(409, $"Only a cancelled subscription can be restarted (this one is {sub.State?.Value}).");
            var after = await Settle(() => _maxio.SubscriptionStatus.ReactivateSubscription(
                new R.SubscriptionStatus.ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new M.ReactivateSubscriptionRequest { Resume = true, PreserveBalance = true }
                }, cancellationToken: token),
                id, s => s.State != E.SubscriptionState.Canceled, token);
            return await ToDto(after, token);
        });
    }

    // ----------------------------------------------------------------- switch

    public async Task<SubscriptionDto> SwitchAsync(string identity, int id, string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
        planHandle = planHandle.Trim();
        using var budget = Bounded(ct);
        var token = budget.Token;
        return await Guard(async () =>
        {
            var sub = await ReadOwned(identity, id, token);
            var offered = await ReadOfferedPlans(token);
            if (offered.Plans.All(p => p.Handle != planHandle))
                throw new BillingException(422, $"'{planHandle}' is not a plan that can be subscribed to.");
            if (sub.Product?.Handle == planHandle)
                throw new BillingException(409, "The subscription is already on that plan.");

            // Migration is only accepted for active/trialing subscriptions; every other state
            // (cancelled included) changes plan in place, so a later restart bills the NEW plan.
            if (sub.State == E.SubscriptionState.Active || sub.State == E.SubscriptionState.Trialing)
                await Settle(() => _maxio.SubscriptionProducts.MigrateSubscriptionProduct(
                    new R.SubscriptionProducts.MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new M.SubscriptionProductMigrationRequest
                        {
                            Migration = new M.SubscriptionProductMigration { ProductHandle = planHandle }
                        }
                    }, cancellationToken: token), id, s => s.Product?.Handle == planHandle, token);
            else
                await Settle(() => _maxio.Subscriptions.UpdateSubscription(
                    new R.Subscriptions.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new M.UpdateSubscriptionRequest { Subscription = new M.UpdateSubscription { ProductHandle = planHandle } }
                    }, cancellationToken: token), id, s => s.Product?.Handle == planHandle, token);

            var after = await ReadSub(id, token);
            if (after.Product?.Handle != planHandle)
                throw new BillingException(502, "Maxio accepted the request but the subscription is not on the new plan.");
            return await ToDto(after, token);
        });
    }

    // ------------------------------------------------------------------ usage

    public async Task<UsageDto> UsageAsync(string identity, int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required and must be YYYY-MM-DD.");
        using var budget = Bounded(ct);
        var token = budget.Token;
        return await Guard(async () =>
        {
            var sub = await ReadOwned(identity, id, token);
            var offset = sub.CreatedAt?.Offset ?? TimeSpan.Zero;
            var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), offset);
            var until = since.AddDays(1); // until_date is a midnight: ask to the next midnight, then filter

            var comps = await _maxio.SubscriptionComponents.ListSubscriptionComponents(
                new R.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: token);
            var result = new List<UsageComponentDto>();
            var truncated = false;
            foreach (var c in comps.Select(x => x.Component).Where(c => c?.ComponentId != null && c.Kind == E.ComponentKind.MeteredComponent))
            {
                var entries = new List<UsageEntryDto>();
                var page = 1;
                while (true)
                {
                    var usages = await _maxio.SubscriptionComponents.ListUsages(new R.SubscriptionComponents.ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = c!.ComponentId!.Value,
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = 200
                    }, cancellationToken: token);
                    foreach (var u in usages.Select(x => x.Usage).Where(u => u != null))
                    {
                        var at = u!.CreatedAt;
                        if (at == null || DateOnly.FromDateTime(at.Value.DateTime) != day) continue;
                        entries.Add(new UsageEntryDto(u.Id, QuantityText(u), u.Memo, at));
                    }
                    if (usages.Count < 200) break;
                    if (++page > MAX_PAGES) { truncated = true; break; }
                }
                var total = entries.Sum(e => decimal.TryParse(e.Quantity, NumberStyles.Any, CultureInfo.InvariantCulture, out var q) ? q : 0m);
                result.Add(new UsageComponentDto(c!.ComponentId!.Value, c.ComponentHandle, c.Name, c.UnitName, entries, total));
            }
            return new UsageDto(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, truncated);
        });
    }

    private static string? QuantityText(M.Usage u)
    {
        var q = u.AdditionalProperties.TryGetElement("quantity", out var el) ? el : (System.Text.Json.JsonElement?)null;
        return q?.ToString();
    }

    // ------------------------------------------------------------------ admin

    public async Task<AdminPlanDto> CreatePlanAsync(string? name, decimal? price, string? brand, int? brandId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (price == null || price <= 0) throw new BillingException(400, "price must be greater than zero.");
        if (decimal.Round(price.Value, 2) != price.Value) throw new BillingException(400, "price may have at most two decimals.");
        if (brandId == null && string.IsNullOrWhiteSpace(brand)) throw new BillingException(400, "brand is required.");
        name = name.Trim();
        using var budget = Bounded(ct);
        var token = budget.Token;
        return await Guard(async () =>
        {
            var brands = await _brands.ListAsync(token);
            var match = brandId != null
                ? brands.FirstOrDefault(b => b.Id == brandId)
                : brands.FirstOrDefault(b => string.Equals(b.Brand, brand!.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match == null) throw new BillingException(422, "brand is not one of the brands in the catalog.");

            await EnsureFamily(match, token);

            if (await FindPlanByName(match.Id, name, token) != null)
                throw new BillingException(409, $"A plan named '{name}' already exists for brand {match.Brand}.");

            var key = $"plan:{match.Id}:{name.ToLowerInvariant()}";
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var claim = new BillingClaim { Key = key, Reference = name };
                if (!await TryClaim(claim, token))
                {
                    var recorded = await WaitForResult(key, token);
                    if (recorded != null)
                    {
                        var existing = await FindPlanByName(match.Id, name, token);
                        if (existing != null) return ToAdminPlan(existing, match);
                    }
                    continue;
                }
                try
                {
                    M.Product created;
                    try
                    {
                        created = (await _maxio.Products.CreateProduct(new R.Products.CreateProductRequest
                        {
                            ProductFamilyId = FamilyRef(match.Id),
                            Body = new M.CreateOrUpdateProductRequest
                            {
                                Product = new M.CreateOrUpdateProduct
                                {
                                    Name = name,
                                    Description = name,
                                    PriceInCents = (long)(price.Value * 100m),
                                    Interval = 1,
                                    IntervalUnit = E.IntervalUnit.Month,
                                    RequireCreditCard = false
                                }
                            }
                        }, cancellationToken: token)).Product!;
                    }
                    catch (SdkConnectionException)
                    {
                        created = await FindPlanByName(match.Id, name, token)
                                  ?? throw new BillingException(504, "Maxio did not answer and the plan was not created; please try again.");
                    }
                    if (string.IsNullOrEmpty(created.Handle))
                        created = (await _maxio.Products.ReadProduct(new R.Products.ReadProductRequest { ProductId = created.Id!.Value }, cancellationToken: token)).Product!;
                    await CompleteClaim(key, created.Id!.Value.ToString(CultureInfo.InvariantCulture));
                    // The claim only guards the in-flight create; a plan is unique by name afterwards.
                    await ReleaseClaim(key);
                    return ToAdminPlan(created, match);
                }
                catch
                {
                    await ReleaseClaim(key);
                    throw;
                }
            }
            throw new BillingException(409, "Could not create the plan; please try again.");
        });
    }

    private static AdminPlanDto ToAdminPlan(M.Product p, CatalogBrand b) =>
        new(p.Id!.Value, p.Handle ?? "", p.Name ?? "", (p.PriceInCents ?? 0) / 100m, b.Id, b.Brand);

    private async Task<M.Product?> FindPlanByName(int brandId, string name, CancellationToken ct)
    {
        try
        {
            var items = await _maxio.ProductFamilies.ListProductsForProductFamily(new R.ProductFamilies.ListProductsForProductFamilyRequest
            { ProductFamilyId = FamilyRef(brandId), PerPage = 200 }, cancellationToken: ct);
            return items.Select(i => i.Product).FirstOrDefault(p => p?.Id != null && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        }
        catch (ApiException<ListProductsForProductFamilyError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task EnsureFamily(CatalogBrand brand, CancellationToken ct)
    {
        var handle = FAMILY_PREFIX + brand.Id;
        if (await FamilyExists(handle, ct)) return;
        try
        {
            await _maxio.ProductFamilies.CreateProductFamily(new R.ProductFamilies.CreateProductFamilyOperationRequest
            {
                Body = new M.CreateProductFamilyRequest { ProductFamily = new M.CreateProductFamily { Name = brand.Brand, Handle = handle } }
            }, cancellationToken: ct);
        }
        catch (Exception ex) when (ex is ApiException<CreateProductFamilyError> || ex is SdkConnectionException)
        {
            // Handle already taken (another request / instance) or unknown outcome: the family is what we want.
            if (!await FamilyExists(handle, ct)) throw;
        }
    }

    private async Task<bool> FamilyExists(string handle, CancellationToken ct)
    {
        var families = await _maxio.ProductFamilies.ListProductFamilies(new R.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct);
        return families.Any(f => f.ProductFamily?.Handle == handle);
    }

    public async Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3) throw new BillingException(400, "currency must be a 3-letter code.");
        if (price == null || price <= 0) throw new BillingException(400, "price must be greater than zero.");
        if (decimal.Round(price.Value, 2) != price.Value) throw new BillingException(400, "price may have at most two decimals.");
        currency = currency.Trim().ToUpperInvariant();
        using var budget = Bounded(ct);
        var token = budget.Token;
        return await Guard(async () =>
        {
            M.Product product;
            try
            {
                product = (await _maxio.Products.ReadProduct(new R.Products.ReadProductRequest { ProductId = planId }, cancellationToken: token)).Product!;
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                throw new BillingException(404, "Plan not found.");
            }
            if (product.ArchivedAt != null || product.ProductFamily?.Handle?.StartsWith(FAMILY_PREFIX, StringComparison.Ordinal) != true)
                throw new BillingException(404, "Plan not found.");
            if ((product.TrialPriceInCents ?? 0) != 0 || (product.InitialChargeInCents ?? 0) != 0)
                throw new BillingException(409, "Plans with a trial or initial charge cannot be priced in another currency.");
            if (product.DefaultProductPricePointId == null)
                throw new BillingException(409, "The plan has no default price point.");

            var site = (await _maxio.Sites.ReadSite(cancellationToken: token)).Site;
            if (site.NonPrimaryCurrencies?.Contains(currency, StringComparer.OrdinalIgnoreCase) != true)
                throw new BillingException(422, $"{currency} is not a currency enabled on the billing site" +
                    (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase) ? " (it is the primary currency; plan price is already in it)." : "."));

            var pricePointId = product.DefaultProductPricePointId.Value;
            var current = await ReadCurrencyPrice(planId, pricePointId, currency, token);
            try
            {
                if (current == null)
                {
                    await _maxio.ProductPricePoints.CreateProductCurrencyPrices(new R.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new M.CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = [new M.CreateProductCurrencyPrice { Currency = currency, Price = (int)Math.Round(price.Value, MidpointRounding.ToZero), Role = E.CurrencyPriceRole.Baseline }]
                        }
                    }, cancellationToken: token);
                    current = await ReadCurrencyPrice(planId, pricePointId, currency, token);
                }
                if (current?.Id != null && (decimal?)current.Price != price)
                {
                    await _maxio.ProductPricePoints.UpdateProductCurrencyPrices(new R.ProductPricePoints.UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new M.UpdateCurrencyPricesRequest { CurrencyPrices = [new M.UpdateCurrencyPrice { Id = current.Id.Value, Price = (double)price.Value }] }
                    }, cancellationToken: token);
                }
            }
            catch (SdkConnectionException) { /* unknown outcome: settled by the read-back below */ }

            var final = await ReadCurrencyPrice(planId, pricePointId, currency, token);
            if (final == null || (decimal?)final.Price != price)
                throw new BillingException(502, "Maxio did not store the requested currency price.");
            return new CurrencyPriceDto(planId, currency, price.Value);
        });
    }

    private async Task<M.CurrencyPrice?> ReadCurrencyPrice(int productId, int pricePointId, string currency, CancellationToken ct)
    {
        var pp = (await _maxio.ProductPricePoints.ReadProductPricePoint(new R.ProductPricePoints.ReadProductPricePointRequest
        { ProductId = productId, PricePointId = pricePointId, CurrencyPrices = true }, cancellationToken: ct)).PricePoint;
        return pp.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<NextBillingDateDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required and must be a real calendar date, YYYY-MM-DD.");
        using var budget = Bounded(ct);
        var token = budget.Token;
        return await Guard(async () =>
        {
            var sub = await ReadSub(id, token);
            if (sub.State != E.SubscriptionState.Active && sub.State != E.SubscriptionState.Trialing)
                throw new BillingException(409, $"Only an active or trialing subscription is billed on a date (this one is {sub.State?.Value}).");
            var offset = sub.CurrentPeriodEndsAt?.Offset ?? sub.CreatedAt?.Offset ?? TimeSpan.Zero;
            var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
            if (at <= DateTimeOffset.UtcNow) throw new BillingException(422, "date must be in the future.");

            try
            {
                await _maxio.Subscriptions.UpdateSubscription(new R.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new M.UpdateSubscriptionRequest { Subscription = new M.UpdateSubscription { NextBillingAt = at } }
                }, cancellationToken: token);
            }
            catch (SdkConnectionException) { /* unknown outcome: settled by the read-back below */ }

            var after = await ReadSub(id, token);
            bool Is(DateTimeOffset? v) => v != null && DateOnly.FromDateTime(v.Value.DateTime) == day;
            if (!Is(after.CurrentPeriodEndsAt) || !Is(after.NextAssessmentAt))
                throw new BillingException(502, "Maxio did not move the next billing date to the requested day.");
            _logger.LogInformation("Next billing date of subscription {Id} set to {Date}", id, day.ToString("yyyy-MM-dd"));
            return new NextBillingDateDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), after.State?.Value ?? "");
        });
    }

    // ---------------------------------------------------------------- helpers

    private static string FamilyRef(int brandId) => $"handle:{FAMILY_PREFIX}{brandId}";

    private async Task<M.Subscription> ReadSub(int id, CancellationToken ct)
    {
        try
        {
            return (await _maxio.Subscriptions.ReadSubscription(new R.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription
                   ?? throw new BillingException(404, "Subscription not found.");
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new BillingException(404, "Subscription not found.");
        }
    }

    /// <summary>Reads a subscription and requires that it belongs to the caller; otherwise the same 404.</summary>
    private async Task<M.Subscription> ReadOwned(string identity, int id, CancellationToken ct)
    {
        var sub = await ReadSub(id, ct);
        if (!string.Equals(sub.Customer?.Reference, identity, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(404, "Subscription not found.");
        return sub;
    }

    /// <summary>
    /// Runs a write. When the connection fails after Maxio may have acted, re-reads the subscription
    /// and treats the write as done only if it shows the expected result.
    /// </summary>
    private async Task<M.Subscription> Settle(Func<Task<M.SubscriptionResponse>> write, int id, Func<M.Subscription, bool> done, CancellationToken ct)
    {
        try
        {
            return (await write()).Subscription ?? await ReadSub(id, ct);
        }
        catch (SdkConnectionException)
        {
            var now = await ReadSub(id, ct);
            if (done(now)) return now;
            throw new BillingException(504, "Maxio did not answer and the change was not made; please try again.");
        }
    }

    private async Task<SubscriptionDto> ToDto(M.Subscription sub, CancellationToken ct)
    {
        bool paid = false, unknown = false;
        if (sub.BalanceInCents == null) unknown = true;
        else if (sub.BalanceInCents == 0)
        {
            var page = 1;
            paid = true;
            while (true)
            {
                var invoices = (await _maxio.Invoices.ListInvoices(new R.Invoices.ListInvoicesRequest
                {
                    SubscriptionId = sub.Id,
                    Status = E.InvoiceStatus.Open,
                    Page = page,
                    PerPage = 200
                }, cancellationToken: ct)).Invoices;
                if (invoices.Any(i => i.SubscriptionId == sub.Id && DueAmount(i) > 0)) { paid = false; break; }
                if (invoices.Count < 200) break;
                if (++page > 10) { paid = false; unknown = true; break; }
            }
        }
        return new SubscriptionDto(sub.Id!.Value, sub.Product?.Handle, sub.Product?.Name, sub.State?.Value, sub.BalanceInCents,
            paid, unknown, sub.NextAssessmentAt, sub.CurrentPeriodEndsAt, sub.CanceledAt);
    }

    private static decimal DueAmount(M.Invoice i) =>
        decimal.TryParse(i.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var d) ? d : 0m;

    private static CancellationTokenSource Bounded(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return cts;
    }

    // --- claims (insert-or-fail rows in the catalog database)

    private async Task<bool> TryClaim(BillingClaim claim, CancellationToken ct)
    {
        _db.BillingClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException || ex is InvalidOperationException || ex is ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            if (await _db.BillingClaims.AsNoTracking().AnyAsync(c => c.Key == claim.Key, ct)) return false;
            throw;
        }
    }

    private async Task<string?> WaitForResult(string key, CancellationToken ct)
    {
        while (true)
        {
            var row = await _db.BillingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
            if (row == null) return null;      // released: the caller proceeds itself
            if (row.Result != null) return row.Result;
            await Task.Delay(250, ct);
        }
    }

    private async Task CompleteClaim(string key, string result)
    {
        var row = await _db.BillingClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (row == null) return;
        row.Result = result;
        await _db.SaveChangesAsync();
    }

    private async Task ReleaseClaim(string key)
    {
        var row = await _db.BillingClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (row == null) return;
        _db.BillingClaims.Remove(row);
        await _db.SaveChangesAsync();
    }

    // --- error translation

    private async Task<T> Guard<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (BillingException) { throw; }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            var detail = DescribeError(ex);
            _logger.LogWarning("Maxio answered {Status}: {Detail}", status, detail);
            // OUR credentials or quota: not the caller's problem.
            if (status is 401 or 403) throw new BillingException(502, "The billing system is unavailable.", ex);
            if (status == 429) throw new BillingException(503, "The billing system is busy; try again shortly.", ex);
            if (ex is ResponseDeserializationException) throw new BillingException(502, "The billing system returned a response that could not be processed.", ex);
            if (status == 404) throw new BillingException(404, "Not found in the billing system.", ex);
            if (status is 409 or 422) throw new BillingException(status, detail, ex);
            if (status is >= 400 and < 500) throw new BillingException(400, detail, ex);
            throw new BillingException(502, "The billing system failed to process the request.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw new BillingException(504, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new BillingException(502, "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw new BillingException(502, "The billing system is unavailable.", ex);
        }
        catch (OperationCanceledException ex) when (ex is not TaskCanceledException || true)
        {
            throw new BillingException(504, "The request took too long.", ex);
        }
    }

    private static string DescribeError(ApiException ex)
    {
        static string Join(IEnumerable<string>? errors) => string.Join("; ", errors ?? []);
        string? text = ex switch
        {
            ApiException<CreateSubscriptionError> e => ErrorList(e.Error.TryGetErrorListResponse1(out var b) ? b : null),
            ApiException<UpdateSubscriptionError> e => ErrorList(e.Error.TryGetErrorListResponse1(out var b) ? b : null),
            ApiException<MigrateSubscriptionProductError> e => ErrorList(e.Error.TryGetErrorListResponse1(out var b) ? b : null),
            ApiException<ReactivateSubscriptionError> e => ErrorList(e.Error.TryGetErrorListResponse1(out var b) ? b : null),
            ApiException<PauseSubscriptionError> e => ErrorList(e.Error.TryGetErrorListResponse1(out var b) ? b : null),
            ApiException<ResumeSubscriptionError> e => ErrorList(e.Error.TryGetErrorListResponse1(out var b) ? b : null),
            ApiException<CreateProductError> e => ErrorList(e.Error.TryGetErrorListResponse1(out var b) ? b : null),
            ApiException<CreateProductFamilyError> e => ErrorList(e.Error.TryGetErrorListResponse1(out var b) ? b : null),
            ApiException<CreateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var b) ? Join(b.Errors?.Select(kv => kv.Key + ": " + kv.Value.ToString())) : null,
            ApiException<UpdateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var b) ? Join(b.Errors?.Select(kv => kv.Key + ": " + kv.Value.ToString())) : null,
            ApiException<RawError> e => Trim(e.Error.ReadAsString()),
            _ => null
        };
        return string.IsNullOrWhiteSpace(text) ? $"The billing system rejected the request (HTTP {(int)ex.StatusCode})." : text!;

        static string? ErrorList(M.ErrorListResponse1? b) => b == null ? null : string.Join("; ", b.Errors);
        static string Trim(string s) => s.Length > 300 ? s[..300] : s;
    }
}
