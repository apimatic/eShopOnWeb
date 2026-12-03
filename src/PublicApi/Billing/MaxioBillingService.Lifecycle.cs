using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public partial class MaxioBillingService
{
    // ------------------------------------------------------------------ pause / resume / cancel / restart

    public Task<SubscriptionDto> PauseAsync(string userName, int id, CancellationToken ct) =>
        ChangeStateAsync(userName, id, "pause", ct,
            s => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing,
            "Only an active subscription can be paused.",
            s => s.State == SubscriptionState.OnHold,
            token => _client.SubscriptionStatus.PauseSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: token),
            ex => ex is ApiException<MaxioAdvancedBilling.Errors.PauseSubscriptionError> p && p.Error.TryGetErrorListResponse1(out var b)
                ? SdkErrors.Join(b.Errors) : null);

    public Task<SubscriptionDto> ResumeAsync(string userName, int id, CancellationToken ct) =>
        ChangeStateAsync(userName, id, "resume", ct,
            s => s.State == SubscriptionState.OnHold,
            "Only a paused subscription can be resumed.",
            s => s.State != SubscriptionState.OnHold,
            token => _client.SubscriptionStatus.ResumeSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: token),
            ex => ex is ApiException<MaxioAdvancedBilling.Errors.ResumeSubscriptionError> p && p.Error.TryGetErrorListResponse1(out var b)
                ? SdkErrors.Join(b.Errors) : null);

    public Task<SubscriptionDto> CancelAsync(string userName, int id, CancellationToken ct) =>
        ChangeStateAsync(userName, id, "cancel", ct,
            s => s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired,
            "The subscription is already cancelled.",
            s => s.State == SubscriptionState.Canceled,
            token => _client.SubscriptionStatus.CancelSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: token),
            ex => ex is ApiException<MaxioAdvancedBilling.Errors.CancelSubscriptionError> p
                && p.Error.TryGetCancelSubscriptionErrorResponse(out var b) && b.TryGetErrorListResponse1(out var l)
                ? SdkErrors.Join(l.Errors) : null);

    public Task<SubscriptionDto> RestartAsync(string userName, int id, CancellationToken ct) =>
        ChangeStateAsync(userName, id, "restart", ct,
            s => s.State == SubscriptionState.Canceled,
            "Only a cancelled subscription can be restarted.",
            s => s.State != SubscriptionState.Canceled,
            token => _client.SubscriptionStatus.ReactivateSubscription(
                new MaxioAdvancedBilling.Requests.SubscriptionStatus.ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    // Money owed at cancellation stays owed after the restart.
                    Body = new ReactivateSubscriptionRequest { PreserveBalance = true },
                }, cancellationToken: token),
            ex => ex is ApiException<MaxioAdvancedBilling.Errors.ReactivateSubscriptionError> p && p.Error.TryGetErrorListResponse1(out var b)
                ? SdkErrors.Join(b.Errors) : null);

    private Task<SubscriptionDto> ChangeStateAsync(string userName, int id, string op, CancellationToken ct,
        Func<MaxioAdvancedBilling.Models.Subscription, bool> allowed, string refusal,
        Func<MaxioAdvancedBilling.Models.Subscription, bool> applied,
        Func<CancellationToken, Task> send, Func<ApiException, string?> detail) => Guard(async () =>
    {
        var owner = await RequireOwnedAsync(userName, id);
        var current = await ReadSubscriptionAsync(id, ct);
        if (!allowed(current))
        {
            // The same request repeated right after it was applied answers with the same result.
            if (applied(current) && owner.Epoch > 0 && await _claims.ReadSettledAsync($"{op}:{id}:{owner.Epoch - 1}", ct) is not null)
                return ToDto(current);
            throw new BillingException(409, refusal);
        }

        var outcome = await _claims.RunAsync($"{op}:{id}:{owner.Epoch}", async token =>
        {
            try
            {
                await send(token);
            }
            catch (ApiException ex)
            {
                // A resent write that meets its own result is refused with 422: the change is in place.
                if (!((int)ex.StatusCode == 422 && applied(await ReadSubscriptionAsync(id, token))))
                    throw SdkErrors.FromApi(ex, detail(ex));
            }
            catch (SdkConnectionException)
            {
                // The write may have landed: re-read, and settle from what Maxio holds.
                MaxioAdvancedBilling.Models.Subscription reread;
                try { reread = await ReadSubscriptionAsync(id, token); }
                catch (BillingException) { return null; }
                if (!applied(reread))
                    throw new BillingException(502, "The billing system did not confirm the change; nothing was changed.");
            }

            await BumpEpochAsync(id, token);
            return id.ToString(CultureInfo.InvariantCulture);
        }, ct);

        RequireResult(outcome);
        return ToDto(await ReadSubscriptionAsync(id, ct));
    });

    private async Task BumpEpochAsync(int id, CancellationToken ct)
    {
        var row = await _db.MaxioSubscriptionOwners.FirstOrDefaultAsync(o => o.SubscriptionId == id, ct);
        if (row is null) return;
        row.Epoch++;
        await _db.SaveChangesAsync(ct);
    }

    // ------------------------------------------------------------------ switch plan

    public Task<SubscriptionDto> SwitchAsync(string userName, int id, string? planHandle, CancellationToken ct) => Guard(async () =>
    {
        var owner = await RequireOwnedAsync(userName, id);
        var plan = await RequirePlanAsync(planHandle, ct);
        var current = await ReadSubscriptionAsync(id, ct);
        if (current.Product?.Handle == plan.Handle) return ToDto(current);

        var outcome = await _claims.RunAsync($"switch:{id}:{plan.Handle}:{owner.Epoch}", async token =>
        {
            var live = await ReadSubscriptionAsync(id, token);
            try
            {
                if (live.State == SubscriptionState.Active || live.State == SubscriptionState.Trialing)
                {
                    await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = id,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle, PreservePeriod = true },
                            },
                        }, cancellationToken: token);
                }
                else
                {
                    await _client.Subscriptions.UpdateSubscription(
                        new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = id,
                            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } },
                        }, cancellationToken: token);
                }
            }
            catch (ApiException<MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError> ex)
            {
                throw SdkErrors.FromApi(ex, ex.Error.TryGetErrorListResponse1(out var b) ? SdkErrors.Join(b.Errors) : null);
            }
            catch (ApiException<MaxioAdvancedBilling.Errors.UpdateSubscriptionError> ex)
            {
                throw SdkErrors.FromApi(ex, ex.Error.TryGetErrorListResponse1(out var b) ? SdkErrors.Join(b.Errors) : null);
            }
            catch (ApiException ex)
            {
                throw SdkErrors.FromApi(ex, null);
            }
            catch (SdkConnectionException)
            {
                // The write may have landed: re-read and match the product handle.
                MaxioAdvancedBilling.Models.Subscription reread;
                try { reread = await ReadSubscriptionAsync(id, token); }
                catch (BillingException) { return null; }
                if (reread.Product?.Handle != plan.Handle)
                    throw new BillingException(502, "The billing system did not confirm the switch; the plan was not changed.");
            }

            var after = await ReadSubscriptionAsync(id, token);
            if (after.Product?.Handle != plan.Handle)
                throw new BillingException(409, "The billing system accepted the request but the subscription is still on its old plan.");
            var row = await _db.MaxioSubscriptionOwners.FirstOrDefaultAsync(o => o.SubscriptionId == id, token);
            if (row is not null)
            {
                row.PlanHandle = plan.Handle;
                row.Epoch++;
                await _db.SaveChangesAsync(token);
            }
            return id.ToString(CultureInfo.InvariantCulture);
        }, ct);

        RequireResult(outcome);
        return ToDto(await ReadSubscriptionAsync(id, ct));
    });

    // ------------------------------------------------------------------ usage

    public Task<UsageResult> UsageAsync(string userName, int id, string? date, CancellationToken ct) => Guard(async () =>
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a real calendar date written YYYY-MM-DD.");
        await RequireOwnedAsync(userName, id);
        var subscription = await ReadSubscriptionAsync(id, ct);
        // A day is a day in the billing site's own time zone, which is the offset the subscription's timestamps carry.
        var siteOffset = subscription.CurrentPeriodStartedAt?.Offset ?? subscription.NextAssessmentAt?.Offset ?? TimeSpan.Zero;

        IReadOnlyList<SubscriptionComponentResponse> components;
        try
        {
            components = await _client.SubscriptionComponents.ListSubscriptionComponents(
                new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id },
                cancellationToken: ct);
        }
        catch (ApiException ex) { throw SdkErrors.FromApi(ex, null); }

        var metered = components.Select(c => c.Component)
            .Where(c => c is { ComponentId: not null, ArchivedAt: null } && c.Kind == ComponentKind.MeteredComponent)
            .ToList();

        // Both bounds are read as midnight, so ask for a day either side and keep only the requested day below.
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), siteOffset).AddDays(-1);
        var until = since.AddDays(3);
        var entries = new List<UsageEntryDto>();
        var totals = new List<UsageComponentDto>();
        var truncated = false;

        foreach (var component in metered)
        {
            decimal total = 0;
            for (var page = 1; ; page++)
            {
                if (page > MaxPages) { truncated = true; break; }
                IReadOnlyList<UsageResponse> batch;
                try
                {
                    batch = await _client.SubscriptionComponents.ListUsages(
                        new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListUsagesRequest
                        {
                            SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                            ComponentId = ComponentIdModel.Int(component!.ComponentId!.Value),
                            SinceDate = since,
                            UntilDate = until,
                            Page = page,
                            PerPage = 200,
                        }, cancellationToken: ct);
                }
                catch (ApiException ex) { throw SdkErrors.FromApi(ex, null); }

                if (batch.Count == 0) break;
                foreach (var u in batch.Select(b => b.Usage))
                {
                    if (u.CreatedAt is not { } created || DateOnly.FromDateTime(created.ToOffset(siteOffset).DateTime) != day) continue;
                    var q = QuantityOf(u.Quantity);
                    total += q;
                    entries.Add(new UsageEntryDto(u.Id, component!.ComponentId, component.Name, q.ToString(CultureInfo.InvariantCulture), u.Memo, u.CreatedAt));
                }
                if (batch.Count < 200) break;
            }
            totals.Add(new UsageComponentDto(component!.ComponentId!.Value, component.Name, component.UnitName, total));
        }

        return new UsageResult(id, day, totals, entries, truncated);
    });

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q is null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ------------------------------------------------------------------ staff: plans

    public Task<PlanDto> CreatePlanAsync(string? name, decimal? price, int? brandId, CancellationToken ct) => Guard(async () =>
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "A plan name is required.");
        if (price is null || price < 0 || price > 10_000_000m) throw new BillingException(400, "The monthly price must be zero or more.");
        if (brandId is null) throw new BillingException(400, "A brand is required.");
        var brand = await _brands.GetByIdAsync(brandId.Value, ct);
        if (brand is null) throw new BillingException(404, $"Brand {brandId} is not in the catalog.");

        var cents = (long)Math.Round(price.Value * 100m, MidpointRounding.AwayFromZero);
        var trimmed = name.Trim();
        var slug = Regex.Replace(trimmed.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        if (slug.Length == 0) throw new BillingException(400, "The plan name needs letters or digits.");
        var handle = $"plan-{brand.Id}-{slug}";
        var familyId = await GetOrCreateFamilyAsync(brand, ct);

        var outcome = await _claims.RunAsync($"plan:{brand.Id}:{slug}", async token =>
        {
            var existing = await ReadProductAsync(handle, token);
            if (existing is not null) return existing.Id!.Value.ToString(CultureInfo.InvariantCulture);
            try
            {
                var created = await _client.Products.CreateProduct(
                    new MaxioAdvancedBilling.Requests.Products.CreateProductRequest
                    {
                        ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = trimmed,
                                Description = trimmed,
                                PriceInCents = cents,
                                Interval = 1,
                                IntervalUnit = IntervalUnit.Month,
                                Handle = handle,
                                RequireCreditCard = false,
                            },
                        },
                    }, cancellationToken: token);
                return created.Product.Id!.Value.ToString(CultureInfo.InvariantCulture);
            }
            catch (Exception ex) when (ex is ApiException || ex is SdkConnectionException)
            {
                // Refused because the handle exists now, or the write may have landed: re-read by handle.
                var winner = await ReadProductAsync(handle, token);
                if (winner is not null) return winner.Id!.Value.ToString(CultureInfo.InvariantCulture);
                if (ex is ApiException<MaxioAdvancedBilling.Errors.CreateProductError> typed)
                    throw SdkErrors.FromApi(typed, typed.Error.TryGetErrorListResponse1(out var b) ? SdkErrors.Join(b.Errors) : null);
                if (ex is ApiException api) throw SdkErrors.FromApi(api, null);
                throw new BillingException(502, "The billing system did not confirm the plan.", ex);
            }
        }, ct);

        var productId = int.Parse(RequireResult(outcome), CultureInfo.InvariantCulture);
        var product = await ReadProductByIdAsync(productId, ct);
        return ToPlan(product) with { BrandId = brand.Id, Brand = brand.Brand };
    });

    private async Task<int> GetOrCreateFamilyAsync(CatalogBrand brand, CancellationToken ct)
    {
        var handle = BrandFamilyPrefix + brand.Id;
        var outcome = await _claims.RunAsync($"family:{brand.Id}", async token =>
        {
            var existing = await FindFamilyAsync(handle, token);
            if (existing is not null) return existing.Value.ToString(CultureInfo.InvariantCulture);
            try
            {
                var created = await _client.ProductFamilies.CreateProductFamily(
                    new MaxioAdvancedBilling.Requests.ProductFamilies.CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest
                        {
                            ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle },
                        },
                    }, cancellationToken: token);
                return created.ProductFamily.Id!.Value.ToString(CultureInfo.InvariantCulture);
            }
            catch (Exception ex) when (ex is ApiException || ex is SdkConnectionException)
            {
                var winner = await FindFamilyAsync(handle, token);
                if (winner is not null) return winner.Value.ToString(CultureInfo.InvariantCulture);
                if (ex is ApiException api) throw SdkErrors.FromApi(api, null);
                throw new BillingException(502, "The billing system did not confirm the brand's product family.", ex);
            }
        }, ct);
        return int.Parse(RequireResult(outcome), CultureInfo.InvariantCulture);
    }

    private async Task<int?> FindFamilyAsync(string handle, CancellationToken ct)
    {
        var families = await _client.ProductFamilies.ListProductFamilies(
            new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct);
        return families.Select(f => f.ProductFamily).FirstOrDefault(f => f.Handle == handle && f.ArchivedAt is null)?.Id;
    }

    private async Task<Product?> ReadProductAsync(string handle, CancellationToken ct)
    {
        try
        {
            return (await _client.Products.ReadProductByHandle(
                new MaxioAdvancedBilling.Requests.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct)).Product;
        }
        catch (ApiException ex) when ((int)ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<Product> ReadProductByIdAsync(int id, CancellationToken ct)
    {
        try
        {
            return (await _client.Products.ReadProduct(
                new MaxioAdvancedBilling.Requests.Products.ReadProductRequest { ProductId = id }, cancellationToken: ct)).Product;
        }
        catch (ApiException ex) { throw SdkErrors.FromApi(ex, null); }
    }

    // ------------------------------------------------------------------ staff: currency prices

    public Task<CurrencyPriceDto> AddCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct) => Guard(async () =>
    {
        if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
            throw new BillingException(400, "currency must be a three-letter currency code.");
        if (price is null || price < 0 || price > 1_000_000m)
            throw new BillingException(400, "price must be zero or more.");
        var code = currency.Trim().ToUpperInvariant();

        var product = await ReadProductByIdAsync(planId, ct);
        if (product.ArchivedAt is not null)
            throw new BillingException(404, "That plan is archived.");
        if (product.DefaultProductPricePointId is null)
            throw new BillingException(409, "That plan has no price point to price.");

        var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
        if (string.Equals(site.Currency, code, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(409, $"{code} is the plan's own currency; it needs no extra price.");
        if (site.NonPrimaryCurrencies is null || !site.NonPrimaryCurrencies.Contains(code, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(422, $"{code} is not a currency enabled for this shop's billing site.");

        var pricePointId = product.DefaultProductPricePointId.Value;
        var point = await ReadPricePointAsync(planId, pricePointId, ct);
        if (point.Type == PricePointType.Custom)
            throw new BillingException(409, "A custom price point cannot be priced in another currency.");
        if (point.CurrencyPrices?.Any(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase)) == true)
            throw new BillingException(409, $"The plan already has a price in {code}.");

        if (point.TrialPriceInCents is > 0 || point.InitialChargeInCents is > 0)
            throw new BillingException(422, "That plan has a trial or setup fee, which needs a price per role; only plain monthly plans can be priced here.");
        if (price.Value != decimal.Truncate(price.Value))
            throw new BillingException(400, "price must be a whole number of currency units.");
        var units = (int)price.Value;
        var outcome = await _claims.RunAsync($"currency:{planId}:{code}:{units}", async token =>
        {
            try
            {
                await _client.ProductPricePoints.CreateProductCurrencyPrices(
                    new MaxioAdvancedBilling.Requests.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices =
                            [
                                new CreateProductCurrencyPrice { Currency = code, Price = units, Role = CurrencyPriceRole.Baseline },
                            ],
                        },
                    }, cancellationToken: token);
            }
            catch (ApiException<MaxioAdvancedBilling.Errors.CreateProductCurrencyPricesError> ex)
            {
                throw SdkErrors.FromApi(ex, ex.Error.TryGetErrorArrayMapResponse1(out var b) ? b.Errors?.ToString() : null);
            }
            catch (ApiException ex)
            {
                throw SdkErrors.FromApi(ex, null);
            }
            catch (SdkConnectionException)
            {
                var reread = await ReadPricePointAsync(planId, pricePointId, token);
                if (reread.CurrencyPrices?.Any(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase)) != true)
                    throw new BillingException(502, "The billing system did not confirm the price; nothing was added.");
            }
            return units.ToString(CultureInfo.InvariantCulture);
        }, ct);

        RequireResult(outcome);
        return new CurrencyPriceDto(planId, pricePointId, code, price.Value);
    });

    private async Task<ProductPricePoint> ReadPricePointAsync(int productId, int pricePointId, CancellationToken ct)
    {
        try
        {
            return (await _client.ProductPricePoints.ReadProductPricePoint(
                new MaxioAdvancedBilling.Requests.ProductPricePoints.ReadProductPricePointRequest
                {
                    ProductId = ProductIdModel.Int(productId),
                    PricePointId = PricePointIdModel.Int(pricePointId),
                    CurrencyPrices = true,
                }, cancellationToken: ct)).PricePoint;
        }
        catch (ApiException ex) { throw SdkErrors.FromApi(ex, null); }
    }

    // ------------------------------------------------------------------ staff: next billing date

    // A bare date means noon on that day in the site's own time zone (the offset the subscription already bills in);
    // a full timestamp is taken as given.
    private static DateTimeOffset ParseBillingDate(string text, TimeSpan siteOffset)
    {
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            return new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), siteOffset);
        if (text.Length > 10 && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
            return at;
        throw new BillingException(400, "The next billing date must be a real date (YYYY-MM-DD) or a full timestamp.");
    }

    public Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? requested, CancellationToken ct) => Guard(async () =>
    {
        if (string.IsNullOrWhiteSpace(requested)) throw new BillingException(400, "A next billing date is required.");
        var current = await ReadSubscriptionAsync(id, ct);
        var when = ParseBillingDate(requested.Trim(), current.NextAssessmentAt?.Offset ?? TimeSpan.Zero);
        if (when <= DateTimeOffset.UtcNow.AddMinutes(1))
            throw new BillingException(400, "The next billing date must be in the future.");
        if (current.State != SubscriptionState.Active && current.State != SubscriptionState.Trialing)
            throw new BillingException(409, "Only an active subscription has a next billing date.");

        var target = when;
        var epoch = (await _db.MaxioSubscriptionOwners.AsNoTracking().FirstOrDefaultAsync(o => o.SubscriptionId == id, ct))?.Epoch ?? 0;
        var outcome = await _claims.RunAsync($"nbd:{id}:{target.UtcTicks}:{epoch}", async token =>
        {
            try
            {
                await _client.Subscriptions.UpdateSubscription(
                    new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } },
                    }, cancellationToken: token);
            }
            catch (ApiException<MaxioAdvancedBilling.Errors.UpdateSubscriptionError> ex)
            {
                throw SdkErrors.FromApi(ex, ex.Error.TryGetErrorListResponse1(out var b) ? SdkErrors.Join(b.Errors) : null);
            }
            catch (ApiException ex) { throw SdkErrors.FromApi(ex, null); }
            catch (SdkConnectionException)
            {
                MaxioAdvancedBilling.Models.Subscription reread;
                try { reread = await ReadSubscriptionAsync(id, token); }
                catch (BillingException) { return null; }
                if (reread.NextAssessmentAt != target)
                    throw new BillingException(502, "The billing system did not confirm the new date; it was not changed.");
            }
            await BumpEpochAsync(id, token);
            return id.ToString(CultureInfo.InvariantCulture);
        }, ct);

        RequireResult(outcome);
        return ToDto(await ReadSubscriptionAsync(id, ct));
    });
}
