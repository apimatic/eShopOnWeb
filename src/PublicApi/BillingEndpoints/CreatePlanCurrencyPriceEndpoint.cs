using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record CreateCurrencyPriceRequest(string? Currency, decimal? Price);

/// <summary>
/// Staff: prices a plan in another currency
/// </summary>
public class CreatePlanCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int planId, CreateCurrencyPriceRequest request, MaxioBillingService billing, CancellationToken ct) =>
                await HandleAsync(planId, request, billing, ct))
            .Produces<PlanDto>()
            .WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(int planId, CreateCurrencyPriceRequest request, MaxioBillingService billing, CancellationToken ct) =>
        BillingEndpointSupport.Run(async () =>
            Results.Ok(await billing.AddCurrencyPriceAsync(planId, request?.Currency, request?.Price, ct)));
}
