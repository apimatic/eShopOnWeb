using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Req = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// All Maxio calls of the subscription-billing features. Maxio is the system of record;
/// the local database only holds claims that stop duplicate writes.
/// </summary>
public class BillingService
{
    private const int PageSize = 200;
    private const int MaxPlanPages = 25;
    private const int MaxInvoicePages = 10;
    private const int MaxUsagePages = 25;
    private const string BrandHandlePrefix = "eshop-brand-";

    private readonly MaxioAdvancedBillingClient _maxio;
    private readonly CatalogContext _db;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IAppLogger<BillingService> _logger;
    private readonly CancellationTokenSource _deadline;
    private readonly CancellationToken _ct;
    private readonly CancellationToken _aborted;

    public BillingService(
        MaxioAdvancedBillingClient maxio,
        CatalogContext db,
        IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users,
        IAppLogger<BillingService> logger,
        IHttpContextAccessor http)
    {
        _maxio = maxio;
        _db = db;
        _brands = brands;
        _users = users;
        _logger = logger;
        // One ceiling for everything a single request does against Maxio (the SDK timeout is per attempt).
        _aborted = http.HttpContext?.RequestAborted ?? CancellationToken.None;
        _deadline = CancellationTokenSource.CreateLinkedTokenSource(_aborted);
        _deadline.CancelAfter(TimeSpan.FromSeconds(60));
        _ct = _deadline.Token;
    }

    // ------------------------------------------------------------------ plans (feature 1)

    public async Task<PlansResponse> ListPlansAsync()
    {
        var (products, truncated) = await ReadOfferedProductsAsync();
        return new PlansResponse { Plans = products.Select(ToPlanDto).ToList(), Truncated = truncated };
    }

    // ------------------------------------------------------------------ subscribe (feature 2)

