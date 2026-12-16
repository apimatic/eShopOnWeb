using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;
using SdkCurrencyPricesResponse = MaxioAdvancedBilling.Models.CurrencyPricesResponse;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Prices a Maxio plan in another currency configured for the site.
/// </summary>
public class CurrencyPriceEndpoint : IEndpoint<IResult, CurrencyPriceRequest>
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public CurrencyPriceEndpoint(MaxioAdvancedBillingClient client, IHttpContextAccessor httpContextAccessor)
    {
        _client = client;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int planId, CurrencyPriceBody body) =>
                {
                    return await HandleAsync(new CurrencyPriceRequest(
                        planId, body.Currency, body.Price, body.PriceInCents));
                })
            .Produces<PlanCurrencyPricesResponse>()
            .WithTags("AdminPlans");
    }

    public async Task<IResult> HandleAsync(CurrencyPriceRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Currency))
        {
            return MaxioResults.BadRequest("A currency is required.");
        }

        if (request.Price < 0 || request.PriceInCents < 0)
        {
            return MaxioResults.BadRequest("The price cannot be negative.");
        }

        var cancellationToken = MaxioHelpers.GetCancellationToken(_httpContextAccessor.HttpContext);
        var currency = request.Currency.Trim().ToUpperInvariant();
        int? pricePointId = null;

        try
        {
            var productResponse = await MaxioCall.ExecuteAsync(() =>
                _client.Products.ReadProduct(
                    new ReadProductRequest { ProductId = request.PlanId },
                    cancellationToken: cancellationToken));

            var product = productResponse.Product
                          ?? throw new MaxioProviderException(404, "Plan not found.");

            var site = await MaxioHelpers.ReadSiteAsync(_client, cancellationToken);
            var allowedCurrencies = new List<string>();
            if (!string.IsNullOrWhiteSpace(site.Currency))
            {
                allowedCurrencies.Add(site.Currency);
            }

            if (site.NonPrimaryCurrencies is not null)
            {
                allowedCurrencies.AddRange(site.NonPrimaryCurrencies);
            }

            if (!allowedCurrencies.Any(configured =>
                    string.Equals(configured, currency, StringComparison.OrdinalIgnoreCase)))
            {
                return MaxioResults.BadRequest(
                    $"Currency '{currency}' is not configured for this site. Allowed currencies: {string.Join(", ", allowedCurrencies)}.");
            }

            pricePointId = product.DefaultProductPricePointId ?? product.ProductPricePointId;
            if (pricePointId is null)
            {
                return MaxioResults.BadRequest("The plan does not have a product price point to price.");
            }

            var priceInCents = request.PriceInCents
                               ?? checked((int)MaxioHelpers.ToCents(request.Price));

            var response = await MaxioCall.ExecuteAsync<SdkCurrencyPricesResponse, CreateProductCurrencyPricesError>(
                () => _client.ProductPricePoints.CreateProductCurrencyPrices(
                    new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId.Value,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = new List<CreateProductCurrencyPrice>
                            {
                                new()
                                {
                                    Currency = currency,
                                    Price = priceInCents,
                                    Role = CurrencyPriceRole.Baseline
                                }
                            }
                        }
                    },
                    cancellationToken: cancellationToken),
                MaxioHelpers.DescribeCurrencyPriceError);

            return Results.Ok(new PlanCurrencyPricesResponse
            {
                CurrencyPrices = response.CurrencyPrices.Select(MaxioHelpers.MapCurrencyPrice).ToList()
            });
        }
        catch (MaxioProviderException exception) when (exception.StatusCode is null
                                                        && pricePointId is not null)
        {
            var pricePoint = await MaxioHelpers.TryReadProductPricePointAsync(
                _client, request.PlanId, pricePointId.Value, cancellationToken);

            var existing = pricePoint?.CurrencyPrices?.FirstOrDefault(price =>
                string.Equals(price.Currency, currency, StringComparison.OrdinalIgnoreCase));

            if (existing is not null)
            {
                return Results.Ok(new PlanCurrencyPricesResponse
                {
                    CurrencyPrices = new List<CurrencyPriceDto> { MaxioHelpers.MapCurrencyPrice(existing) }
                });
            }

            return MaxioResults.FromException(exception);
        }
        catch (MaxioProviderException exception)
        {
            return MaxioResults.FromException(exception);
        }
    }
}
