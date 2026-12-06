using System;
using System.Globalization;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PlanEndpoints;

/// <summary>
/// Staff price a plan in another currency
/// </summary>
public class CreateCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int planId, CurrencyPriceRequest request, MaxioBillingService billing, CancellationToken ct) =>
            {
                return await HandleAsync(planId, request, billing, ct);
            })
            .Produces(StatusCodes.Status200OK)
            .WithTags("PlanEndpoints");
    }

    public async Task<IResult> HandleAsync(int planId, CurrencyPriceRequest request, MaxioBillingService billing, CancellationToken ct)
    {
        return Results.Ok(await billing.SetCurrencyPriceAsync(planId, request.Currency, request.Price, ct));
    }
}

public class CurrencyPriceRequest : BaseRequest
{
    /// <summary>ISO currency code, one of the site's additional currencies.</summary>
    public string? Currency { get; set; }
    public decimal? Price { get; set; }
}
