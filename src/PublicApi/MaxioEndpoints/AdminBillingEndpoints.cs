using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

/// <summary>Staff (Administrators role) billing endpoints: add plans, price in another currency, set next billing date.</summary>
public class AdminBillingEndpoints : IEndpoint
{
    private const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    private const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = Admin, AuthenticationSchemes = Scheme)] async (CreatePlanRequest request, MaxioGateway g, CatalogContext db,
                IReadRepository<CatalogBrand> brands, HttpContext ctx) =>
                await CreatePlan(request, g, db, brands, ctx.RequestAborted))
            .WithTags("AdminBillingEndpoints");

        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = Admin, AuthenticationSchemes = Scheme)] async (int planId, CurrencyPriceRequest request, MaxioGateway g, HttpContext ctx) =>
                await AddCurrencyPrice(planId, request, g, ctx.RequestAborted))
            .WithTags("AdminBillingEndpoints");

        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = Admin, AuthenticationSchemes = Scheme)] async (int subscriptionId, NextBillingDateRequest request, MaxioGateway g, HttpContext ctx) =>
                await SetNextBillingDate(subscriptionId, request, g, ctx.RequestAborted))
            .WithTags("AdminBillingEndpoints");
    }

    private static string Slug(string s) => Regex.Replace(s.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    private static async Task<IResult> CreatePlan(CreatePlanRequest request, MaxioGateway g, CatalogContext db,
        IReadRepository<CatalogBrand> brandRepo, CancellationToken requestAborted)
    {
        // shape
        if (request == null || string.IsNullOrWhiteSpace(request.Name))
            return MaxioGateway.Error(400, "name is required.");
        if (request.MonthlyPrice is not { } price || price <= 0 || decimal.Round(price, 2) != price)
            return MaxioGateway.Error(400, "monthlyPrice is required: a positive amount with at most 2 decimals.");
        if ((request.CatalogBrandId == null) == string.IsNullOrWhiteSpace(request.Brand))
            return MaxioGateway.Error(400, "Give exactly one of catalogBrandId or brand.");
        var name = request.Name.Trim();

        // the brand must be one of the shop's catalog brands: only the app can judge that
        var catalogBrands = await brandRepo.ListAsync(requestAborted);
        var brand = request.CatalogBrandId != null
            ? catalogBrands.FirstOrDefault(b => b.Id == request.CatalogBrandId)
            : catalogBrands.FirstOrDefault(b => string.Equals(b.Brand, request.Brand!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brand == null)
            return MaxioGateway.Error(400, "The brand is not one of the shop's catalog brands.");

        // claim before the SDK call: a concurrent identical create is stopped here
        var normName = name.ToLowerInvariant();
        db.MaxioPlanClaims.Add(new MaxioPlanClaim { CatalogBrandId = brand.Id, PlanName = normName, ClaimedAtUtc = DateTime.UtcNow });
        try
        {
            await db.SaveChangesAsync(requestAborted);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            db.ChangeTracker.Clear();
            return MaxioGateway.Error(409, "This plan is already being created.");
        }

        var handle = $"{Slug(brand.Brand)}-{Slug(name)}";
        try
        {
            return await g.RunAsync("create-plan", requestAborted, async ct =>
            {
                var families = await g.Client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), g.Opts(false), ct);
                var family = families.Select(f => f.ProductFamily)
                    .FirstOrDefault(f => f?.Id != null && string.Equals(f.Name, brand.Brand, StringComparison.OrdinalIgnoreCase));
                var familyId = family?.Id;
                if (familyId == null)
                {
                    var made = await g.Client.ProductFamilies.CreateProductFamily(
                        new CreateProductFamilyOperationRequest
                        {
                            Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Brand } }
                        }, g.Opts(true), ct);
                    familyId = made.ProductFamily?.Id ?? throw new InvalidOperationException("Maxio returned no product family.");
                }

                var created = await g.Client.Products.CreateProduct(
                    new CreateProductRequest
                    {
                        ProductFamilyId = familyId.Value.ToString(CultureInfo.InvariantCulture),
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = name,
                                Handle = handle,
                                Description = name,
                                PriceInCents = (long)decimal.Round(price * 100m),
                                Interval = 1,
                                IntervalUnit = IntervalUnit.Month,
                            }
                        }
                    }, g.Opts(true), ct);
                var product = created.Product ?? throw new InvalidOperationException("Maxio returned no product.");
                return Results.Created($"api/admin/plans/{product.Id}", PlanDto.From(product));
            },
            // connection failed after Maxio may have created it: look it up by its deterministic handle
            async ct =>
            {
                var found = await g.Client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, g.Opts(false), ct);
                return found.Product == null ? null : Results.Created($"api/admin/plans/{found.Product.Id}", PlanDto.From(found.Product));
            });
        }
        finally
        {
            db.ChangeTracker.Clear();
            var claim = await db.MaxioPlanClaims.FindAsync(new object[] { brand.Id, normName }, CancellationToken.None);
            if (claim != null)
            {
                db.MaxioPlanClaims.Remove(claim);
                await db.SaveChangesAsync(CancellationToken.None);
            }
        }
    }

    private static async Task<IResult> AddCurrencyPrice(int planId, CurrencyPriceRequest request, MaxioGateway g, CancellationToken requestAborted)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Currency) || !Regex.IsMatch(request.Currency.Trim(), "^[A-Za-z]{3}$"))
            return MaxioGateway.Error(400, "currency is required as a 3-letter code.");
        if (request.Price is not { } price || price <= 0 || decimal.Round(price, 2) != price)
            return MaxioGateway.Error(400, "price is required: a positive amount with at most 2 decimals.");
        var currency = request.Currency.Trim().ToUpperInvariant();

        return await g.RunAsync("add-currency-price", requestAborted, async ct =>
        {
            // the plan's price point is an input to the write, not a pre-check
            var product = (await g.Client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, g.Opts(false), ct)).Product;
            var pricePointId = product?.DefaultProductPricePointId;
            if (pricePointId == null) return MaxioGateway.Error(422, "The plan has no price point to price.");

            var created = await g.Client.ProductPricePoints.CreateProductCurrencyPrices(
                new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId.Value,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new[]
                        {
                            new CreateProductCurrencyPrice
                            {
                                Currency = currency,
                                Price = (int)Math.Floor(price),
                                Role = CurrencyPriceRole.Baseline
                            }
                        }
                    }
                }, g.Opts(true), ct);
            var prices = created.CurrencyPrices;

            // the create model takes whole units; an exact fractional price is then set with the update
            if (price != Math.Floor(price))
            {
                var id = prices.FirstOrDefault(p => string.Equals(p.Currency, currency, StringComparison.OrdinalIgnoreCase))?.Id
                    ?? throw new InvalidOperationException("Maxio returned no currency price id.");
                prices = (await g.Client.ProductPricePoints.UpdateProductCurrencyPrices(
                    new UpdateProductCurrencyPricesRequest
                    {
                        ProductPricePointId = pricePointId.Value,
                        Body = new UpdateCurrencyPricesRequest
                        {
                            CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = id, Price = (double)price } }
                        }
                    }, g.Opts(true), ct)).CurrencyPrices;
            }
            return Results.Created($"api/admin/plans/{planId}/currency-prices",
                new
                {
                    planId,
                    currencyPrices = prices.Select(p => new { p.Id, p.Currency, p.Price, role = p.Role?.Value })
                });
        });
    }

    private static async Task<IResult> SetNextBillingDate(int subscriptionId, NextBillingDateRequest request, MaxioGateway g, CancellationToken requestAborted)
    {
        if (!DateOnly.TryParseExact(request?.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            return MaxioGateway.Error(400, "date is required as YYYY-MM-DD.");
        // noon UTC: a bare date means noon in the site's zone, so noon avoids sliding to a neighbouring day
        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);

        return await g.RunAsync("set-next-billing-date", requestAborted, async ct =>
        {
            var r = await g.Client.Subscriptions.UpdateSubscription(
                new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = subscriptionId,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
                }, g.Opts(true), ct);
            var sub = r.Subscription;
            if (sub == null) return MaxioGateway.Error(502, "The billing provider returned no subscription.");
            return Results.Ok(new
            {
                subscriptionId,
                nextBillingDate = day.ToString("yyyy-MM-dd"),
                currentPeriodEndsAt = sub.CurrentPeriodEndsAt,
                nextAssessmentAt = sub.NextAssessmentAt,
                state = sub.State?.Value
            });
        });
    }
}
