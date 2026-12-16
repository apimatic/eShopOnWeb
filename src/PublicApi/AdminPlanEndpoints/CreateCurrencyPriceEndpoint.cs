using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.AdminPlanEndpoints;

public sealed class CreateCurrencyPriceRequest
{
    public string? Currency { get; set; }
    public decimal Price { get; set; }
}

/// <summary>
/// Prices one of the shop's Maxio plans in another currency.
/// </summary>
public class CreateCurrencyPriceEndpoint : IEndpoint<IResult, CreateCurrencyPriceRequest>
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioBillingService _billing;
    private readonly MaxioClaimStore _claims;

    public CreateCurrencyPriceEndpoint(
        MaxioAdvancedBillingClient client,
        MaxioBillingService billing,
        MaxioClaimStore claims)
    {
        _client = client;
        _billing = billing;
        _claims = claims;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int planId, CreateCurrencyPriceRequest request, CancellationToken cancellationToken) =>
                await HandleAsync(planId, request, cancellationToken))
            .Produces(StatusCodes.Status200OK)
            .WithTags("AdminPlanEndpoints");
    }

    public Task<IResult> HandleAsync(CreateCurrencyPriceRequest request) =>
        HandleAsync(0, request, CancellationToken.None);

    public async Task<IResult> HandleAsync(
        int planId,
        CreateCurrencyPriceRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Currency))
        {
            return MaxioResults.Fail(400, "currency is required.");
        }

        if (request.Price < 0)
        {
            return MaxioResults.Fail(400, "price must be zero or greater.");
        }

        var currency = request.Currency.Trim().ToUpperInvariant();
        var priceInCents = MaxioText.ToCents(request.Price);
        if (priceInCents > int.MaxValue)
        {
            return MaxioResults.Fail(400, "price is too large.");
        }

        try
        {
            var admin = await _billing.GetShopperAsync(cancellationToken);
            var site = await _billing.ReadSiteAsync(cancellationToken);
            var currencies = new List<string>();
            if (!string.IsNullOrWhiteSpace(site.Currency))
            {
                currencies.Add(site.Currency!);
            }

            if (site.NonPrimaryCurrencies is not null)
            {
                currencies.AddRange(site.NonPrimaryCurrencies);
            }

            if (!currencies.Any(item => string.Equals(item, currency, StringComparison.OrdinalIgnoreCase)))
            {
                return MaxioResults.Fail(400, $"Currency '{currency}' is not defined for this site.");
            }

            var (plans, _) = await _billing.ListPlansAsync(cancellationToken);
            var product = plans.FirstOrDefault(item => item.Id == planId);
            if (product is null)
            {
                return MaxioResults.Fail(404, "Plan not found.");
            }

            var claimKey = MaxioClaimStore.ComputeKey(
                "plans.currency-price",
                admin.Key,
                planId.ToString(CultureInfo.InvariantCulture),
                currency,
                request.Price.ToString(CultureInfo.InvariantCulture));
            var claim = await _claims.AcquireAsync(claimKey, "plans.currency-price", cancellationToken);
            if (!claim.Acquired)
            {
                return MaxioResults.Fail(409, "This currency price request has already been processed.");
            }

            try
            {
                var (pricePoints, truncated) = await _billing.ListPricePointsAsync(
                    planId, includeCurrencyPrices: false, cancellationToken);
                if (truncated)
                {
                    await _claims.ReleaseAsync(claimKey, cancellationToken);
                    return MaxioResults.Fail(502, "Maxio returned too many price points to resolve the default.");
                }

                var defaultPricePoint = pricePoints.FirstOrDefault(point =>
                        point.Id == product.DefaultProductPricePointId)
                    ?? pricePoints.FirstOrDefault(point => point.Type == PricePointType.Default);

                if (defaultPricePoint?.Id is null)
                {
                    await _claims.ReleaseAsync(claimKey, cancellationToken);
                    return MaxioResults.Fail(400, "The plan has no default price point to price.");
                }

                if (defaultPricePoint.Type == PricePointType.Custom)
                {
                    await _claims.ReleaseAsync(claimKey, cancellationToken);
                    return MaxioResults.Fail(400, "Custom price points cannot be priced in another currency.");
                }

                if (defaultPricePoint.TrialPriceInCents is not null
                    || defaultPricePoint.InitialChargeInCents is not null)
                {
                    await _claims.ReleaseAsync(claimKey, cancellationToken);
                    return MaxioResults.Fail(400,
                        "The plan's price point defines a trial or initial charge; a currency price is required for every role.");
                }

                var pricePointId = defaultPricePoint.Id.Value;
                if (defaultPricePoint.UseSiteExchangeRate == true)
                {
                    var fixedResponse = await _client.ProductPricePoints.CreateProductPricePoint(
                        new CreateProductPricePointOperationRequest
                        {
                            ProductId = ProductId.Int(planId),
                            Body = new CreateProductPricePointRequest
                            {
                                PricePoint = new CreateProductPricePoint
                                {
                                    Name = $"{product.Name} {currency}",
                                    Handle = $"{MaxioText.Slug(product.Name ?? "plan")}-{claimKey[..8]}",
                                    PriceInCents = defaultPricePoint.PriceInCents ?? 0,
                                    Interval = defaultPricePoint.Interval ?? 1,
                                    IntervalUnit = defaultPricePoint.IntervalUnit ?? IntervalUnit.Month,
                                    UseSiteExchangeRate = false
                                }
                            }
                        },
                        requestOptions: MaxioRequestOptions.NoRetries, cancellationToken: cancellationToken);

                    var fixedPoint = fixedResponse.PricePoint;
                    if (fixedPoint.Id is null)
                    {
                        await _claims.ReleaseAsync(claimKey, cancellationToken);
                        return MaxioResults.Fail(502, "Maxio did not return the new price point id.");
                    }

                    pricePointId = fixedPoint.Id.Value;
                    await _client.ProductPricePoints.PromoteProductPricePointToDefault(
                        new PromoteProductPricePointToDefaultRequest
                        {
                            ProductId = planId,
                            PricePointId = pricePointId
                        },
                        requestOptions: MaxioRequestOptions.NoRetries, cancellationToken: cancellationToken);
                }

                var response = await _client.ProductPricePoints.CreateProductCurrencyPrices(
                    new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = new[]
                            {
                                new CreateProductCurrencyPrice
                                {
                                    Currency = currency,
                                    Price = (int)priceInCents,
                                    Role = CurrencyPriceRole.Baseline
                                }
                            }
                        }
                    },
                    requestOptions: MaxioRequestOptions.NoRetries, cancellationToken: cancellationToken);

                var created = response.CurrencyPrices.FirstOrDefault();
                await _claims.CompleteAsync(claimKey, created?.Id?.ToString(), cancellationToken);

                return Results.Ok(new
                {
                    planId,
                    productPricePointId = pricePointId,
                    currency = created?.Currency ?? currency,
                    price = created?.Price,
                    formattedPrice = created?.FormattedPrice
                });
            }
            catch (ApiException<CreateProductPricePointError> exception)
            {
                await _claims.ReleaseAsync(claimKey, cancellationToken);
                return exception.Error.TryGetProductPricePointErrorResponseCreateProductPricePoint(out var body)
                    ? MaxioResults.ProviderFailure(exception.StatusCode, MaxioResults.Describe(body))
                    : MaxioResults.FromException(exception);
            }
            catch (ApiException<CreateProductCurrencyPricesError> exception)
            {
                await _claims.ReleaseAsync(claimKey, cancellationToken);
                return exception.Error.TryGetErrorArrayMapResponseModel(out var body)
                    ? MaxioResults.ProviderFailure(exception.StatusCode, MaxioResults.Describe(body))
                    : MaxioResults.FromException(exception);
            }
            catch (ApiException<RawError> exception)
            {
                await _claims.ReleaseAsync(claimKey, cancellationToken);
                return MaxioResults.ProviderFailure(exception.StatusCode, MaxioResults.Describe(exception.Error));
            }
            catch (SdkConnectionException)
            {
                var (existingPricePointId, existingPrice) = await TryFindCurrencyPriceAsync(
                    planId, currency, cancellationToken);
                if (existingPricePointId is not null)
                {
                    await _claims.CompleteAsync(claimKey, existingPrice?.Id?.ToString(), cancellationToken);
                    return Results.Ok(new
                    {
                        planId,
                        productPricePointId = existingPricePointId,
                        currency = existingPrice?.Currency ?? currency,
                        price = existingPrice?.Price,
                        formattedPrice = existingPrice?.FormattedPrice
                    });
                }

                return MaxioResults.Fail(502,
                    "Maxio did not confirm the currency price. The request may still be processed.");
            }
            catch (Exception exception)
            {
                await _claims.ReleaseAsync(claimKey, cancellationToken);
                return MaxioResults.FromException(exception);
            }
        }
        catch (Exception exception)
        {
            return MaxioResults.FromException(exception);
        }
    }

    private async Task<(int? PricePointId, CurrencyPrice? Price)> TryFindCurrencyPriceAsync(
        int planId,
        string currency,
        CancellationToken cancellationToken)
    {
        try
        {
            var (pricePoints, _) = await _billing.ListPricePointsAsync(
                planId, includeCurrencyPrices: true, cancellationToken);
            foreach (var pricePoint in pricePoints)
            {
                var match = pricePoint.CurrencyPrices?.FirstOrDefault(price =>
                    string.Equals(price.Currency, currency, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                {
                    return (pricePoint.Id, match);
                }
            }
        }
        catch (Exception)
        {
            return (null, null);
        }

        return (null, null);
    }
}