    public async Task<SubscriptionDto> SubscribeAsync(ClaimsPrincipal caller, string? planHandle)
    {
        var customerRef = CallerReference(caller);
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(400, "planHandle is required.");
        planHandle = planHandle.Trim();

        await RequireOfferedPlanAsync(planHandle);
        var customerId = await FindOrCreateCustomerAsync(customerRef);
        var collection = await NoCardCollectionMethodAsync();

        var attempt = "eshop-" + Guid.NewGuid().ToString("N");
        var claim = await AcquireClaimAsync(customerRef, planHandle, attempt, null);
        Subscription created;
        try
        {
            created = await CallA(() => _maxio.Subscriptions.CreateSubscription(new Req.Subscriptions.CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = planHandle,
                        CustomerId = customerId,
                        PaymentCollectionMethod = collection,
                        Reference = attempt,
                    },
                },
            }, cancellationToken: _ct), r => r.Subscription!, (CreateSubscriptionError e) => DescribeList(e.TryGetErrorListResponse1), write: true);
        }
        catch (BillingException ex) when (ex.OutcomeUnknown)
        {
            // The write may have landed: settle by the reference we sent.
            var found = await TryFindSubscriptionByReferenceAsync(attempt);
            if (found == null)
            {
                await ReleaseClaimAsync(claim);
                throw new BillingException(503, "Maxio did not confirm the subscription; nothing was created. Please try again.", ex);
            }
            created = found;
        }
        catch (BillingException)
        {
            await ReleaseClaimAsync(claim);
            throw;
        }

        claim.MaxioSubscriptionId = created.Id;
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Subscribed {Customer} to {Plan}: subscription {Id}", customerRef, planHandle, created.Id ?? 0);
        return await ToSubscriptionDtoAsync(created);
    }

    // ------------------------------------------------------------------ subscription page (feature 3)

    public async Task<SubscriptionDto> GetSubscriptionAsync(ClaimsPrincipal caller, int subscriptionId)
    {
        var sub = await RequireOwnedSubscriptionAsync(caller, subscriptionId);
        return await ToSubscriptionDtoAsync(sub);
    }

    // ------------------------------------------------------------------ pause / resume (feature 4)

    public async Task<SubscriptionDto> PauseAsync(ClaimsPrincipal caller, int subscriptionId)
    {
        var sub = await RequireOwnedSubscriptionAsync(caller, subscriptionId);
        if (!(sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing))
            throw new BillingException(409, $"Only an active or trialing subscription can be paused; this one is {StateText(sub)}.");

        var after = await StateWriteAsync(subscriptionId,
            () => CallA(() => _maxio.SubscriptionStatus.PauseSubscription(new Req.SubscriptionStatus.PauseSubscriptionRequest
            {
                SubscriptionId = subscriptionId,
            }, cancellationToken: _ct), r => r.Subscription!, (PauseSubscriptionError e) => DescribeList(e.TryGetErrorListResponse1), write: true),
            s => s.State == SubscriptionState.OnHold);
        return await ToSubscriptionDtoAsync(after);
    }

    public async Task<SubscriptionDto> ResumeAsync(ClaimsPrincipal caller, int subscriptionId)
    {
        var sub = await RequireOwnedSubscriptionAsync(caller, subscriptionId);
        if (sub.State != SubscriptionState.OnHold)
            throw new BillingException(409, $"Only a paused subscription can be resumed; this one is {StateText(sub)}.");

        var after = await StateWriteAsync(subscriptionId,
            () => CallA(() => _maxio.SubscriptionStatus.ResumeSubscription(new Req.SubscriptionStatus.ResumeSubscriptionRequest
            {
                SubscriptionId = subscriptionId,
            }, cancellationToken: _ct), r => r.Subscription!, (ResumeSubscriptionError e) => DescribeList(e.TryGetErrorListResponse1), write: true),
            s => s.State != SubscriptionState.OnHold);
        var dto = await ToSubscriptionDtoAsync(after);
        dto.Message = "Resuming after the renewal date bills the subscriber immediately.";
        return dto;
    }

    // ------------------------------------------------------------------ cancel / restart (feature 5)

    public async Task<SubscriptionDto> CancelAsync(ClaimsPrincipal caller, int subscriptionId)
    {
        var sub = await RequireOwnedSubscriptionAsync(caller, subscriptionId);
        if (sub.State == SubscriptionState.Canceled || sub.State == SubscriptionState.Expired)
            throw new BillingException(409, $"The subscription is already {StateText(sub)}.");

        var after = await StateWriteAsync(subscriptionId,
            () => CallA(() => _maxio.SubscriptionStatus.CancelSubscription(new Req.SubscriptionStatus.CancelSubscriptionRequest
            {
                SubscriptionId = subscriptionId,
            }, new RequestOptions { MaxRetries = 0 }, _ct), r => r.Subscription!, (CancelSubscriptionError e) => DescribeCancel(e), write: true),
            s => s.State == SubscriptionState.Canceled);

        await ReleaseClaimAsync(CallerReference(caller), sub.Product?.Handle);
        return await ToSubscriptionDtoAsync(after);
    }

    public async Task<SubscriptionDto> RestartAsync(ClaimsPrincipal caller, int subscriptionId)
    {
        var sub = await RequireOwnedSubscriptionAsync(caller, subscriptionId);
        if (sub.State != SubscriptionState.Canceled)
            throw new BillingException(409, $"Only a canceled subscription can be restarted; this one is {StateText(sub)}.");

        var customerRef = CallerReference(caller);
        var handle = sub.Product?.Handle ?? throw new BillingException(502, "Maxio did not report the subscription's plan.");
        var claim = await AcquireClaimAsync(customerRef, handle, "eshop-" + Guid.NewGuid().ToString("N"), subscriptionId);
        try
        {
            var after = await StateWriteAsync(subscriptionId,
                () => CallA(() => _maxio.SubscriptionStatus.ReactivateSubscription(new Req.SubscriptionStatus.ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new ReactivateSubscriptionRequest { Resume = true, PreserveBalance = true },
                }, new RequestOptions { MaxRetries = 0 }, _ct), r => r.Subscription!, (ReactivateSubscriptionError e) => DescribeList(e.TryGetErrorListResponse1), write: true),
                s => s.State != SubscriptionState.Canceled);
            claim.MaxioSubscriptionId = subscriptionId;
            await _db.SaveChangesAsync(CancellationToken.None);
            return await ToSubscriptionDtoAsync(after);
        }
        catch
        {
            await ReleaseClaimAsync(claim);
            throw;
        }
    }

    // ------------------------------------------------------------------ switch plan (feature 6)

    public async Task<SubscriptionDto> SwitchAsync(ClaimsPrincipal caller, int subscriptionId, string? planHandle)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new BillingException(400, "planHandle is required.");
        planHandle = planHandle.Trim();

        var sub = await RequireOwnedSubscriptionAsync(caller, subscriptionId);
        if (string.Equals(sub.Product?.Handle, planHandle, StringComparison.Ordinal))
            throw new BillingException(409, "The subscription is already on that plan.");
        await RequireOfferedPlanAsync(planHandle);

        var customerRef = CallerReference(caller);
        var live = sub.State != SubscriptionState.Canceled && sub.State != SubscriptionState.Expired;
        SubscriptionClaim? claim = null;
        if (live)
            claim = await AcquireClaimAsync(customerRef, planHandle, "eshop-" + Guid.NewGuid().ToString("N"), subscriptionId);

        try
        {
            Func<Task<Subscription>> write;
            if (sub.State == SubscriptionState.Active || sub.State == SubscriptionState.Trialing)
            {
                write = async () =>
                {
                    try
                    {
                        return await MigrateAsync(subscriptionId, planHandle, preservePeriod: true);
                    }
                    catch (BillingException ex) when (ex.StatusCode == 422 && !ex.OutcomeUnknown)
                    {
                        return await MigrateAsync(subscriptionId, planHandle, preservePeriod: false);
                    }
                };
            }
            else
            {
                // Migration needs an active/trialing subscription; any other state changes product at once via update.
                write = () => CallA(() => _maxio.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = planHandle } },
                }, cancellationToken: _ct), r => r.Subscription!, (UpdateSubscriptionError e) => DescribeList(e.TryGetErrorListResponse1), write: true);
            }

            var after = await StateWriteAsync(subscriptionId, write, s => s.Product?.Handle == planHandle);
            if (after.Product?.Handle != planHandle)
                throw new BillingException(502, "Maxio did not move the subscription to the requested plan.");

            if (live)
                await ReleaseClaimAsync(customerRef, sub.Product?.Handle);
            if (claim != null)
            {
                claim.MaxioSubscriptionId = subscriptionId;
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            return await ToSubscriptionDtoAsync(after);
        }
        catch
        {
            if (claim != null) await ReleaseClaimAsync(claim);
            throw;
        }
    }

    private Task<Subscription> MigrateAsync(int subscriptionId, string planHandle, bool preservePeriod) =>
        CallA(() => _maxio.SubscriptionProducts.MigrateSubscriptionProduct(new Req.SubscriptionProducts.MigrateSubscriptionProductRequest
        {
            SubscriptionId = subscriptionId,
            Body = new SubscriptionProductMigrationRequest
            {
                Migration = new SubscriptionProductMigration { ProductHandle = planHandle, PreservePeriod = preservePeriod },
            },
        }, cancellationToken: _ct), r => r.Subscription!, (MigrateSubscriptionProductError e) => DescribeList(e.TryGetErrorListResponse1), write: true);

    // ------------------------------------------------------------------ usage for a day (feature 7)

    public async Task<UsageResponse> GetUsageAsync(ClaimsPrincipal caller, int subscriptionId, string? date)
    {
        if (string.IsNullOrWhiteSpace(date) || !DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required and must be formatted YYYY-MM-DD.");

        await RequireOwnedSubscriptionAsync(caller, subscriptionId);

        var components = await CallB(() => _maxio.SubscriptionComponents.ListSubscriptionComponents(
            new Req.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = subscriptionId }, cancellationToken: _ct));
        var metered = components.Select(c => c.Component).Where(c => c != null && c.Kind == ComponentKind.MeteredComponent && c.ComponentId != null).ToList();

        var response = new UsageResponse { SubscriptionId = subscriptionId, Date = date };
        // Widen the window by a day each side: Maxio bounds are site-local midnights, so the exact day is
        // selected from each usage's own timestamp (which carries the site's offset).
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).AddDays(-1);
        var until = since.AddDays(3);
        foreach (var component in metered)
        {
            var dto = new ComponentUsageDto { ComponentId = component!.ComponentId!.Value, Name = component.Name, UnitName = component.UnitName };
            for (var page = 1; ; page++)
            {
                if (page > MaxUsagePages) { dto.Truncated = true; break; }
                var usages = await CallB(() => _maxio.SubscriptionComponents.ListUsages(new Req.SubscriptionComponents.ListUsagesRequest
                {
                    SubscriptionIdOrReference = subscriptionId,
                    ComponentId = component.ComponentId.Value,
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PageSize,
                }, cancellationToken: _ct));
                foreach (var u in usages.Select(x => x.Usage).Where(x => x?.CreatedAt != null && DateOnly.FromDateTime(x.CreatedAt.Value.DateTime) == day))
                {
                    var q = QuantityOf(u!);
                    dto.Usages.Add(new UsageEntryDto { Id = u!.Id, RecordedAt = u.CreatedAt, Quantity = q, Memo = u.Memo });
                    dto.TotalQuantity += q;
                }
                if (usages.Count < PageSize) break;
            }
            response.Truncated |= dto.Truncated;
            response.Components.Add(dto);
        }
        return response;
    }

    private static decimal QuantityOf(Usage u)
    {
        if (u.Quantity == null) return 0;
        if (u.Quantity.TryGetInt(out var i)) return i;
        if (u.Quantity.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ------------------------------------------------------------------ new plans (feature 8)

    public async Task<PlanDto> CreatePlanAsync(CreatePlanRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            throw new BillingException(400, "name is required.");
        if (request.MonthlyPrice <= 0 || decimal.Round(request.MonthlyPrice, 2) != request.MonthlyPrice)
            throw new BillingException(400, "monthlyPrice must be greater than zero with at most two decimals.");
        if (request.BrandId == null && string.IsNullOrWhiteSpace(request.Brand))
            throw new BillingException(400, "brandId (or brand) is required.");

        // The brand must be one of the shop's catalog brands.
        var brands = await _brands.ListAsync(_ct);
        var brand = request.BrandId != null
            ? brands.FirstOrDefault(b => b.Id == request.BrandId)
            : brands.FirstOrDefault(b => string.Equals(b.Brand, request.Brand!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brand == null)
            throw new BillingException(400, "The brand is not one of the brands in the catalog.");

        var name = request.Name.Trim();
        var handle = Slug(name);
        if (handle.Length == 0)
            throw new BillingException(400, "name must contain letters or digits.");

        var familyId = await FindOrCreateBrandFamilyAsync(brand);

        var claim = new PlanClaim { Handle = handle };
        _db.PlanClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new BillingException(409, $"A plan with handle '{handle}' already exists.");
        }

        try
        {
            var product = await CallA(() => _maxio.Products.CreateProduct(new Req.Products.CreateProductRequest
            {
                ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name,
                        Description = string.IsNullOrWhiteSpace(request.Description) ? name : request.Description.Trim(),
                        PriceInCents = (long)(request.MonthlyPrice * 100m),
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                        Handle = handle,
                        RequireCreditCard = false,
                    },
                },
            }, cancellationToken: _ct), r => r.Product!, (CreateProductError e) => DescribeList(e.TryGetErrorListResponse1), write: true);
            return ToPlanDto(product);
        }
        catch (BillingException ex) when (ex.OutcomeUnknown)
        {
            var found = await TryReadProductByHandleAsync(handle);
            if (found != null) return ToPlanDto(found);
            _db.PlanClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw new BillingException(503, "Maxio did not confirm the plan; nothing was created. Please try again.", ex);
        }
        catch (BillingException)
        {
            _db.PlanClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task<int> FindOrCreateBrandFamilyAsync(CatalogBrand brand)
    {
        var handle = BrandHandlePrefix + brand.Id.ToString(CultureInfo.InvariantCulture);
        async Task<int?> Find()
        {
            var list = await CallB(() => _maxio.ProductFamilies.ListProductFamilies(new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: _ct));
            return list.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == handle)?.Id;
        }

        var existing = await Find();
        if (existing != null) return existing.Value;

        try
        {
            var created = await CallA(() => _maxio.ProductFamilies.CreateProductFamily(new Req.ProductFamilies.CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle } },
            }, cancellationToken: _ct), r => r.ProductFamily!, (CreateProductFamilyError e) => DescribeList(e.TryGetErrorListResponse1), write: true);
            if (created.Id != null) return created.Id.Value;
        }
        catch (BillingException)
        {
            // Lost a race or the outcome is unknown: the family may exist now.
        }

        return await Find() ?? throw new BillingException(503, "The brand could not be set up in Maxio. Please try again.");
    }

    // ------------------------------------------------------------------ currency price (feature 9)

    public async Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, CurrencyPriceRequest request)
    {
        var currency = request.Currency?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(currency) || !Regex.IsMatch(currency, "^[A-Z]{3}$"))
            throw new BillingException(400, "currency must be a three-letter currency code.");
        if (request.Price <= 0 || decimal.Round(request.Price, 2) != request.Price)
            throw new BillingException(400, "price must be greater than zero with at most two decimals.");

        var site = (await CallB(() => _maxio.Sites.ReadSite(cancellationToken: _ct))).Site;
        var allowed = site?.NonPrimaryCurrencies?.Select(c => c.ToUpperInvariant()).ToList() ?? new List<string>();
        if (!allowed.Contains(currency))
            throw new BillingException(400, allowed.Count == 0
                ? $"Currency {currency} cannot be used: the site has no additional currencies enabled."
                : $"Currency {currency} is not enabled for the site. Allowed: {string.Join(", ", allowed)}.");

        var (products, truncated) = await ReadOfferedProductsAsync();
        var plan = products.FirstOrDefault(p => p.Id == planId);
        if (plan == null)
            throw truncated
                ? new BillingException(503, "The plan catalog could not be fully read. Please try again.")
                : new BillingException(404, $"Plan {planId} was not found.");

        var product = (await CallB(() => _maxio.Products.ReadProduct(new Req.Products.ReadProductRequest { ProductId = planId }, cancellationToken: _ct))).Product;
        var pricePointId = product?.DefaultProductPricePointId
            ?? throw new BillingException(409, "The plan has no default price point to price.");

        async Task<CurrencyPrice?> FindExisting()
        {
            var points = await CallB(() => _maxio.ProductPricePoints.ListProductPricePoints(new Req.ProductPricePoints.ListProductPricePointsRequest
            {
                ProductId = planId,
                CurrencyPrices = true,
                PerPage = PageSize,
            }, cancellationToken: _ct));
            return points.PricePoints.FirstOrDefault(p => p.Id == pricePointId)?.CurrencyPrices?
                .FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
        }

        var existing = await FindExisting();
        if (existing?.Id == null)
        {
            var claim = new CurrencyPriceClaim { ProductPricePointId = pricePointId, Currency = currency };
            _db.CurrencyPriceClaims.Add(claim);
            try
            {
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            catch (Exception ex) when (IsDuplicateKey(ex))
            {
                _db.Entry(claim).State = EntityState.Detached;
                existing = await FindExisting();
                if (existing?.Id == null)
                    throw new BillingException(409, "A price in that currency is already being created. Please try again.");
            }

            if (existing?.Id == null)
            {
                try
                {
                    var created = await CallA(() => _maxio.ProductPricePoints.CreateProductCurrencyPrices(new Req.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = new[]
                            {
                                // The create record types Price as a whole number; a fractional price is corrected below.
                                new CreateProductCurrencyPrice { Currency = currency, Price = (int)Math.Floor(request.Price), Role = CurrencyPriceRole.Baseline },
                            },
                        },
                    }, cancellationToken: _ct), r => r.CurrencyPrices, (CreateProductCurrencyPricesError e) => DescribeMap(e.TryGetErrorArrayMapResponse1), write: true);
                    existing = created.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
                }
                catch (BillingException ex) when (ex.OutcomeUnknown)
                {
                    existing = await FindExisting();
                    if (existing == null)
                    {
                        await ReleaseCurrencyClaimAsync(claim);
                        throw new BillingException(503, "Maxio did not confirm the price; nothing was created. Please try again.", ex);
                    }
                }
                catch (BillingException)
                {
                    await ReleaseCurrencyClaimAsync(claim);
                    throw;
                }
            }
        }

        if (existing?.Id == null)
            throw new BillingException(502, "Maxio did not return the currency price.");

        if ((decimal)(existing.Price ?? -1) != request.Price)
        {
            var updated = await CallA(() => _maxio.ProductPricePoints.UpdateProductCurrencyPrices(new Req.ProductPricePoints.UpdateProductCurrencyPricesRequest
            {
                ProductPricePointId = pricePointId,
                Body = new UpdateCurrencyPricesRequest
                {
                    CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = existing.Id.Value, Price = (double)request.Price } },
                },
            }, cancellationToken: _ct), r => r.CurrencyPrices, (UpdateProductCurrencyPricesError e) => DescribeMap(e.TryGetErrorArrayMapResponse1), write: true);
            existing = updated.FirstOrDefault(c => c.Id == existing.Id) ?? existing;
        }

        return new CurrencyPriceDto
        {
            PlanId = planId,
            Currency = currency,
            Price = existing.Price != null ? (decimal)existing.Price.Value : request.Price,
            FormattedPrice = existing.FormattedPrice,
        };
    }

    // ------------------------------------------------------------------ next billing date (feature 10)

    public async Task<NextBillingDateResponse> SetNextBillingDateAsync(int subscriptionId, string? date)
    {
        if (string.IsNullOrWhiteSpace(date) || !DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required and must be formatted YYYY-MM-DD.");
        if (day <= DateOnly.FromDateTime(DateTime.UtcNow))
            throw new BillingException(400, "date must be in the future.");

        var sub = await ReadSubscriptionAsync(subscriptionId);
        if (sub.State == SubscriptionState.Canceled || sub.State == SubscriptionState.Expired
            || sub.State == SubscriptionState.OnHold || sub.State == SubscriptionState.AwaitingSignup)
            throw new BillingException(409, $"The next billing date cannot be set while the subscription is {StateText(sub)}.");

        // Noon UTC keeps the calendar date stable in any site time zone.
        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
        try
        {
            await CallA(() => _maxio.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest
            {
                SubscriptionId = subscriptionId,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
            }, cancellationToken: _ct), r => r.Subscription!, (UpdateSubscriptionError e) => DescribeList(e.TryGetErrorListResponse1), write: true);
        }
        catch (BillingException ex) when (ex.OutcomeUnknown)
        {
            // settled by the read-back below
            _logger.LogWarning("Next-billing-date write for {Id} has an unknown outcome; verifying", subscriptionId);
        }

        var after = await ReadSubscriptionAsync(subscriptionId);
        var landed = (after.CurrentPeriodEndsAt != null && DateOnly.FromDateTime(after.CurrentPeriodEndsAt.Value.DateTime) == day)
            || (after.NextAssessmentAt != null && DateOnly.FromDateTime(after.NextAssessmentAt.Value.DateTime) == day);
        if (!landed)
            throw new BillingException(502, "Maxio did not confirm the new next billing date.");
        return new NextBillingDateResponse { SubscriptionId = subscriptionId, NextBillingDate = date };
    }

    // ================================================================== helpers

    private static string CallerReference(ClaimsPrincipal caller)
    {
        var name = caller.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(name))
            throw new BillingException(401, "The token does not identify a shopper.");
        return name;
    }

    private async Task<Subscription> ReadSubscriptionAsync(int id)
    {
        try
        {
            return await CallB(() => _maxio.Subscriptions.ReadSubscription(new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: _ct),
                r => r.Subscription!);
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            throw new BillingException(404, $"Subscription {id} was not found.");
        }
    }

    /// <summary>Shared guard of every shopper {subscriptionId} route: unknown and not-owned both answer 404.</summary>
    private async Task<Subscription> RequireOwnedSubscriptionAsync(ClaimsPrincipal caller, int id)
    {
        var reference = CallerReference(caller);
        var sub = await ReadSubscriptionAsync(id);
        if (!string.Equals(sub.Customer?.Reference, reference, StringComparison.Ordinal))
            throw new BillingException(404, $"Subscription {id} was not found.");
        return sub;
    }

    private async Task<(List<Product> Products, bool Truncated)> ReadOfferedProductsAsync()
    {
        var all = new List<Product>();
        for (var page = 1; ; page++)
        {
            if (page > MaxPlanPages) return (all, true);
            var batch = await CallB(() => _maxio.Products.ListProducts(new Req.Products.ListProductsRequest { Page = page, PerPage = PageSize }, cancellationToken: _ct));
            all.AddRange(batch.Select(b => b.Product).Where(p => p != null && p.ArchivedAt == null)!);
            if (batch.Count < PageSize) return (all, false);
        }
    }

    private async Task RequireOfferedPlanAsync(string handle)
    {
        var (products, truncated) = await ReadOfferedProductsAsync();
        if (products.Any(p => p.Handle == handle)) return;
        throw truncated
            ? new BillingException(503, "The plan catalog could not be fully read. Please try again.")
            : new BillingException(404, $"Plan '{handle}' is not offered.");
    }

    private async Task<CollectionMethod> NoCardCollectionMethodAsync()
    {
        var site = (await CallB(() => _maxio.Sites.ReadSite(cancellationToken: _ct))).Site;
        // Without card details the subscription must use a non-automatic collection method.
        return site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
    }

    private async Task<int> FindOrCreateCustomerAsync(string reference)
    {
        async Task<int?> Read()
        {
            try
            {
                var c = (await CallB(() => _maxio.Customers.ReadCustomerByReference(new Req.Customers.ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: _ct))).Customer;
                return c?.Id;
            }
            catch (BillingException ex) when (ex.StatusCode == 404)
            {
                return null;
            }
        }

        var id = await Read();
        if (id != null) return id.Value;

        var user = await _users.FindByNameAsync(reference);
        var email = user?.Email ?? reference;
        var first = email.Contains('@') ? email[..email.IndexOf('@')] : email;
        try
        {
            var created = await CallA(() => _maxio.Customers.CreateCustomer(new Req.Customers.CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = first, LastName = "Shopper", Email = email, Reference = reference },
                },
            }, cancellationToken: _ct), r => r.Customer!, (CreateCustomerError e) => DescribeCustomer(e), write: true);
            if (created.Id != null) return created.Id.Value;
        }
        catch (BillingException ex) when (ex.OutcomeUnknown || ex.StatusCode == 422)
        {
            id = await Read();
            if (id != null) return id.Value;
            throw;
        }

        return await Read() ?? throw new BillingException(502, "Maxio did not return the customer.");
    }

    private async Task<Subscription?> TryFindSubscriptionByReferenceAsync(string reference)
    {
        try
        {
            return await CallA(() => _maxio.Subscriptions.FindSubscription(new Req.Subscriptions.FindSubscriptionRequest { Reference = reference }, cancellationToken: _ct),
                r => r.Subscription!, (FindSubscriptionError e) => null);
        }
        catch (BillingException)
        {
            return null;
        }
    }

    private async Task<Product?> TryReadProductByHandleAsync(string handle)
    {
        try
        {
            return (await CallB(() => _maxio.Products.ReadProductByHandle(new Req.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: _ct))).Product;
        }
        catch (BillingException)
        {
            return null;
        }
    }

    /// <summary>
    /// Runs a state-changing Maxio call. When its outcome is unknown, re-reads the subscription
    /// and accepts the result if it already shows the intended state.
    /// </summary>
    private async Task<Subscription> StateWriteAsync(int subscriptionId, Func<Task<Subscription>> write, Func<Subscription, bool> landed)
    {
        try
        {
            return await write();
        }
        catch (BillingException ex) when (ex.OutcomeUnknown)
        {
            try
            {
                var current = await ReadSubscriptionAsync(subscriptionId);
                if (landed(current)) return current;
            }
            catch (BillingException)
            {
                // still unknown
            }
            throw new BillingException(503, "Maxio did not confirm the change; check the subscription and try again if needed.", ex);
        }
    }

    // ---- claims

    /// <summary>The store refused a claim insert: a relational store raises DbUpdateException, the InMemory store ArgumentException.</summary>
    private static bool IsDuplicateKey(Exception ex) => ex is DbUpdateException or ArgumentException;

    private async Task<SubscriptionClaim> AcquireClaimAsync(string customerRef, string planHandle, string attemptRef, int? subscriptionId)
    {
        for (var attemptNo = 0; ; attemptNo++)
        {
            var claim = new SubscriptionClaim
            {
                CustomerReference = customerRef,
                PlanHandle = planHandle,
                AttemptReference = attemptRef,
                MaxioSubscriptionId = subscriptionId,
                CreatedAt = DateTime.UtcNow,
            };
            _db.SubscriptionClaims.Add(claim);
            try
            {
                await _db.SaveChangesAsync(CancellationToken.None);
                return claim;
            }
            catch (Exception ex) when (IsDuplicateKey(ex))
            {
                _db.Entry(claim).State = EntityState.Detached;
                if (attemptNo > 0 || !await ReleaseIfStaleAsync(customerRef, planHandle, subscriptionId))
                    throw new BillingException(409, "You already hold a subscription to that plan (or one is being created).");
            }
        }
    }

    /// <summary>Deletes the claim on (shopper, plan) when it no longer stands for a live subscription.</summary>
    private async Task<bool> ReleaseIfStaleAsync(string customerRef, string planHandle, int? ownSubscriptionId)
    {
        var existing = await _db.SubscriptionClaims.AsNoTracking().FirstOrDefaultAsync(c => c.CustomerReference == customerRef && c.PlanHandle == planHandle);
        if (existing == null) return true; // already gone: retry the insert

        Subscription? sub = null;
        if (existing.MaxioSubscriptionId != null)
        {
            try { sub = await ReadSubscriptionAsync(existing.MaxioSubscriptionId.Value); }
            catch (BillingException ex) when (ex.StatusCode == 404) { /* gone in Maxio */ }
            catch (BillingException) { return false; }
        }
        else if (DateTime.UtcNow - existing.CreatedAt > TimeSpan.FromMinutes(2))
        {
            sub = await TryFindSubscriptionByReferenceAsync(existing.AttemptReference);
        }
        else
        {
            return false; // a create is probably still in flight
        }

        var live = sub != null && sub.State != SubscriptionState.Canceled && sub.State != SubscriptionState.Expired
            && sub.State != SubscriptionState.FailedToCreate && sub.Customer?.Reference == customerRef
            && sub.Product?.Handle == planHandle;
        if (live) return false;

        await ReleaseClaimAsync(customerRef, planHandle);
        return true;
    }

    private async Task ReleaseClaimAsync(SubscriptionClaim claim)
    {
        await ReleaseClaimAsync(claim.CustomerReference, claim.PlanHandle);
    }

    private async Task ReleaseClaimAsync(string customerRef, string? planHandle)
    {
        if (planHandle == null) return;
        var rows = await _db.SubscriptionClaims
            .Where(c => c.CustomerReference == customerRef && c.PlanHandle == planHandle)
            .ToListAsync(CancellationToken.None);
        if (rows.Count == 0) return;
        _db.SubscriptionClaims.RemoveRange(rows);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task ReleaseCurrencyClaimAsync(CurrencyPriceClaim claim)
    {
        _db.CurrencyPriceClaims.Remove(claim);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    // ---- DTO mapping

    private static string StateText(Subscription sub) => sub.State?.Value ?? "unknown";

    private static PlanDto ToPlanDto(Product p)
    {
        var dto = new PlanDto
        {
            Id = p.Id ?? 0,
            Handle = p.Handle ?? string.Empty,
            Name = p.Name ?? string.Empty,
            Description = p.Description,
            MonthlyPrice = (p.PriceInCents ?? 0) / 100m,
            Interval = p.Interval ?? 0,
            IntervalUnit = p.IntervalUnit?.Value ?? string.Empty,
        };
        var familyHandle = p.ProductFamily?.Handle;
        if (familyHandle != null && familyHandle.StartsWith(BrandHandlePrefix, StringComparison.Ordinal)
            && int.TryParse(familyHandle[BrandHandlePrefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var brandId))
        {
            dto.BrandId = brandId;
            dto.Brand = p.ProductFamily?.Name;
        }
        return dto;
    }

    private async Task<SubscriptionDto> ToSubscriptionDtoAsync(Subscription sub)
    {
        var dto = new SubscriptionDto
        {
            Id = sub.Id ?? 0,
            State = StateText(sub),
            PlanHandle = sub.Product?.Handle,
            PlanName = sub.Product?.Name,
            CurrentPeriodEndsAt = sub.CurrentPeriodEndsAt,
            NextAssessmentAt = sub.NextAssessmentAt,
            CanceledAt = sub.CanceledAt,
        };

        // Paid = nothing owed: no positive balance and no open invoice with an amount due.
        var owed = Math.Max(0m, (sub.BalanceInCents ?? 0) / 100m);
        var complete = true;
        if (sub.Id != null)
        {
            decimal openDue = 0;
            for (var page = 1; ; page++)
            {
                if (page > MaxInvoicePages) { complete = false; break; }
                var invoices = await CallB(() => _maxio.Invoices.ListInvoices(new Req.Invoices.ListInvoicesRequest
                {
                    SubscriptionId = sub.Id,
                    Status = InvoiceStatus.Open,
                    Page = page,
                    PerPage = PageSize,
                }, cancellationToken: _ct));
                foreach (var inv in invoices.Invoices)
                {
                    if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0)
                        openDue += due;
                }
                if (invoices.Invoices.Count < PageSize) break;
            }
            owed = Math.Max(owed, openDue);
        }
        dto.AmountOwed = owed;
        dto.BalanceCheckComplete = complete;
        dto.Paid = complete && owed <= 0;
        return dto;
    }

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.ToLowerInvariant())
        {
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        return sb.ToString().Trim('-');
    }

    // ---- Maxio call wrappers (one mapping of SDK failures to caller-facing statuses)

    private Task<T> CallB<T>(Func<Task<T>> call) => CallB(call, r => r);

    private async Task<TOut> CallB<T, TOut>(Func<Task<T>> call, Func<T, TOut> select)
    {
        try
        {
            return select(await call());
        }
        catch (ApiException<RawError> ex)
        {
            throw Map(ex.StatusCode, Raw(ex.Error), ex, false);
        }
        catch (Exception ex) when (Transport(ex, false) is { } mapped)
        {
            throw mapped;
        }
    }

    private async Task<TOut> CallA<T, TOut, TError>(Func<Task<T>> call, Func<T, TOut> select, Func<TError, string?> describe, bool write = false)
        where TError : ApiError
    {
        try
        {
            return select(await call());
        }
        catch (ApiException<TError> ex)
        {
            string? text = null;
            try { text = describe(ex.Error); } catch { /* fall through to raw text */ }
            if (text == null && ex.Error.TryGetRawError(out var raw)) text = Raw(raw);
            throw Map(ex.StatusCode, text, ex, write);
        }
        catch (Exception ex) when (Transport(ex, write) is { } mapped)
        {
            throw mapped;
        }
    }

    /// <summary>Failures that carry no typed body: no usable response, unreadable body, bad credentials, our own deadline.</summary>
    private BillingException? Transport(Exception ex, bool write)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde:
                var ok = (int)rde.StatusCode is >= 200 and < 300;
                _logger.LogWarning("Maxio returned an unreadable body ({Status}) for {Method}", (int)rde.StatusCode, rde.Method?.ToString() ?? "?");
                return ok
                    ? new BillingException(502, "Maxio returned a response that could not be processed.", ex) { OutcomeUnknown = write }
                    : Map(rde.StatusCode, null, ex, write);
            case SdkTimeoutException:
                return new BillingException(503, "Maxio did not answer in time.", ex) { OutcomeUnknown = write };
            case SdkConnectionException:
                return new BillingException(503, "Maxio is unreachable.", ex) { OutcomeUnknown = write };
            case AuthSchemeException:
                _logger.LogWarning("Maxio credentials are missing or were rejected");
                return new BillingException(502, "Billing is temporarily unavailable.", ex);
            case OperationCanceledException when _ct.IsCancellationRequested && !_aborted.IsCancellationRequested:
                return new BillingException(503, "Billing took too long to answer.", ex) { OutcomeUnknown = write };
            default:
                return null;
        }
    }

    private BillingException Map(HttpStatusCode status, string? text, Exception inner, bool write)
    {
        var code = (int)status;
        _logger.LogWarning("Maxio answered {Status}: {Text}", code, text ?? "(no detail)");
        var detail = string.IsNullOrWhiteSpace(text) ? $"Maxio answered {code}." : text;
        return code switch
        {
            401 or 403 => new BillingException(502, "Billing is temporarily unavailable.", inner),
            429 => new BillingException(503, "Billing is busy. Please try again shortly.", inner),
            404 => new BillingException(404, detail, inner),
            409 => new BillingException(409, detail, inner),
            400 or 422 => new BillingException(code, detail, inner),
            >= 400 and < 500 => new BillingException(code, detail, inner),
            _ => new BillingException(502, "Billing is temporarily unavailable.", inner),
        };
    }

    private static string? Raw(RawError raw)
    {
        var s = raw.ReadAsString();
        return string.IsNullOrWhiteSpace(s) ? null : s.Length > 300 ? s[..300] : s;
    }

    private static string? DescribeList(TryGet<ErrorListResponse1> tryGet) =>
        tryGet(out var list) && list != null ? string.Join("; ", list.Errors) : null;

    private static string? DescribeMap(TryGet<ErrorArrayMapResponse1> tryGet) =>
        tryGet(out var m) && m?.Errors != null ? JsonSerializer.Serialize(m.Errors) : null;

    private static string? DescribeCustomer(CreateCustomerError e) =>
        e.TryGetCustomerErrorResponse1(out var c) && c?.Errors != null ? JsonSerializer.Serialize(c.Errors) : null;

    private static string? DescribeCancel(CancelSubscriptionError e)
    {
        if (e.TryGetCancelSubscriptionErrorResponse(out var body))
        {
            if (body.TryGetErrorListResponse1(out var list)) return string.Join("; ", list.Errors);
            if (body.TryGetSingleErrorResponse1(out var single)) return JsonSerializer.Serialize(single);
        }
        return null;
    }

    private delegate bool TryGet<T>(out T? value);
}
