using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using Maxio = MaxioAdvancedBilling.Models;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Plans are Maxio products; a plan's brand is its product family (one family per catalog brand).</summary>
public class PlanService
{
    private const int PerPage = 200;
    private const int MaxPages = 50;
    private const string BrandFamilyPrefix = "brand-";

    private readonly MaxioGateway _maxio;
    private readonly ClaimStore _claims;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<PlanService> _logger;

    public PlanService(MaxioGateway maxio, ClaimStore claims, IReadRepository<CatalogBrand> brands, ILogger<PlanService> logger)
    {
        _maxio = maxio;
        _claims = claims;
        _brands = brands;
        _logger = logger;
    }

    // ---- Plans a shopper can subscribe to -------------------------------------------------------------

    /// <summary>Non-archived products that need no card (a shopper subscribes without card details).</summary>
    public async Task<ListPlansResponse> ListOfferedAsync()
    {
        var (products, truncated) = await ListOfferedProductsAsync();
        var brandNames = (await _brands.ListAsync()).ToDictionary(b => b.Id, b => b.Brand);
        return new ListPlansResponse
        {
            Plans = products.Select(p => ToDto(p, brandNames)).ToList(),
            Truncated = truncated
        };
    }

    /// <summary>The offered plan with this handle; 404 when the app does not offer it.</summary>
    public async Task<Maxio.Product> RequireOfferedByHandleAsync(string? handle)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw BillingException.BadRequest("planHandle is required.");
        var (products, truncated) = await ListOfferedProductsAsync();
        var found = products.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (found != null)
            return found;
        if (truncated)
            throw new BillingException(503, "The plan list is too long to check; try again later.");
        throw BillingException.NotFound($"There is no plan with handle '{handle}' that you can subscribe to.");
    }

    private async Task<(List<Maxio.Product> Products, bool Truncated)> ListOfferedProductsAsync()
    {
        var result = new List<Maxio.Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var current = page;
            var batch = await _maxio.Call((c, ct) => c.Products.ListProducts(
                new ListProductsRequest { Page = current, PerPage = PerPage }, cancellationToken: ct));
            if (batch.Count == 0)
                return (result, false);
            result.AddRange(batch.Select(b => b.Product).Where(IsOffered));
            if (batch.Count < PerPage)
                return (result, false);
        }
        return (result, true);
    }

    private static bool IsOffered(Maxio.Product p) =>
        p.ArchivedAt == null && p.RequireCreditCard != true && !string.IsNullOrEmpty(p.Handle);

    private static PlanDto ToDto(Maxio.Product p, IReadOnlyDictionary<int, string> brandNames)
    {
        var dto = new PlanDto
        {
            Id = p.Id ?? 0,
            Handle = p.Handle ?? string.Empty,
            Name = p.Name ?? string.Empty,
            Description = p.Description,
            Price = p.PriceInCents.HasValue ? p.PriceInCents.Value / 100m : null
        };
        var familyHandle = p.ProductFamily?.Handle;
        if (familyHandle != null && familyHandle.StartsWith(BrandFamilyPrefix, StringComparison.Ordinal)
            && int.TryParse(familyHandle[BrandFamilyPrefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var brandId)
            && brandNames.TryGetValue(brandId, out var name))
        {
            dto.BrandId = brandId;
            dto.Brand = name;
        }
        return dto;
    }

    // ---- Staff: add a plan ------------------------------------------------------------------------------

    public async Task<PlanDto> CreatePlanAsync(CreatePlanRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            throw BillingException.BadRequest("name is required.");
        var handle = Slug(request.Name);
        if (handle.Length == 0)
            throw BillingException.BadRequest("name must contain letters or digits.");
        if (request.Price is null)
            throw BillingException.BadRequest("price is required.");
        var cents = ToCents(request.Price.Value);

        var brand = await ResolveBrandAsync(request);
        var familyId = await EnsureFamilyAsync(brand);

        var claimKey = $"plan:{handle}";
        if (!await _claims.TryClaimAsync(claimKey, _maxio.Token))
            throw BillingException.Conflict($"A plan named '{request.Name.Trim()}' already exists or is being created.");

        Maxio.Product product;
        try
        {
            var response = await _maxio.Write(
                (c, ct) => c.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new Maxio.CreateOrUpdateProductRequest
                    {
                        Product = new Maxio.CreateOrUpdateProduct
                        {
                            Name = request.Name.Trim(),
                            Description = request.Name.Trim(),
                            Handle = handle,
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false
                        }
                    }
                }, cancellationToken: ct),
                async (c, ct) =>
                {
                    try { return await c.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct); }
                    catch (MaxioAdvancedBilling.Core.Exceptions.ApiException ex) when ((int)ex.StatusCode == 404) { return null; }
                });
            product = response.Product;
        }
        catch (BillingException ex) when (ex.StatusCode is >= 400 and < 500)
        {
            await _claims.ReleaseAsync(claimKey, CancellationToken.None);
            throw;
        }
        await _claims.CompleteAsync(claimKey, (product.Id ?? 0).ToString(CultureInfo.InvariantCulture), CancellationToken.None);
        return ToDto(product, new Dictionary<int, string> { [brand.Id] = brand.Brand });
    }

    private async Task<CatalogBrand> ResolveBrandAsync(CreatePlanRequest request)
    {
        if (request.BrandId is int id)
        {
            return await _brands.GetByIdAsync(id)
                ?? throw BillingException.BadRequest($"There is no catalog brand with id {id}.");
        }
        if (!string.IsNullOrWhiteSpace(request.Brand))
        {
            var all = await _brands.ListAsync();
            return all.FirstOrDefault(b => string.Equals(b.Brand, request.Brand.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw BillingException.BadRequest($"There is no catalog brand named '{request.Brand}'.");
        }
        throw BillingException.BadRequest("brandId (or brand) is required: a plan belongs to one of the catalog brands.");
    }

    private async Task<int> EnsureFamilyAsync(CatalogBrand brand)
    {
        var handle = BrandFamilyPrefix + brand.Id.ToString(CultureInfo.InvariantCulture);
        var claimKey = $"family:{brand.Id}";

        async Task<int?> FindAsync(MaxioAdvancedBilling.MaxioAdvancedBillingClient c, CancellationToken ct)
        {
            var families = await c.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct);
            return families.Select(f => f.ProductFamily)
                .FirstOrDefault(f => f != null && string.Equals(f.Handle, handle, StringComparison.OrdinalIgnoreCase))?.Id;
        }

        for (var attempt = 0; attempt < 6; attempt++)
        {
            var existing = await _maxio.Call(FindAsync);
            if (existing != null)
                return existing.Value;

            if (await _claims.TryClaimAsync(claimKey, _maxio.Token))
            {
                try
                {
                    var created = await _maxio.Write(
                        (c, ct) => c.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                        {
                            Body = new Maxio.CreateProductFamilyRequest
                            {
                                ProductFamily = new Maxio.CreateProductFamily { Name = brand.Brand, Handle = handle }
                            }
                        }, cancellationToken: ct),
                        async (c, ct) =>
                        {
                            var id = await FindAsync(c, ct);
                            return id == null ? null : new Maxio.ProductFamilyResponse { ProductFamily = new Maxio.ProductFamily { Id = id, Handle = handle } };
                        });
                    var familyId = created.ProductFamily?.Id
                        ?? throw new BillingException(502, "The billing system did not return the brand's product family.");
                    await _claims.CompleteAsync(claimKey, familyId.ToString(CultureInfo.InvariantCulture), CancellationToken.None);
                    return familyId;
                }
                catch (BillingException ex) when (ex.StatusCode is >= 400 and < 500)
                {
                    // Maybe it exists after all (a racing creator in another process): look again before giving up.
                    await _claims.ReleaseAsync(claimKey, CancellationToken.None);
                    var raced = await _maxio.Call(FindAsync);
                    if (raced != null)
                        return raced.Value;
                    throw;
                }
            }
            await Task.Delay(500, _maxio.Token);
        }
        throw BillingException.Conflict("The brand's product family is being created by another request; try again.");
    }

    // ---- Staff: price a plan in another currency --------------------------------------------------------

    public async Task<CurrencyPriceDto> AddCurrencyPriceAsync(int planId, CreateCurrencyPriceRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Currency))
            throw BillingException.BadRequest("currency is required.");
        if (request.Price is null)
            throw BillingException.BadRequest("price is required.");
        if (request.Price.Value <= 0)
            throw BillingException.BadRequest("price must be greater than zero.");
        if (request.Price.Value != decimal.Truncate(request.Price.Value) || request.Price.Value > int.MaxValue)
            throw BillingException.BadRequest("price must be a whole number of currency units.");
        var currency = request.Currency.Trim().ToUpperInvariant();

        // The plan must be one the app offers.
        var (offered, truncated) = await ListOfferedProductsAsync();
        var plan = offered.FirstOrDefault(p => p.Id == planId);
        if (plan == null)
            throw truncated ? new BillingException(503, "The plan list is too long to check; try again later.")
                            : BillingException.NotFound($"There is no plan with id {planId}.");

        var site = await _maxio.Call((c, ct) => c.Sites.ReadSite(cancellationToken: ct));
        var primary = site.Site.Currency;
        var allowed = site.Site.NonPrimaryCurrencies ?? new List<string>();
        if (string.Equals(primary, currency, StringComparison.OrdinalIgnoreCase))
            throw BillingException.BadRequest($"{currency} is the plan's own currency; it needs no currency price.");
        if (!allowed.Contains(currency, StringComparer.OrdinalIgnoreCase))
            throw BillingException.BadRequest(allowed.Count == 0
                ? $"{currency} is not set up: the billing site defines no currency besides {primary}."
                : $"{currency} is not set up on the billing site. Available: {string.Join(", ", allowed)}.");

        var product = await _maxio.Call((c, ct) => c.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: ct));
        var pricePointId = product.Product.DefaultProductPricePointId
            ?? throw BillingException.Conflict("The plan has no default price point to price.");

        var claimKey = $"currency:{planId}:{currency}";
        if (!await _claims.TryClaimAsync(claimKey, _maxio.Token))
            throw BillingException.Conflict($"The plan is already priced in {currency} or is being priced.");

        try
        {
            var created = await _maxio.Call((c, ct) => c.ProductPricePoints.CreateProductCurrencyPrices(
                new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new Maxio.CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new List<Maxio.CreateProductCurrencyPrice>
                        {
                            new() { Currency = currency, Price = (int)request.Price.Value, Role = CurrencyPriceRole.Baseline }
                        }
                    }
                }, cancellationToken: ct));
            await _claims.CompleteAsync(claimKey, "done", CancellationToken.None);
            var price = created.CurrencyPrices.FirstOrDefault(p => string.Equals(p.Currency, currency, StringComparison.OrdinalIgnoreCase));
            return new CurrencyPriceDto { PlanId = planId, Currency = currency, Price = price?.Price, FormattedPrice = price?.FormattedPrice };
        }
        catch (BillingException ex) when (ex.StatusCode is >= 400 and < 500)
        {
            await _claims.ReleaseAsync(claimKey, CancellationToken.None);
            throw;
        }
        catch (BillingException ex) when (ex.StatusCode is 502 or 504)
        {
            // Unknown outcome: re-read the price point before answering.
            var settled = await SettleCurrencyPriceAsync(pricePointId, planId, currency);
            if (settled != null)
            {
                await _claims.CompleteAsync(claimKey, "done", CancellationToken.None);
                return settled;
            }
            throw;
        }
    }

    private async Task<CurrencyPriceDto?> SettleCurrencyPriceAsync(int pricePointId, int planId, string currency)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var point = await _maxio.Client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = planId,
                PricePointId = pricePointId,
                CurrencyPrices = true
            }, cancellationToken: cts.Token);
            var found = point.PricePoint?.CurrencyPrices?.FirstOrDefault(p => string.Equals(p.Currency, currency, StringComparison.OrdinalIgnoreCase));
            return found == null ? null : new CurrencyPriceDto { PlanId = planId, Currency = currency, Price = found.Price, FormattedPrice = found.FormattedPrice };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not settle the currency price outcome");
            return null;
        }
    }

    // ---- helpers ------------------------------------------------------------------------------------------

    private static long ToCents(decimal price)
    {
        if (price <= 0)
            throw BillingException.BadRequest("price must be greater than zero.");
        var cents = price * 100m;
        if (cents != decimal.Truncate(cents) || cents > long.MaxValue / 2)
            throw BillingException.BadRequest("price must have at most two decimal places.");
        return (long)cents;
    }

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.Trim().ToLowerInvariant())
            sb.Append(ch is (>= 'a' and <= 'z') or (>= '0' and <= '9') ? ch : '-');
        return Regex.Replace(sb.ToString(), "-+", "-").Trim('-');
    }
}
