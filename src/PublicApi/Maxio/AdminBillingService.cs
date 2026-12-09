using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record CreatedPlanDto(int Id, string Handle, string Name, decimal MonthlyPrice, int BrandId, string Brand);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

public record NextBillingDto(int SubscriptionId, DateOnly RequestedDate, DateTimeOffset? CurrentPeriodEndsAt);

/// <summary>Staff-facing operations: plans, currency prices and the next billing date.</summary>
public class AdminBillingService
{
    private readonly MaxioGateway _maxio;
    private readonly PlanCatalogue _catalogue;
    private readonly ClaimStore _claims;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<AdminBillingService> _logger;

    public AdminBillingService(MaxioGateway maxio, PlanCatalogue catalogue, ClaimStore claims,
        IReadRepository<CatalogBrand> brands, ILogger<AdminBillingService> logger)
    {
        _maxio = maxio;
        _catalogue = catalogue;
        _claims = claims;
        _brands = brands;
        _logger = logger;
    }

    private MaxioAdvancedBilling.MaxioAdvancedBillingClient Client => _maxio.Client;

    // ---- new plan ----------------------------------------------------------------------------

    public async Task<CreatedPlanDto> CreatePlanAsync(string? name, decimal? monthlyPrice, int? brandId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw BillingException.Invalid("A plan name is required.");
        if (monthlyPrice is null or <= 0 || decimal.Round(monthlyPrice.Value, 2) != monthlyPrice.Value)
            throw BillingException.Invalid("The monthly price must be greater than zero with at most two decimals.");
        if (brandId == null) throw BillingException.Invalid("A brand is required.");

        var brand = await _brands.GetByIdAsync(brandId.Value, ct)
            ?? throw BillingException.Invalid($"Brand {brandId} is not in the catalog.");

        var slug = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        if (slug.Length == 0) throw BillingException.Invalid("The plan name must contain letters or digits.");
        var familyHandle = PlanCatalogue.FamilyHandle(brand.Id);
        var productHandle = $"{familyHandle}-{slug}";
        var cents = (long)(monthlyPrice.Value * 100m);

        var claimKey = $"plan:{brand.Id}:{slug}";
        await _claims.ClaimAsync(claimKey, "Adding this plan", ct);
        var settled = true;
        try
        {
            var familyId = await EnsureFamilyAsync(brand, familyHandle, ct);

            Product product;
            try
            {
                var created = await _maxio.Call("CreateProduct", () =>
                    Client.Products.CreateProduct(new CreateProductRequest
                    {
                        ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = name.Trim(),
                                Handle = productHandle,
                                Description = $"{name.Trim()} ({brand.Brand})",
                                PriceInCents = cents,
                                Interval = 1,
                                IntervalUnit = IntervalUnit.Month,
                                RequireCreditCard = false,
                            },
                        },
                    }, cancellationToken: ct));
                product = created.Product;
            }
            catch (MaxioUnknownOutcomeException)
            {
                var found = await FindProductAsync(familyId, productHandle, ct);
                if (found == null) { settled = false; throw; }
                product = found;
            }
            catch (BillingException ex) when (ex.StatusCode == 422)
            {
                throw BillingException.Conflict(ex.Message);
            }
            _logger.LogInformation("Created plan {Handle} for brand {Brand}", product.Handle, brand.Id);
            return new CreatedPlanDto(product.Id ?? 0, product.Handle ?? productHandle, product.Name ?? name.Trim(), cents / 100m, brand.Id, brand.Brand);
        }
        finally
        {
            if (settled) await _claims.ReleaseAsync(claimKey);
        }
    }

    private async Task<Product?> FindProductAsync(int familyId, string handle, CancellationToken ct)
    {
        var products = await _maxio.Call("ListProductsForProductFamily", () =>
            Client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                PerPage = 200,
                IncludeArchived = true,
            }, cancellationToken: ct));
        return products.Select(p => p.Product).FirstOrDefault(p => p.Handle == handle);
    }

    private async Task<int> EnsureFamilyAsync(CatalogBrand brand, string handle, CancellationToken ct)
    {
        var id = await FindFamilyAsync(handle, ct);
        if (id != null) return id.Value;

        var claimKey = $"family:{brand.Id}";
        try
        {
            await _claims.ClaimAsync(claimKey, "Creating the brand's plan group", ct);
        }
        catch (BillingException)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
            id = await FindFamilyAsync(handle, ct);
            if (id != null) return id.Value;
            throw;
        }
        var settled = true;
        try
        {
            try
            {
                var created = await _maxio.Call("CreateProductFamily", () =>
                    Client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest
                        {
                            ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle, Description = $"Plans for {brand.Brand}" },
                        },
                    }, cancellationToken: ct));
                return created.ProductFamily?.Id ?? throw new BillingException(502, "The billing system returned no plan group.");
            }
            catch (MaxioUnknownOutcomeException)
            {
                id = await FindFamilyAsync(handle, ct);
                if (id != null) return id.Value;
                settled = false;
                throw;
            }
        }
        finally
        {
            if (settled) await _claims.ReleaseAsync(claimKey);
        }
    }

    private async Task<int?> FindFamilyAsync(string handle, CancellationToken ct)
    {
        var families = await _maxio.Call("ListProductFamilies", () =>
            Client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
        return families.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == handle && f.ArchivedAt == null)?.Id;
    }

    // ---- currency price ----------------------------------------------------------------------

    public async Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency)) throw BillingException.Invalid("A currency is required.");
        if (price is null or <= 0 || decimal.Round(price.Value, 2) != price.Value)
            throw BillingException.Invalid("The price must be greater than zero with at most two decimals.");
        var code = currency.Trim().ToUpperInvariant();

        // the plan must be one the plans list offers
        var plan = (await _catalogue.ReadCompleteAsync(ct)).FirstOrDefault(p => p.Id == planId)
            ?? throw BillingException.NotFound($"Plan {planId} was not found.");

        var site = (await _maxio.Call("ReadSite", () => Client.Sites.ReadSite(cancellationToken: ct))).Site;
        if (string.Equals(site.Currency, code, StringComparison.OrdinalIgnoreCase))
            throw BillingException.Invalid($"{code} is the shop's own currency; change the plan price instead.");

        var product = (await _maxio.Call("ReadProduct", () =>
            Client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: ct))).Product;
        var pricePointId = product.DefaultProductPricePointId
            ?? throw new BillingException(502, "The plan has no default price point.");

        var claimKey = $"currency:{planId}:{code}";
        await _claims.ClaimAsync(claimKey, "Pricing this plan in that currency", ct);
        var settled = true;
        try
        {
            var existing = await ReadCurrencyPricesAsync(planId, pricePointId, ct);
            var current = existing.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
            try
            {
                if (current?.Id != null)
                {
                    await UpdatePriceAsync(pricePointId, current.Id.Value, price.Value, ct);
                }
                else
                {
                    // the create request only carries whole numbers: create at the rounded-up whole, then set the exact value
                    var whole = (int)Math.Ceiling(price.Value);
                    var created = await _maxio.Call("CreateProductCurrencyPrices", () =>
                        Client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices = new List<CreateProductCurrencyPrice>
                                {
                                    new() { Currency = code, Price = whole, Role = CurrencyPriceRole.Baseline },
                                },
                            },
                        }, cancellationToken: ct));
                    var made = created.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
                    if (made?.Id == null) throw new BillingException(502, "The billing system returned no currency price.");
                    if ((decimal)whole != price.Value)
                        await UpdatePriceAsync(pricePointId, made.Id.Value, price.Value, ct);
                }
            }
            catch (MaxioUnknownOutcomeException)
            {
                var after = (await ReadCurrencyPricesAsync(planId, pricePointId, ct))
                    .FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
                if (after?.Price == null || (decimal)after.Price.Value != price.Value) { settled = false; throw; }
            }
            _logger.LogInformation("Priced plan {Plan} in {Currency}", plan.Handle, code);
            return new CurrencyPriceDto(planId, code, price.Value);
        }
        finally
        {
            if (settled) await _claims.ReleaseAsync(claimKey);
        }
    }

    private async Task UpdatePriceAsync(int pricePointId, int currencyPriceId, decimal price, CancellationToken ct) =>
        await _maxio.Call("UpdateProductCurrencyPrices", () =>
            Client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
            {
                ProductPricePointId = pricePointId,
                Body = new UpdateCurrencyPricesRequest
                {
                    CurrencyPrices = new List<UpdateCurrencyPrice> { new() { Id = currencyPriceId, Price = (double)price } },
                },
            }, cancellationToken: ct));

    private async Task<IReadOnlyList<CurrencyPrice>> ReadCurrencyPricesAsync(int planId, int pricePointId, CancellationToken ct)
    {
        var r = await _maxio.Call("ReadProductPricePoint", () =>
            Client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = planId,
                PricePointId = pricePointId,
                CurrencyPrices = true,
            }, cancellationToken: ct));
        return r.PricePoint.CurrencyPrices ?? new List<CurrencyPrice>();
    }

    // ---- next billing date -------------------------------------------------------------------

    private static readonly string[] Renewing = { "active", "trialing", "past_due", "soft_failure" };

    public async Task<NextBillingDto> SetNextBillingDateAsync(int subscriptionId, DateOnly? date, CancellationToken ct)
    {
        if (date == null) throw BillingException.Invalid("A date (yyyy-MM-dd) is required.");
        if (date.Value <= DateOnly.FromDateTime(DateTime.UtcNow.AddDays(1)).AddDays(-1))
            throw BillingException.Invalid("The next billing date must be in the future.");

        var current = (await _maxio.Call("ReadSubscription", () =>
            Client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct)))
            .Subscription ?? throw BillingException.NotFound("Subscription not found.");
        var state = current.State?.Value ?? "";
        if (!Renewing.Contains(state))
            throw BillingException.Conflict($"A subscription that is {state.Replace('_', ' ')} is not billed, so its billing date cannot be set.");

        // noon in the site's time zone (the offset Maxio itself reports), so the date does not shift
        var offset = current.CurrentPeriodEndsAt?.Offset ?? current.NextAssessmentAt?.Offset ?? TimeSpan.Zero;
        var at = new DateTimeOffset(date.Value.Year, date.Value.Month, date.Value.Day, 12, 0, 0, offset);

        Subscription after;
        try
        {
            await _maxio.Call("UpdateSubscription", () =>
                Client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
                }, cancellationToken: ct));
        }
        catch (MaxioUnknownOutcomeException)
        {
            // settle below by re-reading
        }
        catch (BillingException ex) when (ex.StatusCode == 422)
        {
            throw BillingException.Conflict(ex.Message);
        }

        // the update response carries no next billing date: re-read and confirm it landed
        after = (await _maxio.Call("ReadSubscription", () =>
            Client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct)))
            .Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
        var landed = after.CurrentPeriodEndsAt != null && DateOnly.FromDateTime(after.CurrentPeriodEndsAt.Value.DateTime) == date.Value;
        if (!landed)
            throw new BillingException(409, "The billing date could not be confirmed. Check the subscription before trying again.");
        _logger.LogInformation("Next billing date of subscription {Id} set to {Date}", subscriptionId, date);
        return new NextBillingDto(subscriptionId, date.Value, after.CurrentPeriodEndsAt);
    }
}
