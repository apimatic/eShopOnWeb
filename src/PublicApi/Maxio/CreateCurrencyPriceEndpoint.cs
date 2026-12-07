using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Data;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public class CreateCurrencyPriceEndpoint : IEndpoint<IResult, CreateCurrencyPriceCommand>
{
    private readonly MaxioApiService _api;
    private readonly MaxioClaimStore _claims;
    private readonly IHttpContextAccessor _http;

    public CreateCurrencyPriceEndpoint(
        MaxioApiService api,
        MaxioClaimStore claims,
        IHttpContextAccessor http)
    {
        _api = api;
        _claims = claims;
        _http = http;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS,
                    AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (int planId, CreateCurrencyPriceRequest request) =>
                    await HandleAsync(new CreateCurrencyPriceCommand { PlanId = planId, Body = request }))
            .Produces<CurrencyPricesResponseDto>()
            .WithTags("AdminPlanEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateCurrencyPriceCommand command)
    {
        var ct = _http.HttpContext?.RequestAborted ?? default;
        var currency = command.Body.Currency?.Trim().ToUpperInvariant();

        if (string.IsNullOrWhiteSpace(currency))
        {
            return MaxioResults.Error(StatusCodes.Status422UnprocessableEntity, "A currency code is required.");
        }

        if (command.Body.Price <= 0)
        {
            return MaxioResults.Error(StatusCodes.Status422UnprocessableEntity, "A positive price is required.");
        }

        MaxioOperationClaim? claim = null;
        var claimKey = $"currency-price:{command.PlanId}:{currency}";
        int pricePointId = 0;

        try
        {
            var plans = await _api.ListPlansAsync(ct);
            if (!plans.Any(plan => plan.Id == command.PlanId))
            {
                return MaxioResults.Error(
                    StatusCodes.Status422UnprocessableEntity,
                    $"Unknown plan id '{command.PlanId}'.");
            }

            var product = await _api.ReadProductAsync(command.PlanId, ct);
            var resolvedPricePointId = product.DefaultProductPricePointId ?? product.ProductPricePointId;
            if (resolvedPricePointId is null)
            {
                return MaxioResults.Error(
                    StatusCodes.Status422UnprocessableEntity,
                    "The plan does not expose a price point to price.");
            }

            pricePointId = resolvedPricePointId.Value;

            var site = await _api.GetSiteAsync(ct);
            var currencies = new List<string>();
            if (!string.IsNullOrWhiteSpace(site.Currency))
            {
                currencies.Add(site.Currency!);
            }

            if (site.NonPrimaryCurrencies is not null)
            {
                currencies.AddRange(site.NonPrimaryCurrencies.Where(value => !string.IsNullOrWhiteSpace(value)));
            }

            if (!currencies.Any(value => string.Equals(value, currency, StringComparison.OrdinalIgnoreCase)))
            {
                return MaxioResults.Error(
                    StatusCodes.Status422UnprocessableEntity,
                    $"Currency '{currency}' is not configured on the Maxio site.");
            }

            if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            {
                return MaxioResults.Error(
                    StatusCodes.Status422UnprocessableEntity,
                    $"Currency '{currency}' is the site's primary currency; choose a non-primary currency.");
            }

            var pricePoint = await _api.ReadProductPricePointAsync(command.PlanId, pricePointId, ct);

            claim = await _claims.AcquireAsync(claimKey, TimeSpan.FromSeconds(30), currency, ct);

            var existingPrice = pricePoint.CurrencyPrices?
                .FirstOrDefault(price => string.Equals(price.Currency, currency, StringComparison.OrdinalIgnoreCase));

            CurrencyPricesResponse response;

            if (existingPrice?.Id is int existingPriceId)
            {
                response = await _api.UpdateProductCurrencyPricesAsync(
                    pricePointId,
                    new List<UpdateCurrencyPrice>
                    {
                        new()
                        {
                            Id = existingPriceId,
                            Price = command.Body.Price / 100.0
                        }
                    },
                    ct);
            }
            else
            {
                response = await _api.CreateProductCurrencyPricesAsync(
                    pricePointId,
                    new List<CreateProductCurrencyPrice>
                    {
                        new()
                        {
                            Currency = currency,
                            Price = command.Body.Price,
                            Role = CurrencyPriceRole.Baseline
                        }
                    },
                    ct);
            }

            await _claims.CompleteAsync(claim, currency, ct);
            return Results.Ok(ToResponse(response));
        }
        catch (MaxioProviderException ex)
        {
            if (claim is not null)
            {
                await _claims.ReleaseAsync(claim, ct);
            }

            return MaxioResults.FromException(ex);
        }
        catch (SdkTimeoutException ex)
        {
            return await ReconcileAsync(claim, command.PlanId, pricePointId, currency, ct, ex);
        }
        catch (SdkConnectionException ex)
        {
            return await ReconcileAsync(claim, command.PlanId, pricePointId, currency, ct, ex);
        }
        catch (Exception ex)
        {
            if (claim is not null)
            {
                await _claims.ReleaseAsync(claim, ct);
            }

            return MaxioResults.FromException(ex);
        }
    }

    private async Task<IResult> ReconcileAsync(
        MaxioOperationClaim? claim,
        int planId,
        int pricePointId,
        string currency,
        CancellationToken ct,
        Exception failure)
    {
        if (claim is null)
        {
            return MaxioResults.FromException(failure);
        }

        try
        {
            var pricePoint = await _api.ReadProductPricePointAsync(planId, pricePointId, ct);
            var match = pricePoint.CurrencyPrices?
                .FirstOrDefault(price => string.Equals(price.Currency, currency, StringComparison.OrdinalIgnoreCase));

            if (match is not null)
            {
                await _claims.CompleteAsync(claim, currency, ct);
                return Results.Ok(new CurrencyPricesResponseDto
                {
                    CurrencyPrices = new List<CurrencyPriceDto> { ToDto(match) }
                });
            }
        }
        catch
        {
        }

        await _claims.MarkUnknownAsync(claim, currency, ct);
        return MaxioResults.Error(StatusCodes.Status503ServiceUnavailable, "Maxio did not confirm the currency price.");
    }

    private static CurrencyPricesResponseDto ToResponse(CurrencyPricesResponse response)
    {
        return new CurrencyPricesResponseDto
        {
            CurrencyPrices = response.CurrencyPrices.Select(ToDto).ToList()
        };
    }

    private static CurrencyPriceDto ToDto(CurrencyPrice price)
    {
        return new CurrencyPriceDto
        {
            Currency = price.Currency,
            Price = price.Price,
            FormattedPrice = price.FormattedPrice,
            Role = price.Role?.ToString(),
            ProductPricePointId = price.ProductPricePointId
        };
    }
}
