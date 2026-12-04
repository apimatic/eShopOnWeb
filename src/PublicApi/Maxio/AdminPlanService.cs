using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

/// <summary>Staff operations on plans.</summary>
public class AdminPlanService
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly PlanCatalog _plans;
    private readonly ClaimStore _claims;
    private readonly IRepository<CatalogBrand> _brands;

    public AdminPlanService(MaxioAdvancedBillingClient client, PlanCatalog plans, ClaimStore claims, IRepository<CatalogBrand> brands)
    {
        _client = client;
        _plans = plans;
        _claims = claims;
        _brands = brands;
    }

    public async Task<Plan> CreatePlanAsync(string? name, decimal monthlyPrice, int catalogBrandId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new BillingException(422, "A plan name is required.");
        if (monthlyPrice <= 0 || decimal.Round(monthlyPrice, 2) != monthlyPrice)
            throw new BillingException(422, "monthlyPrice must be greater than zero with at most two decimals.");

        // The brand must be one of the shop's catalog brands; nothing is sent to Maxio otherwise.
        var brand = await _brands.GetByIdAsync(catalogBrandId, ct)
            ?? throw new BillingException(422, $"Brand {catalogBrandId} is not in the catalog.");

        var familyId = await EnsureFamilyAsync(brand, ct);
        var handle = Slug(brand.Brand) + "-" + Slug(name);
        var claimKey = $"plan:{handle}";
        if (!await _claims.TryClaimAsync(claimKey, ct))
            throw new BillingException(409, "This plan is already being created; retry in a moment.");

        try
        {
            Product? created;
            try
            {
                var response = await MaxioCall.Run<ProductResponse, MaxioAdvancedBilling.Errors.CreateProductError>(
                    () => _client.Products.CreateProduct(new CreateProductRequest
                    {
                        ProductFamilyId = familyId.ToString(),
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = name.Trim(),
                                Handle = handle,
                                Description = name.Trim(),
                                PriceInCents = (long)(monthlyPrice * 100m),
                                Interval = 1,
                                IntervalUnit = IntervalUnit.Month,
                                RequireCreditCard = false, // plans are subscribed to without card details
                            },
                        },
                    }, cancellationToken: ct),
                    e => e.TryGetErrorListResponse1(out var l) ? MaxioCall.Join(l.Errors) : null);
                created = response.Product;
            }
            catch (BillingException ex) when (ex.InnerException is SdkConnectionException)
            {
                // May have landed: re-read by the handle we chose.
                try
                {
                    var found = await MaxioCall.Run(() => _client.Products.ReadProductByHandle(
                        new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct));
                    created = found.Product;
                }
                catch (BillingException) { throw ex; }
            }

            if (created?.Id is null)
                throw new BillingException(502, "The billing system did not return the new plan.");

            return new Plan(created.Id.Value, created.Handle ?? handle, created.Name ?? name.Trim(), monthlyPrice, 1, "month",
                brand.Id, brand.Brand, familyId, created.DefaultProductPricePointId);
        }
        finally
        {
            await _claims.ReleaseAsync(claimKey);
        }
    }

    private async Task<int> EnsureFamilyAsync(CatalogBrand brand, CancellationToken ct)
    {
        async Task<int?> Find()
        {
            var families = await MaxioCall.Run(() => _client.ProductFamilies.ListProductFamilies(
                new ListProductFamiliesRequest(), cancellationToken: ct));
            return families
                .Select(f => f.ProductFamily)
                .FirstOrDefault(f => f?.Id is not null && f.ArchivedAt is null &&
                                     string.Equals(f.Name, brand.Brand, StringComparison.OrdinalIgnoreCase))?.Id;
        }

        var existing = await Find();
        if (existing is not null) return existing.Value;

        var claimKey = $"family:{brand.Id}";
        if (!await _claims.TryClaimAsync(claimKey, ct))
        {
            await Task.Delay(1000, ct);
            return await Find() ?? throw new BillingException(409, "The brand is being set up; retry in a moment.");
        }

        try
        {
            try
            {
                var created = await MaxioCall.Run<ProductFamilyResponse, MaxioAdvancedBilling.Errors.CreateProductFamilyError>(
                    () => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest
                        {
                            ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = "brand-" + Slug(brand.Brand) },
                        },
                    }, cancellationToken: ct),
                    e => e.TryGetErrorListResponse1(out var l) ? MaxioCall.Join(l.Errors) : null);
                return created.ProductFamily?.Id ?? throw new BillingException(502, "The billing system did not return the brand's product family.");
            }
            catch (BillingException ex) when (ex.InnerException is SdkConnectionException)
            {
                return await Find() ?? throw ex;
            }
        }
        finally
        {
            await _claims.ReleaseAsync(claimKey);
        }
    }

    public async Task<CurrencyPriceDto> AddCurrencyPriceAsync(int planId, string? currency, decimal price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency))
            throw new BillingException(422, "A currency is required.");
        if (price <= 0 || decimal.Round(price, 0) != price || price > int.MaxValue)
            throw new BillingException(422, "price must be a whole number of currency units greater than zero (the billing system's currency price is a whole number).");
        var code = currency.Trim().ToUpperInvariant();

        var plan = await _plans.RequireByIdAsync(planId, ct);
        if (plan.DefaultPricePointId is null)
            throw new BillingException(422, "The plan has no price point to add a currency price to.");

        // Only currencies the account defines may be priced; the primary currency is the plan's own price.
        var site = (await MaxioCall.Run(() => _client.Sites.ReadSite(cancellationToken: ct))).Site;
        if (string.Equals(site.Currency, code, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{code} is the account's main currency; the plan is already priced in it.");
        if (site.NonPrimaryCurrencies is null || !site.NonPrimaryCurrencies.Contains(code, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(422, $"{code} is not a currency enabled for this account.");

        var pricePoint = (await MaxioCall.Run(() => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
        {
            ProductId = plan.Id,
            PricePointId = plan.DefaultPricePointId.Value,
            CurrencyPrices = true,
        }, cancellationToken: ct))).PricePoint;

        if ((pricePoint.TrialPriceInCents ?? 0) != 0 || (pricePoint.InitialChargeInCents ?? 0) != 0)
            throw new BillingException(422, "The plan has a trial or setup price, which needs prices this request does not carry.");
        if (pricePoint.CurrencyPrices?.Any(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase)) == true)
            throw new BillingException(409, $"The plan already has a {code} price.");

        var claimKey = $"price:{plan.Id}:{code}";
        if (!await _claims.TryClaimAsync(claimKey, ct))
            throw new BillingException(409, "This currency price is already being created; retry in a moment.");

        try
        {
            await MaxioCall.Run<CurrencyPricesResponse, MaxioAdvancedBilling.Errors.CreateProductCurrencyPricesError>(
                () => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = plan.DefaultPricePointId.Value,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices =
                        [
                            new CreateProductCurrencyPrice { Currency = code, Price = ToWireUnits(price), Role = CurrencyPriceRole.Baseline },
                        ],
                    },
                }, cancellationToken: ct),
                e => e.TryGetErrorArrayMapResponse1(out var m) ? m.ToString() : null);
        }
        catch (BillingException ex) when (ex.InnerException is SdkConnectionException)
        {
            // May have landed: re-read the price point and look for the currency.
            var again = (await MaxioCall.Run(() => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = plan.Id,
                PricePointId = plan.DefaultPricePointId.Value,
                CurrencyPrices = true,
            }, cancellationToken: ct))).PricePoint;
            if (again.CurrencyPrices?.Any(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase)) != true) throw;
        }
        finally
        {
            await _claims.ReleaseAsync(claimKey);
        }

        return new CurrencyPriceDto(plan.Id, code, price);
    }

    // CreateProductCurrencyPrice.Price is an int in whole currency units (UNVERIFIED: the sandbox site defines no
    // non-primary currency, so the unit could not be probed; Maxio shows these prices as e.g. 10.00).
    private static int ToWireUnits(decimal price) => checked((int)(price));

    private static string Slug(string text)
    {
        var sb = new StringBuilder();
        foreach (var ch in text.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            sb.Append(char.IsLetterOrDigit(ch) && ch < 128 ? ch : '-');
        }
        var slug = Regex.Replace(sb.ToString(), "-{2,}", "-").Trim('-');
        return slug.Length == 0 ? "plan" : slug;
    }
}
