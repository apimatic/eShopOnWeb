using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using ReqCustomers = MaxioAdvancedBilling.Requests.Customers;
using ReqInvoices = MaxioAdvancedBilling.Requests.Invoices;
using ReqPricePoints = MaxioAdvancedBilling.Requests.ProductPricePoints;
using ReqFamilies = MaxioAdvancedBilling.Requests.ProductFamilies;
using ReqProducts = MaxioAdvancedBilling.Requests.Products;
using ReqComponents = MaxioAdvancedBilling.Requests.SubscriptionComponents;
using ReqSubProducts = MaxioAdvancedBilling.Requests.SubscriptionProducts;
using ReqStatus = MaxioAdvancedBilling.Requests.SubscriptionStatus;
using ReqSubs = MaxioAdvancedBilling.Requests.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing on top of Maxio Advanced Billing (system of record).
/// Every public method is bounded by one total budget and answers failures as <see cref="BillingException"/>.
/// </summary>
public class BillingService
{
    private static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan SettleBudget = TimeSpan.FromSeconds(15);
    private const int PageSize = 200;
    private const int MaxProductPages = 25;
    private const int MaxUsagePages = 25;
    private const int MaxInvoicePages = 50;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly ClaimStore _claims;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IMemoryCache _cache;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, ClaimStore claims, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, IMemoryCache cache, ILogger<BillingService> logger)
    {
        _client = client;
        _claims = claims;
        _brands = brands;
        _users = users;
        _cache = cache;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public Task<ListPlansResponse> ListPlansAsync(CancellationToken aborted) => Exec(async ct =>
    {
        var (products, truncated) = await ListOfferedProductsAsync(ct);
        var site = await GetSiteAsync(ct);
        return new ListPlansResponse(products.Select(p => ToPlan(p, site)).ToList(), truncated);
    }, aborted);

    // ---------------------------------------------------------------- subscribe

    public Task<SubscriptionDto> SubscribeAsync(string user, string? planHandle, CancellationToken aborted) => Exec(async ct =>
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
        var handle = planHandle.Trim();
        await RequireOfferedPlanAsync(handle, ct);

        var customer = await EnsureCustomerAsync(user, ct);
        var customerId = customer.Id!.Value;

        var existing = await ListCustomerSubscriptionsAsync(customerId, ct);
        var held = existing.FirstOrDefault(s =>
            string.Equals(s.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase)
            && s.State != SubscriptionState.Expired);
        if (held is not null)
        {
            var hint = held.State == SubscriptionState.Canceled ? " It is canceled: restart it instead." : string.Empty;
            throw new BillingException(409, $"You already hold subscription {held.Id} to plan '{handle}'.{hint}");
        }

        var claimKey = $"subscribe:{user.ToLowerInvariant()}:{handle.ToLowerInvariant()}";
        if (!await _claims.TryClaimAsync(claimKey, ct))
            throw new BillingException(409, "An identical subscribe request is already in progress.");
        try
        {
            var site = await GetSiteAsync(ct);
            Task<SubscriptionResponse> Send(int custId) => _client.Subscriptions.CreateSubscription(
                new ReqSubs.CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = handle,
                            CustomerId = custId,
                            PaymentCollectionMethod = CollectionMethodFor(site),
                        },
                    },
                }, cancellationToken: ct);

            SubscriptionResponse created;
            try
            {
                created = await WriteSettled(() => Send(customerId), async sct =>
                {
                    var subs = await ListCustomerSubscriptionsAsync(customerId, sct);
                    var match = subs.FirstOrDefault(s =>
                        string.Equals(s.Product?.Handle, handle, StringComparison.OrdinalIgnoreCase)
                        && s.State != SubscriptionState.Canceled && s.State != SubscriptionState.Expired);
                    return match is null ? null : new SubscriptionResponse { Subscription = match };
                });
            }
            catch (ApiException<CreateSubscriptionError> ex) when ((int)ex.StatusCode == 422)
            {
                // Refusal remedy: the customer it names may have been deleted between our read and the write.
                var again = await FindCustomerAsync(user, ct);
                int newId;
                if (again?.Id is null)
                {
                    newId = (await CreateCustomerAsync(user, ct)).Id!.Value;
                }
                else if (again.Id.Value != customerId)
                {
                    newId = again.Id.Value;
                }
                else
                {
                    throw;
                }
                created = await Send(newId);
            }

            return await ToDtoAsync(created.Subscription!, ct);
        }
        finally
        {
            await _claims.ReleaseAsync(claimKey, CancellationToken.None);
        }
    }, aborted);

    // ---------------------------------------------------------------- read

    public Task<SubscriptionDto> GetSubscriptionAsync(string user, int id, CancellationToken aborted) => Exec(async ct =>
    {
        var sub = await OwnedSubscriptionAsync(id, user, ct);
        return await ToDtoAsync(sub, ct);
    }, aborted);

    // ---------------------------------------------------------------- pause / resume

    public Task<SubscriptionDto> PauseAsync(string user, int id, CancellationToken aborted) => Exec(async ct =>
    {
        var sub = await OwnedSubscriptionAsync(id, user, ct);
        if (IsTerminal(sub.State))
            throw new BillingException(409, $"A {sub.State} subscription cannot be paused.");
        try
        {
            var r = await WriteSettled(() => _client.SubscriptionStatus.PauseSubscription(
                new ReqStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
                sct => ReadIfAsync(id, s => s.State == SubscriptionState.OnHold, sct));
            return await ToDtoAsync(r.Subscription!, ct);
        }
        catch (ApiException<PauseSubscriptionError> ex) when ((int)ex.StatusCode == 422)
        {
            // Refusal remedy: already on hold is already done.
            var now = await ReadSubscriptionAsync(id, ct);
            if (now.State == SubscriptionState.OnHold) return await ToDtoAsync(now, ct);
            throw;
        }
    }, aborted);

    public Task<SubscriptionDto> ResumeAsync(string user, int id, CancellationToken aborted) => Exec(async ct =>
    {
        await OwnedSubscriptionAsync(id, user, ct);
        return await ResumeCoreAsync(id, ct);
    }, aborted);

    private async Task<SubscriptionDto> ResumeCoreAsync(int id, CancellationToken ct)
    {
        try
        {
            var r = await WriteSettled(() => _client.SubscriptionStatus.ResumeSubscription(
                new ReqStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
                sct => ReadIfAsync(id, s => IsLive(s.State), sct));
            return await ToDtoAsync(r.Subscription!, ct);
        }
        catch (ApiException<ResumeSubscriptionError> ex) when ((int)ex.StatusCode == 422)
        {
            var now = await ReadSubscriptionAsync(id, ct);
            if (IsLive(now.State)) return await ToDtoAsync(now, ct);
            throw;
        }
    }

    // ---------------------------------------------------------------- cancel / restart

    public Task<SubscriptionDto> CancelAsync(string user, int id, CancellationToken aborted) => Exec(async ct =>
    {
        await OwnedSubscriptionAsync(id, user, ct);
        try
        {
            var r = await WriteSettled(() => _client.SubscriptionStatus.CancelSubscription(
                new ReqStatus.CancelSubscriptionRequest
                {
                    SubscriptionId = id,
                    Body = new CancellationRequest { Subscription = new CancellationOptions() },
                }, cancellationToken: ct),
                sct => ReadIfAsync(id, s => s.State == SubscriptionState.Canceled, sct));
            return await ToDtoAsync(r.Subscription!, ct);
        }
        catch (ApiException<CancelSubscriptionError> ex) when ((int)ex.StatusCode == 422)
        {
            var now = await ReadSubscriptionAsync(id, ct);
            if (now.State == SubscriptionState.Canceled) return await ToDtoAsync(now, ct);
            throw;
        }
    }, aborted);

    public Task<SubscriptionDto> RestartAsync(string user, int id, CancellationToken aborted) => Exec(async ct =>
    {
        var sub = await OwnedSubscriptionAsync(id, user, ct);
        if (sub.State == SubscriptionState.OnHold)
            throw new BillingException(409, "The subscription is paused: resume it instead.");
        return await ReactivateCoreAsync(id, ct);
    }, aborted);

    private async Task<SubscriptionDto> ReactivateCoreAsync(int id, CancellationToken ct)
    {
        try
        {
            var r = await WriteSettled(() => _client.SubscriptionStatus.ReactivateSubscription(
                new ReqStatus.ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new ReactivateSubscriptionRequest { Resume = Resume.Bool(true), PreserveBalance = true },
                }, cancellationToken: ct),
                sct => ReadIfAsync(id, s => IsLive(s.State), sct));
            return await ToDtoAsync(r.Subscription!, ct);
        }
        catch (ApiException<ReactivateSubscriptionError> ex) when ((int)ex.StatusCode == 422)
        {
            var now = await ReadSubscriptionAsync(id, ct);
            if (IsLive(now.State)) return await ToDtoAsync(now, ct);
            throw;
        }
    }

    // ---------------------------------------------------------------- switch

    public Task<SubscriptionDto> SwitchAsync(string user, int id, string? planHandle, CancellationToken aborted) => Exec(async ct =>
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
        var target = planHandle.Trim();
        await RequireOfferedPlanAsync(target, ct);
        var sub = await OwnedSubscriptionAsync(id, user, ct);
        var onTarget = string.Equals(sub.Product?.Handle, target, StringComparison.OrdinalIgnoreCase);

        if (sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing || sub.State == SubscriptionState.PastDue)
        {
            if (onTarget) return await ToDtoAsync(sub, ct, "The subscription is already on that plan.");
            return await MigrateAsync(id, target, ct);
        }
        if (sub.State == SubscriptionState.OnHold)
        {
            await ResumeCoreAsync(id, ct);
            return await MigrateAsync(id, target, ct);
        }
        if (sub.State == SubscriptionState.Canceled || sub.State == SubscriptionState.Unpaid || sub.State == SubscriptionState.TrialEnded)
        {
            if (!onTarget)
            {
                try
                {
                    await WriteSettled(() => _client.Subscriptions.UpdateSubscription(new ReqSubs.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = target } },
                    }, cancellationToken: ct),
                    sct => ReadIfAsync(id, s => string.Equals(s.Product?.Handle, target, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(s.NextProductHandle, target, StringComparison.OrdinalIgnoreCase), sct));
                }
                catch (ApiException<UpdateSubscriptionError> ex) when ((int)ex.StatusCode == 422)
                {
                    // Refusal remedy: Maxio will not change the product of a canceled subscription: bring it back, then migrate.
                    _logger.LogWarning("Maxio refused a product change on subscription {Id}: reactivating then migrating. {Reason}", id, Reason(ex));
                    await ReactivateCoreAsync(id, ct);
                    return await MigrateAsync(id, target, ct);
                }
            }
            var restarted = await ReactivateCoreAsync(id, ct);
            if (!string.Equals(restarted.PlanHandle, target, StringComparison.OrdinalIgnoreCase))
                return await MigrateAsync(id, target, ct);
            return restarted;
        }
        throw new BillingException(409, $"A {sub.State} subscription cannot be switched to another plan.");
    }, aborted);

    private async Task<SubscriptionDto> MigrateAsync(int id, string target, CancellationToken ct)
    {
        async Task<SubscriptionDto> Send()
        {
            var r = await WriteSettled(
                () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new ReqSubProducts.MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = target },
                    },
                }, cancellationToken: ct),
                sct => ReadIfAsync(id, s => string.Equals(s.Product?.Handle, target, StringComparison.OrdinalIgnoreCase), sct));
            return await ToDtoAsync(r.Subscription!, ct);
        }

        try
        {
            return await Send();
        }
        catch (ApiException<MigrateSubscriptionProductError> ex) when ((int)ex.StatusCode == 422)
        {
            var now = await ReadSubscriptionAsync(id, ct);
            if (string.Equals(now.Product?.Handle, target, StringComparison.OrdinalIgnoreCase))
                return await ToDtoAsync(now, ct);                 // already on that plan
            if (now.State == SubscriptionState.OnHold)
            {
                await ResumeCoreAsync(id, ct);                    // the state the migration accepts
                return await Send();
            }
            if (now.State == SubscriptionState.Canceled || now.State == SubscriptionState.Unpaid || now.State == SubscriptionState.TrialEnded)
            {
                await _client.Subscriptions.UpdateSubscription(new ReqSubs.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = target } },
                }, cancellationToken: ct);
                return await ReactivateCoreAsync(id, ct);
            }
            throw;
        }
    }

    // ---------------------------------------------------------------- usage

    public Task<UsageResponse> UsageAsync(string user, int id, string? date, CancellationToken aborted) => Exec(async ct =>
    {
        if (!TryParseDate(date, out var day))
            throw new BillingException(400, "date is required and must be a real calendar date in the form YYYY-MM-DD.");
        await OwnedSubscriptionAsync(id, user, ct);

        var components = await _client.SubscriptionComponents.ListSubscriptionComponents(
            new ReqComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct);

        // Widen the window around the day (the site's clock is not known here) and select the day client-side.
        var since = new DateTimeOffset(day.AddDays(-1), TimeSpan.Zero);
        var until = new DateTimeOffset(day.AddDays(2), TimeSpan.Zero);
        var result = new List<ComponentUsageDto>();
        var anyTruncated = false;
        foreach (var wrapper in components)
        {
            var c = wrapper.Component;
            if (c?.ComponentId is null) continue;
            if (c.Kind != ComponentKind.MeteredComponent && c.Kind != ComponentKind.PrepaidUsageComponent) continue;

            var entries = new List<UsageEntryDto>();
            decimal total = 0;
            var truncated = false;
            for (var page = 1; ; page++)
            {
                var usages = await _client.SubscriptionComponents.ListUsages(new ReqComponents.ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = c.ComponentId.Value,
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PageSize,
                }, cancellationToken: ct);
                foreach (var u in usages.Select(x => x.Usage).Where(x => x?.CreatedAt is not null))
                {
                    // the day as the site's own clock saw it: the offset the timestamp came with
                    if (u!.CreatedAt!.Value.Date != day.Date) continue;
                    var qty = ReadQuantity(u.Quantity);
                    total += qty ?? 0;
                    entries.Add(new UsageEntryDto(u.Id, qty?.ToString(CultureInfo.InvariantCulture), u.Memo, u.CreatedAt));
                }
                if (usages.Count < PageSize) break;
                if (page >= MaxUsagePages) { truncated = true; break; }
            }
            anyTruncated |= truncated;
            result.Add(new ComponentUsageDto(c.ComponentId, c.Name, c.UnitName, c.Kind?.Value, total, entries, truncated));
        }
        return new UsageResponse(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, anyTruncated);
    }, aborted);

    // ---------------------------------------------------------------- staff: plans

    public Task<PlanDto> CreatePlanAsync(CreatePlanRequest request, CancellationToken aborted) => Exec(async ct =>
    {
        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(name)) throw new BillingException(400, "name is required.");
        if (request.Price is null || request.Price <= 0) throw new BillingException(400, "price must be a positive monthly price.");
        if (decimal.Round(request.Price.Value, 2) != request.Price.Value) throw new BillingException(400, "price may have at most two decimals.");
        if (string.IsNullOrWhiteSpace(request.Brand)) throw new BillingException(400, "brand is required.");

        // The brand must be one of the shop's catalog brands: checked before any Maxio call.
        var brands = await _brands.ListAsync(ct);
        var brand = brands.FirstOrDefault(b => string.Equals(b.Brand, request.Brand.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brand is null)
            throw new BillingException(422, $"Unknown brand '{request.Brand}'. Brands in the catalog: {string.Join(", ", brands.Select(b => b.Brand))}.");

        var handle = Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        if (handle.Length == 0) throw new BillingException(400, "name must contain letters or digits.");

        var family = await EnsureFamilyAsync(brand, ct);
        var site = await GetSiteAsync(ct);

        var claimKey = $"plan:{handle}";
        if (!await _claims.TryClaimAsync(claimKey, ct))
            throw new BillingException(409, "A plan with this name is already being created.");
        try
        {
            var cents = (long)(request.Price.Value * 100m);
            try
            {
                var created = await WriteSettled(() => _client.Products.CreateProduct(new ReqProducts.CreateProductRequest
                {
                    ProductFamilyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name,
                            Handle = handle,
                            Description = $"{name} plan",
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false,
                        },
                    },
                }, cancellationToken: ct),
                sct => ReadProductByHandleAsync(handle, sct));
                return ToPlan(created.Product!, site);
            }
            catch (ApiException<CreateProductError> ex) when ((int)ex.StatusCode == 422)
            {
                // Refusal remedy: the handle is already used - the same plan means it is already done.
                var found = await ReadProductByHandleAsync(handle, ct);
                if (found?.Product is { } p && string.Equals(p.Name, name, StringComparison.Ordinal)
                    && p.PriceInCents == cents && p.ProductFamily?.Id == family.Id)
                    return ToPlan(p, site);
                if (found is not null) throw new BillingException(409, $"A different plan already uses the handle '{handle}'.");
                throw;
            }
        }
        finally
        {
            await _claims.ReleaseAsync(claimKey, CancellationToken.None);
        }
    }, aborted);

    private async Task<ProductFamily> EnsureFamilyAsync(CatalogBrand brand, CancellationToken ct)
    {
        var handle = $"eshop-brand-{brand.Id}";
        async Task<ProductFamily?> Find(CancellationToken c)
        {
            var all = await _client.ProductFamilies.ListProductFamilies(new ReqFamilies.ListProductFamiliesRequest(), cancellationToken: c);
            return all.Select(f => f.ProductFamily)
                .Where(f => f?.Id is not null && f.ArchivedAt is null)
                .OrderBy(f => string.Equals(f!.Handle, handle, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .FirstOrDefault(f => string.Equals(f!.Handle, handle, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(f.Name?.Trim(), brand.Brand.Trim(), StringComparison.OrdinalIgnoreCase));
        }
        var found = await Find(ct);
        if (found is not null) return found;

        var claimKey = $"family:{handle}";
        if (!await _claims.TryClaimAsync(claimKey, ct))
        {
            // somebody else is creating it right now
            for (var i = 0; i < 5; i++)
            {
                await Task.Delay(500, ct);
                found = await Find(ct);
                if (found is not null) return found;
            }
            throw new BillingException(409, "The brand's product family is being created; retry shortly.");
        }
        try
        {
            try
            {
                var created = await WriteSettled(() => _client.ProductFamilies.CreateProductFamily(new ReqFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle },
                    },
                }, cancellationToken: ct),
                async sct => { var f = await Find(sct); return f is null ? null : new ProductFamilyResponse { ProductFamily = f }; });
                return created.ProductFamily!;
            }
            catch (ApiException<CreateProductFamilyError> ex) when ((int)ex.StatusCode == 422)
            {
                // Refusal remedy: handle taken - use that family.
                found = await Find(ct);
                if (found is not null) return found;
                throw;
            }
        }
        finally
        {
            await _claims.ReleaseAsync(claimKey, CancellationToken.None);
        }
    }

    public Task<CurrencyPriceResponse> AddCurrencyPriceAsync(int planId, CurrencyPriceRequest request, CancellationToken aborted) => Exec(async ct =>
    {
        var currency = request.Currency?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(currency) || currency.Length != 3) throw new BillingException(400, "currency must be a three-letter ISO code.");
        if (request.Price is null || request.Price <= 0) throw new BillingException(400, "price must be positive.");
        if (decimal.Round(request.Price.Value, 2) != request.Price.Value) throw new BillingException(400, "price may have at most two decimals.");
        var price = request.Price.Value;

        Product product;
        try
        {
            product = (await _client.Products.ReadProduct(new ReqProducts.ReadProductRequest { ProductId = planId }, cancellationToken: ct)).Product!;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            throw new BillingException(404, $"Plan {planId} does not exist.");
        }
        if (product.ArchivedAt is not null) throw new BillingException(409, "The plan is archived.");

        var site = await GetSiteAsync(ct);
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{currency} is the site's primary currency; the plan's own price is in it.");

        var pricePointId = product.DefaultProductPricePointId
            ?? throw new BillingException(409, "The plan has no default price point.");

        async Task<ProductPricePoint> ReadPoint(CancellationToken c) => (await _client.ProductPricePoints.ReadProductPricePoint(
            new ReqPricePoints.ReadProductPricePointRequest { ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true },
            cancellationToken: c)).PricePoint!;

        CurrencyPrice? Baseline(ProductPricePoint pp) => pp.CurrencyPrices?.FirstOrDefault(c =>
            string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase) && c.Role == CurrencyPriceRole.Baseline);

        var point = await ReadPoint(ct);
        if (point.Type == PricePointType.Custom || point.TrialPriceInCents > 0 || point.InitialChargeInCents > 0)
            throw new BillingException(409, "The plan's price point has a trial, a setup fee or is custom; its currency prices cannot be set here.");

        var claimKey = $"currency:{planId}:{currency}";
        if (!await _claims.TryClaimAsync(claimKey, ct))
            throw new BillingException(409, "This currency price is already being set.");
        try
        {
            var existing = Baseline(point);
            if (existing?.Id is null)
            {
                var whole = (int)Math.Max(1, Math.Floor(price));
                try
                {
                    await WriteSettled(() => _client.ProductPricePoints.CreateProductCurrencyPrices(new ReqPricePoints.CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = new[] { new CreateProductCurrencyPrice { Currency = currency, Price = whole, Role = CurrencyPriceRole.Baseline } },
                        },
                    }, cancellationToken: ct),
                    async sct => Baseline(await ReadPoint(sct)) is null ? null : new CurrencyPricesResponse { CurrencyPrices = Array.Empty<CurrencyPrice>() });
                }
                catch (ApiException<CreateProductCurrencyPricesError> ex) when ((int)ex.StatusCode == 422)
                {
                    // Refusal remedy: the currency already has a price - find it and update it instead.
                    if (Baseline(await ReadPoint(ct)) is null) throw;
                }
                existing = Baseline(await ReadPoint(ct));
            }

            if (existing?.Id is null) throw new BillingException(502, "Maxio did not return the currency price after creating it.");
            if ((decimal?)existing.Price != price)
            {
                await WriteSettled(() => _client.ProductPricePoints.UpdateProductCurrencyPrices(new ReqPricePoints.UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = existing.Id.Value, Price = (double)price } },
                    },
                }, cancellationToken: ct),
                async sct => Baseline(await ReadPoint(sct))?.Price == (double)price ? new CurrencyPricesResponse { CurrencyPrices = Array.Empty<CurrencyPrice>() } : null);
            }

            var final = Baseline(await ReadPoint(ct));
            if (final?.Price is null || (decimal)final.Price.Value != price)
                throw new BillingException(502, "Maxio stored a different currency price than requested.");
            return new CurrencyPriceResponse(planId, currency, price);
        }
        finally
        {
            await _claims.ReleaseAsync(claimKey, CancellationToken.None);
        }
    }, aborted);

    // ---------------------------------------------------------------- staff: next billing date

    public Task<NextBillingDateResponse> SetNextBillingDateAsync(int id, string? date, CancellationToken aborted) => Exec(async ct =>
    {
        if (!TryParseDate(date, out var day))
            throw new BillingException(400, "date is required and must be a real calendar date in the form YYYY-MM-DD.");
        var sub = await ReadSubscriptionAsync(id, ct);
        if (sub.State != SubscriptionState.Active && sub.State != SubscriptionState.Trialing && sub.State != SubscriptionState.PastDue)
            throw new BillingException(409, $"A {sub.State} subscription has no upcoming billing date to change.");

        var offset = sub.NextAssessmentAt?.Offset ?? sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        var today = DateTimeOffset.UtcNow.ToOffset(offset).Date;
        if (day.Date <= today)
            throw new BillingException(422, "date must be after today.");

        var target = new DateTimeOffset(day.AddHours(12), offset);
        bool Matches(Subscription s) => (s.NextAssessmentAt ?? s.CurrentPeriodEndsAt) is { } at
            && at.ToOffset(offset).Date == day.Date;

        await WriteSettled(() => _client.Subscriptions.UpdateSubscription(new ReqSubs.UpdateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } },
        }, cancellationToken: ct),
        sct => ReadIfAsync(id, Matches, sct));

        // The update response does not carry the new date: read it back.
        var after = await ReadSubscriptionAsync(id, ct);
        if (!Matches(after))
            throw new BillingException(502, "Maxio did not apply the requested billing date.");
        return new NextBillingDateResponse(id, after.State?.Value ?? "", day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    }, aborted);

    // ================================================================ helpers

    private async Task<T> Exec<T>(Func<CancellationToken, Task<T>> body, CancellationToken aborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        cts.CancelAfter(TotalBudget);
        try
        {
            return await body(cts.Token);
        }
        catch (BillingException) { throw; }
        catch (OperationCanceledException) when (aborted.IsCancellationRequested) { throw; }
        catch (OperationCanceledException ex)
        {
            throw new BillingException(504, "The billing system did not answer in time.", ex);
        }
        catch (Exception ex) when (Translate(ex) is { } be)
        {
            throw be;
        }
    }

    private BillingException? Translate(Exception ex)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde when (int)rde.StatusCode < 400:
                _logger.LogError(ex, "Unreadable Maxio response");
                return new BillingException(502, "The billing system returned a response that could not be processed.", ex);
            case ApiException api:
                var code = (int)api.StatusCode;
                var reason = Reason(api);
                _logger.LogWarning("Maxio answered {Status}: {Reason}", code, reason);
                if (code is 401 or 403) return new BillingException(502, "The billing system is unavailable.", ex);
                if (code == 429) return new BillingException(503, "The billing system is busy; try again shortly.", ex);
                if (code is >= 400 and < 500) return new BillingException(code, reason, ex);
                return new BillingException(502, "The billing system failed to process the request.", ex);
            case SdkTimeoutException:
                return new BillingException(504, "The billing system did not answer in time.", ex);
            case SdkConnectionException:
                return new BillingException(502, "The billing system is unreachable.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials missing or rejected");
                return new BillingException(502, "The billing system is unavailable.", ex);
        }
        return null;
    }

    private static string Reason(ApiException ex)
    {
        static string List(bool ok, ErrorListResponse1? v) => ok && v?.Errors is { Count: > 0 } e ? string.Join(" ", e) : "The billing system refused the request.";
        string text;
        switch (ex)
        {
            case ApiException<RawError> r: text = r.Error.ReadAsString(); break;
            case ApiException<CreateProductError> e: text = List(e.Error.TryGetErrorListResponse1(out var v1), v1); break;
            case ApiException<CreateProductFamilyError> e: text = List(e.Error.TryGetErrorListResponse1(out var v2), v2); break;
            case ApiException<CreateSubscriptionError> e: text = List(e.Error.TryGetErrorListResponse1(out var v3), v3); break;
            case ApiException<UpdateSubscriptionError> e: text = List(e.Error.TryGetErrorListResponse1(out var v4), v4); break;
            case ApiException<PauseSubscriptionError> e: text = List(e.Error.TryGetErrorListResponse1(out var v5), v5); break;
            case ApiException<ResumeSubscriptionError> e: text = List(e.Error.TryGetErrorListResponse1(out var v6), v6); break;
            case ApiException<ReactivateSubscriptionError> e: text = List(e.Error.TryGetErrorListResponse1(out var v7), v7); break;
            case ApiException<MigrateSubscriptionProductError> e: text = List(e.Error.TryGetErrorListResponse1(out var v8), v8); break;
            case ApiException<CreateProductCurrencyPricesError> e:
                text = e.Error.TryGetErrorArrayMapResponse1(out var v9) && v9?.Errors is { } d
                    ? MapText(d) : "The billing system refused the request.";
                break;
            case ApiException<UpdateProductCurrencyPricesError> e:
                text = e.Error.TryGetErrorArrayMapResponse1(out var v10) && v10?.Errors is { } d2
                    ? MapText(d2) : "The billing system refused the request.";
                break;
            default: text = "The billing system refused the request."; break;
        }
        text = text.Trim();
        if (text.Length == 0 || text.StartsWith('<')) text = "The billing system refused the request.";
        return text.Length > 400 ? text[..400] : text;
    }

    private static string MapText(IReadOnlyDictionary<string, System.Text.Json.JsonElement> map) =>
        string.Join(" ", map.Select(kv => $"{kv.Key}: " + string.Join(" ",
            (kv.Value.ValueKind == System.Text.Json.JsonValueKind.Array
                ? kv.Value.EnumerateArray().Select(e => e.ToString())
                : new[] { kv.Value.ToString() }).Distinct())));

    private static bool IsUnknownOutcome(Exception ex) =>
        ex is SdkConnectionException
        || (ex is ResponseDeserializationException r && (int)r.StatusCode < 400)
        || (ex is ApiException a && ex is not ResponseDeserializationException && (int)a.StatusCode >= 500);

    /// <summary>
    /// Sends a write; when the outcome is unknown (transport failure, timeout, 5xx) re-reads Maxio once and
    /// answers with what it holds, else answers 504 "outcome unknown".
    /// </summary>
    private async Task<T> WriteSettled<T>(Func<Task<T>> send, Func<CancellationToken, Task<T?>> reread) where T : class
    {
        try
        {
            return await send();
        }
        catch (Exception ex) when (IsUnknownOutcome(ex))
        {
            _logger.LogError(ex, "Maxio write outcome unknown; re-reading to settle it");
            using var cts = new CancellationTokenSource(SettleBudget);
            T? found = null;
            try { found = await reread(cts.Token); }
            catch (Exception rex) { _logger.LogError(rex, "Settling re-read failed"); }
            if (found is not null) return found;
            throw new BillingException(504, "The outcome of the request is unknown: the billing system did not confirm it. Check the subscription before retrying.", ex);
        }
    }

    private async Task<SubscriptionResponse?> ReadIfAsync(int id, Func<Subscription, bool> predicate, CancellationToken ct)
    {
        var s = await ReadSubscriptionAsync(id, ct);
        return predicate(s) ? new SubscriptionResponse { Subscription = s } : null;
    }

    private async Task<Subscription> ReadSubscriptionAsync(int id, CancellationToken ct)
    {
        try
        {
            return (await _client.Subscriptions.ReadSubscription(new ReqSubs.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct)).Subscription
                ?? throw new BillingException(502, "The billing system returned an empty subscription.");
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            throw new BillingException(404, $"Subscription {id} does not exist.", ex);
        }
    }

    private async Task<Subscription> OwnedSubscriptionAsync(int id, string user, CancellationToken ct)
    {
        var sub = await ReadSubscriptionAsync(id, ct);
        if (!string.Equals(sub.Customer?.Reference, user, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(404, $"Subscription {id} does not exist.");   // not 403: do not reveal it exists
        return sub;
    }

    private static bool IsLive(SubscriptionState? s) => s == SubscriptionState.Active || s == SubscriptionState.Trialing;
    private static bool IsTerminal(SubscriptionState? s) => s == SubscriptionState.Canceled || s == SubscriptionState.Expired;

    private static bool TryParseDate(string? text, out DateTime day) =>
        DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);

    private static decimal? ReadQuantity(Quantity1? q)
    {
        if (q is null) return null;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        return null;
    }

    private static CollectionMethod CollectionMethodFor(Site site) => CollectionMethod.Remittance;

    private async Task<Site> GetSiteAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("maxio-site", out Site? cached) && cached is not null) return cached;
        var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site
            ?? throw new BillingException(502, "The billing system returned no site.");
        _cache.Set("maxio-site", site, TimeSpan.FromMinutes(5));
        return site;
    }

    private static PlanDto ToPlan(Product p, Site site) => new(
        p.Id ?? 0, p.Handle, p.Name, p.ProductFamily?.Name,
        p.PriceInCents is null ? null : p.PriceInCents.Value / 100m,
        site.Currency, p.Interval, p.IntervalUnit?.Value);

    // plans a shopper can subscribe to: not archived, no card needed
    private async Task<(List<Product> Products, bool Truncated)> ListOfferedProductsAsync(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; ; page++)
        {
            var batch = await _client.Products.ListProducts(new ReqProducts.ListProductsRequest { Page = page, PerPage = PageSize }, cancellationToken: ct);
            all.AddRange(batch.Select(b => b.Product).Where(p => p is not null && p.ArchivedAt is null && p.RequireCreditCard != true && !string.IsNullOrWhiteSpace(p.Handle))!);
            if (batch.Count < PageSize) return (all, false);
            if (page >= MaxProductPages) return (all, true);
        }
    }

    private async Task RequireOfferedPlanAsync(string handle, CancellationToken ct)
    {
        var (products, truncated) = await ListOfferedProductsAsync(ct);
        if (products.Any(p => string.Equals(p.Handle, handle, StringComparison.OrdinalIgnoreCase))) return;
        if (truncated) throw new BillingException(503, "The plan catalog is too large to verify the plan; try again later.");
        throw new BillingException(404, $"'{handle}' is not a plan you can subscribe to.");
    }

    private async Task<ProductResponse?> ReadProductByHandleAsync(string handle, CancellationToken ct)
    {
        try
        {
            return await _client.Products.ReadProductByHandle(new ReqProducts.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct);
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<Customer?> FindCustomerAsync(string user, CancellationToken ct)
    {
        try
        {
            return (await _client.Customers.ReadCustomerByReference(new ReqCustomers.ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: ct)).Customer;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<IReadOnlyList<Subscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct) =>
        (await _client.Customers.ListCustomerSubscriptions(new ReqCustomers.ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct))
            .Select(s => s.Subscription).Where(s => s is not null).Select(s => s!).ToList();

    private async Task<Customer> EnsureCustomerAsync(string user, CancellationToken ct)
    {
        var found = await FindCustomerAsync(user, ct);
        if (found?.Id is not null) return found;
        return await CreateCustomerAsync(user, ct);
    }

    private async Task<Customer> CreateCustomerAsync(string user, CancellationToken ct)
    {
        var account = await _users.FindByNameAsync(user);
        var email = account?.Email ?? (user.Contains('@') ? user : null);
        if (string.IsNullOrWhiteSpace(email))
            throw new BillingException(422, "Your account has no email address, which billing requires.");

        var claimKey = $"customer:{user.ToLowerInvariant()}";
        if (!await _claims.TryClaimAsync(claimKey, ct))
        {
            // another request is creating this customer right now: wait for it
            for (var i = 0; i < 6; i++)
            {
                await Task.Delay(500, ct);
                var other = await FindCustomerAsync(user, ct);
                if (other?.Id is not null) return other;
            }
            throw new BillingException(409, "Your billing profile is being created; retry shortly.");
        }
        try
        {
            try
            {
                var created = await WriteSettled(() => _client.Customers.CreateCustomer(new ReqCustomers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = email.Split('@')[0],
                            LastName = "Shopper",
                            Email = email,
                            Reference = user,
                        },
                    },
                }, cancellationToken: ct),
                async sct => { var c = await FindCustomerAsync(user, sct); return c is null ? null : new CustomerResponse { Customer = c }; });
                return created.Customer!;
            }
            catch (ApiException<CreateCustomerError> ex) when ((int)ex.StatusCode == 422)
            {
                // Refusal remedy: the customer with this reference already exists - use it.
                var existing = await FindCustomerAsync(user, ct);
                if (existing?.Id is not null) return existing;
                throw;
            }
        }
        finally
        {
            await _claims.ReleaseAsync(claimKey, CancellationToken.None);
        }
    }

    private async Task<SubscriptionDto> ToDtoAsync(Subscription s, CancellationToken ct, string? note = null)
    {
        var balanceCents = s.BalanceInCents ?? 0;
        var owes = balanceCents > 0
            || s.State == SubscriptionState.PastDue || s.State == SubscriptionState.Unpaid || s.State == SubscriptionState.SoftFailure;
        var due = balanceCents > 0 ? balanceCents / 100m : 0m;

        if (!owes && s.Id is { } id)
        {
            var site = await GetSiteAsync(ct);
            if (site.RelationshipInvoicingEnabled == true)
            {
                var open = await OpenInvoiceDueAsync(id, ct);
                if (open > 0) { owes = true; due = open; }
            }
        }
        return new SubscriptionDto(s.Id ?? 0, s.State?.Value, !owes, due, s.Product?.Id, s.Product?.Handle, s.Product?.Name,
            s.NextAssessmentAt, s.CanceledAt, note);
    }

    private async Task<decimal> OpenInvoiceDueAsync(int subscriptionId, CancellationToken ct)
    {
        decimal total = 0;
        for (var page = 1; ; page++)
        {
            var batch = await _client.Invoices.ListInvoices(new ReqInvoices.ListInvoicesRequest { SubscriptionId = subscriptionId, Page = page, PerPage = PageSize }, cancellationToken: ct);
            var invoices = batch.Invoices ?? Array.Empty<Invoice>();
            foreach (var inv in invoices)
            {
                if (inv.Status != InvoiceStatus.Open && inv.Status != InvoiceStatus.Pending && inv.Status != InvoiceStatus.Processing) continue;
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) && d > 0) total += d;
            }
            if (invoices.Count < PageSize) return total;
            if (page >= MaxInvoicePages)
                throw new BillingException(502, "Could not determine whether the subscription is paid.");
        }
    }
}
