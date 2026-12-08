using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

// Staff (administrator) features: plans, currency prices, next billing date.
public partial class BillingService
{
    private static string Slug(string name)
    {
        var s = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return s.Length == 0 ? "plan" : s;
    }

    public Task<PlanDto> CreatePlanAsync(CreatePlanRequest request, CancellationToken ct) =>
        Bounded("create plan", async t =>
        {
            if (string.IsNullOrWhiteSpace(request.Name)) throw new BillingException(400, "name is required.");
            if (request.MonthlyPrice is not decimal price || price <= 0 || decimal.Round(price, 2) != price)
                throw new BillingException(400, "monthlyPrice must be greater than zero with at most two decimals.");
            if (request.BrandId is not int brandId) throw new BillingException(400, "brandId is required.");
            var brand = await _brands.GetByIdAsync(brandId, t)
                ?? throw new BillingException(422, $"Brand {brandId} is not in the catalog.");

            var familyHandle = FamilyPrefix + brand.Id;
            var handle = $"plan-{brand.Id}-{Slug(request.Name)}";
            await EnsureFamilyAsync(brand, familyHandle, t);

            if (await ProductExistsAsync(handle, t))
                throw new BillingException(409, $"A plan with handle '{handle}' already exists.");

            var name = request.Name.Trim();
            var product = await Claimed($"plan:{handle}", async () =>
            {
                try
                {
                    return (await _maxio.Products.CreateProduct(new CreateProductRequest
                    {
                        ProductFamilyId = "handle:" + familyHandle,
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = name,
                                Description = $"{name} ({brand.Brand})",
                                PriceInCents = (long)(price * 100m),
                                Interval = 1,
                                IntervalUnit = IntervalUnit.Month,
                                Handle = handle,
                                RequireCreditCard = false,
                            },
                        },
                    }, NoRetry, t)).Product;
                }
                catch (SdkConnectionException)
                {
                    if (!await ProductExistsAsync(handle, t)) throw;
                    return (await _maxio.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t)).Product;
                }
            }) ?? throw new BillingException(502, "Maxio did not return the new plan.");
            _logger.LogInformation("Created plan {Handle} (product {Id})", handle, product.Id);
            return ToPlanDto(product, brand);
        }, ct);

    private async Task<bool> ProductExistsAsync(string handle, CancellationToken t)
    {
        try
        {
            await _maxio.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t);
            return true;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404) { return false; }
    }

    private async Task<bool> FamilyExistsAsync(string familyHandle, CancellationToken t)
    {
        var families = await _maxio.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t);
        return families.Any(f => f.ProductFamily?.Handle == familyHandle);
    }

    private async Task EnsureFamilyAsync(CatalogBrand brand, string familyHandle, CancellationToken t)
    {
        if (await FamilyExistsAsync(familyHandle, t)) return;
        try
        {
            await Claimed($"family:{familyHandle}", async () =>
            {
                try
                {
                    await _maxio.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                    {
                        Body = new CreateProductFamilyRequest
                        {
                            ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = familyHandle },
                        },
                    }, NoRetry, t);
                }
                catch (SdkConnectionException)
                {
                    if (!await FamilyExistsAsync(familyHandle, t)) throw;
                }
                return true;
            });
        }
        catch (BillingException ex) when (ex.StatusCode == 409)
        {
            // another staff request is creating the same family; carry on if it exists by now
            if (!await FamilyExistsAsync(familyHandle, t)) throw;
        }
    }

    // ---------------------------------------------------------------- currency price

    public Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, CurrencyPriceRequest request, CancellationToken ct) =>
        Bounded("currency price", async t =>
        {
            if (string.IsNullOrWhiteSpace(request.Currency)) throw new BillingException(400, "currency is required.");
            if (request.Price is not decimal price || price <= 0) throw new BillingException(400, "price must be greater than zero.");
            var currency = request.Currency.Trim().ToUpperInvariant();

            var (offering, _) = await ReadOfferingAsync(t);
            var product = offering.FirstOrDefault(o => o.Product.Id == planId)?.Product
                ?? throw new BillingException(404, "Plan not found.");

            var site = await ReadSiteAsync(t);
            var allowed = site.NonPrimaryCurrencies ?? new List<string>();
            if (!allowed.Contains(currency, StringComparer.OrdinalIgnoreCase))
                throw new BillingException(422, $"{currency} is not a currency enabled on the billing site (enabled besides the main currency: {(allowed.Count == 0 ? "none" : string.Join(", ", allowed))}).");

            return await Claimed($"currency:{planId}:{currency}", async () =>
            {
                var pricePointId = product.DefaultProductPricePointId
                    ?? throw new BillingException(502, "The plan has no default price point.");
                var pp = (await _maxio.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                {
                    ProductId = planId,
                    PricePointId = pricePointId,
                    CurrencyPrices = true,
                }, cancellationToken: t)).PricePoint;

                // REQUIRED STATES: with the site exchange rate in use, currency prices are computed; a fixed
                // price point has to be the default before a fixed currency price counts.
                if (pp.UseSiteExchangeRate == true)
                {
                    var fixedPoint = (await _maxio.ProductPricePoints.CreateProductPricePoint(new CreateProductPricePointOperationRequest
                    {
                        ProductId = planId,
                        Body = new CreateProductPricePointRequest
                        {
                            PricePoint = new CreateProductPricePoint
                            {
                                Name = "Fixed currency prices",
                                Handle = $"{product.Handle}-fixed-{DateTime.UtcNow:yyyyMMddHHmmss}",
                                PriceInCents = pp.PriceInCents ?? product.PriceInCents ?? 0,
                                Interval = pp.Interval ?? product.Interval ?? 1,
                                IntervalUnit = pp.IntervalUnit ?? product.IntervalUnit ?? IntervalUnit.Month,
                                UseSiteExchangeRate = false,
                            },
                        },
                    }, NoRetry, t)).PricePoint;
                    var fixedId = fixedPoint.Id ?? throw new BillingException(502, "Maxio did not return the new price point.");
                    await _maxio.ProductPricePoints.PromoteProductPricePointToDefault(new PromoteProductPricePointToDefaultRequest
                    {
                        ProductId = planId,
                        PricePointId = fixedId,
                    }, NoRetry, t);
                    pp = (await _maxio.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                    {
                        ProductId = planId,
                        PricePointId = fixedId,
                        CurrencyPrices = true,
                    }, cancellationToken: t)).PricePoint;
                }
                var ppId = pp.Id ?? throw new BillingException(502, "Maxio did not return the price point.");

                var existing = pp.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
                if (existing?.Id is int existingId)
                {
                    await _maxio.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = ppId,
                        Body = new UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = existingId, Price = (double)price } },
                        },
                    }, NoRetry, t);
                }
                else
                {
                    if (decimal.Truncate(price) != price)
                        throw new BillingException(422, "A new currency price must be a whole amount.");
                    await _maxio.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = ppId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = new[]
                            {
                                new CreateProductCurrencyPrice { Currency = currency, Price = (int)price, Role = CurrencyPriceRole.Baseline },
                            },
                        },
                    }, NoRetry, t);
                }
                return new CurrencyPriceDto { PlanId = planId, Currency = currency, Price = price };
            });
        }, ct);

    // ---------------------------------------------------------------- next billing date

    public Task<SubscriptionDto> SetNextBillingDateAsync(int id, DateOnly date, CancellationToken ct) =>
        Bounded("set next billing date", async t =>
        {
            var sub = await ReadSubscriptionAsync(id, t);
            var offset = sub.CreatedAt?.Offset ?? TimeSpan.Zero;
            // A date-only value is read as noon site time; use noon so the instant stays on that calendar day.
            var at = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), offset);
            if (at <= DateTimeOffset.UtcNow)
                throw new BillingException(422, "The next billing date must be in the future.");

            // REQUIRED STATES: a paused or cancelled subscription is not billed on any date.
            if (sub.State == SubscriptionState.OnHold) await ResumeCall(id, t);
            else if (IsRestartable(sub)) await ReactivateCall(id, t);

            try
            {
                await _maxio.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } },
                }, NoRetry, t);
            }
            catch (ApiException<UpdateSubscriptionError> ex) when ((int)ex.StatusCode == 422)
            {
                throw new BillingException(422, $"Maxio refused the date: {Reason(ex)}", ex);
            }
            catch (SdkConnectionException)
            {
                var now = await ReadSubscriptionAsync(id, t);
                if (now.CurrentPeriodEndsAt != at) throw;
            }
            return await ToDtoAsync(await ReadSubscriptionAsync(id, t), t);
        }, ct);
}
