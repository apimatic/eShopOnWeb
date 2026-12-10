using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public partial class BillingService
{
    private static string Slug(string name) =>
        Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    private async Task EnsureFamilyAsync(CancellationToken ct)
    {
        async Task<bool> ExistsAsync()
        {
            var families = await _maxio.Raw(
                () => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct),
                "list product families");
            return families.Any(f => f.ProductFamily?.Handle == FamilyHandle);
        }

        if (await ExistsAsync())
        {
            return;
        }

        try
        {
            await _maxio.Typed<ProductFamilyResponse, CreateProductFamilyError>(
                () => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = "eShopOnWeb plans", Handle = FamilyHandle },
                    },
                }, cancellationToken: ct),
                "create product family", e => e.TryGetErrorListResponse1(out var b) ? Errors(b) : null);
        }
        catch (BillingException)
        {
            // another request may have created it first
            if (!await ExistsAsync())
            {
                throw;
            }
        }
    }

    public async Task<PlanDto> CreatePlanAsync(CreatePlanRequest request, CancellationToken requestCt)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            throw new BillingException(400, "name is required.");
        }

        if (request.MonthlyPrice is not { } price || price <= 0 || decimal.Round(price, 2) != price)
        {
            throw new BillingException(400, "monthlyPrice is required and must be a positive amount with at most two decimals.");
        }

        if (request.BrandId is not { } brandId)
        {
            throw new BillingException(400, "brandId is required.");
        }

        var handle = Slug(request.Name);
        if (handle.Length == 0)
        {
            throw new BillingException(400, "name must contain letters or digits.");
        }

        using var cts = Budget(requestCt);
        var ct = cts.Token;
        var brand = await _db.CatalogBrands.AsNoTracking().FirstOrDefaultAsync(b => b.Id == brandId, ct);
        if (brand is null)
        {
            throw new BillingException(422, $"Brand {brandId} is not a brand of the shop's catalog.");
        }

        var claim = new PlanClaim { Handle = handle, BrandId = brandId };
        try
        {
            _db.PlanClaims.Add(claim);
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new BillingException(409, $"A plan named '{request.Name}' (handle '{handle}') already exists.", ex);
        }

        ProductResponse created;
        try
        {
            await EnsureFamilyAsync(ct);
            created = await _maxio.Typed<ProductResponse, CreateProductError>(
                () => _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = "handle:" + FamilyHandle,
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = request.Name.Trim(),
                            Description = request.Name.Trim(),
                            Handle = handle,
                            PriceInCents = (long)(price * 100m),
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                        },
                    },
                }, cancellationToken: ct),
                "create plan", e => e.TryGetErrorListResponse1(out var b) ? Errors(b) : null,
                settle: async () =>
                {
                    try
                    {
                        return await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct);
                    }
                    catch (MaxioAdvancedBilling.Core.Exceptions.ApiException ex) when ((int)ex.StatusCode == 404)
                    {
                        return null;
                    }
                });
        }
        catch (BillingException ex) when (ex.StatusCode is >= 400 and < 500 or 500)
        {
            _db.PlanClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }

        var product = created.Product;
        claim.MaxioProductId = product.Id;
        await _db.SaveChangesAsync(CancellationToken.None);
        var site = await ReadSiteAsync(ct);
        _logger.LogInformation("Created plan {Handle} (product {Id})", handle, product.Id);
        return new PlanDto(product.Id ?? 0, handle, product.Name ?? request.Name, (product.PriceInCents ?? 0) / 100m, site.Currency, brand.Id, brand.Brand);
    }

    public async Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, CurrencyPriceRequest request, CancellationToken requestCt)
    {
        var currency = request.Currency?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(currency) || currency.Length != 3)
        {
            throw new BillingException(400, "currency is required and must be a three-letter code.");
        }

        if (request.Price is not { } price || price <= 0 || decimal.Round(price, 2) != price)
        {
            throw new BillingException(400, "price is required and must be a positive amount with at most two decimals.");
        }

        using var cts = Budget(requestCt);
        var ct = cts.Token;
        if (!await _db.PlanClaims.AnyAsync(c => c.MaxioProductId == planId, ct))
        {
            throw new BillingException(404, $"Plan {planId} does not exist.");
        }

        var site = await ReadSiteAsync(ct);
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
        {
            throw new BillingException(422, $"{currency} is the shop's own currency; plans are already priced in it.");
        }

        if (site.NonPrimaryCurrencies is { Count: > 0 } enabled && !enabled.Contains(currency, StringComparer.OrdinalIgnoreCase))
        {
            throw new BillingException(422, $"{currency} is not enabled for this shop's billing site.");
        }

        var product = (await _maxio.Raw(() => _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: ct), "read plan")).Product;
        var pricePointId = product.DefaultProductPricePointId ?? throw new BillingException(502, "The plan has no default price point.");

        async Task<CurrencyPrice?> ExistingAsync()
        {
            var point = await _maxio.Raw(
                () => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                {
                    ProductId = planId,
                    PricePointId = pricePointId,
                    CurrencyPrices = true,
                }, cancellationToken: ct),
                "read currency prices");
            return point.PricePoint.CurrencyPrices?.FirstOrDefault(p => string.Equals(p.Currency, currency, StringComparison.OrdinalIgnoreCase));
        }

        var existing = await ExistingAsync();
        if (existing?.Id is { } priceId)
        {
            await UpdatePriceAsync(pricePointId, priceId, price, ct);
        }
        else
        {
            var whole = decimal.Round(price, 0, MidpointRounding.AwayFromZero);
            await _maxio.Typed<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                () => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = (int)whole, Role = CurrencyPriceRole.Baseline }],
                    },
                }, cancellationToken: ct),
                "create currency price", e => e.TryGetErrorArrayMapResponse1(out var b) ? Json(b) : null,
                settle: async () =>
                {
                    var found = await _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                    {
                        ProductId = planId,
                        PricePointId = pricePointId,
                        CurrencyPrices = true,
                    }, cancellationToken: ct);
                    var match = found.PricePoint.CurrencyPrices?.FirstOrDefault(p => string.Equals(p.Currency, currency, StringComparison.OrdinalIgnoreCase));
                    return match is null ? null : new CurrencyPricesResponse { CurrencyPrices = [match] };
                });

            if (whole != price && (await ExistingAsync())?.Id is { } createdId)
            {
                await UpdatePriceAsync(pricePointId, createdId, price, ct);
            }
        }

        var stored = await ExistingAsync();
        if (stored?.Price is not { } storedPrice || (decimal)storedPrice != price)
        {
            throw new BillingException(502, "The billing system did not store the currency price as requested.");
        }

        return new CurrencyPriceDto(planId, currency, (decimal)storedPrice);
    }

    private Task UpdatePriceAsync(int pricePointId, int priceId, decimal price, CancellationToken ct) =>
        _maxio.Typed<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
            () => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
            {
                ProductPricePointId = pricePointId,
                Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = priceId, Price = (double)price }] },
            }, cancellationToken: ct),
            "update currency price", e => e.TryGetErrorArrayMapResponse1(out var b) ? Json(b) : null);

    public async Task<NextBillingDateDto> SetNextBillingDateAsync(int id, DateOnly? date, CancellationToken requestCt)
    {
        if (date is not { } day)
        {
            throw new BillingException(400, "date is required and must be formatted YYYY-MM-DD.");
        }

        if (day <= DateOnly.FromDateTime(DateTime.UtcNow))
        {
            throw new BillingException(422, "The next billing date must be in the future.");
        }

        using var cts = Budget(requestCt);
        var ct = cts.Token;
        var current = await ReadAsync(id, ct);
        if (!Is(current.State, SubscriptionState.Active, SubscriptionState.Trialing))
        {
            throw Conflict("given a new billing date", current);
        }

        if (!string.IsNullOrEmpty(current.SnapDay))
        {
            throw new BillingException(409, "The subscription is billed on a fixed calendar day; its billing date cannot be moved.");
        }

        var instant = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
        bool Matches(Subscription s) =>
            (s.CurrentPeriodEndsAt is { } a && DateOnly.FromDateTime(a.UtcDateTime) == day) ||
            (s.NextAssessmentAt is { } b && DateOnly.FromDateTime(b.UtcDateTime) == day);

        var response = await _maxio.Typed<SubscriptionResponse, UpdateSubscriptionError>(
            () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = instant } },
            }, cancellationToken: ct),
            "set next billing date", e => e.TryGetErrorListResponse1(out var b) ? Errors(b) : null,
            settle: () => SettleAsync(id, Matches, ct));

        var result = response.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
        if (!Matches(result))
        {
            result = await ReadAsync(id, ct);
            if (!Matches(result))
            {
                throw new BillingException(502, "The billing system did not move the billing date as requested.");
            }
        }

        return new NextBillingDateDto(id, day, result.CurrentPeriodEndsAt, result.NextAssessmentAt);
    }
}
