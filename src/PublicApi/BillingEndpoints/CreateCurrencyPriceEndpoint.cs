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

/// <summary>
/// Staff: prices a plan in another currency
/// </summary>
public class CreateCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int planId, CurrencyPriceRequest request, CancellationToken ct, MaxioBillingService svc) =>
            {
                return await HandleAsync(planId, request, ct, svc);
            })
            .Produces<PlanCurrencyPricesResponse>()
            .WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(int planId, CurrencyPriceRequest request, CancellationToken ct, MaxioBillingService svc)
    {
        var r = await svc.SetCurrencyPriceAsync(planId, request, ct);
        return Results.Ok(r);
    }
}
