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
public record CurrencyPriceRequest(int PlanId, CurrencyPriceBody Body, CancellationToken Ct);

public class CreateCurrencyPriceEndpoint : IEndpoint<IResult, CurrencyPriceRequest, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int planId, CurrencyPriceBody body, MaxioBillingService svc, CancellationToken ct) =>
            {
                return await HandleAsync(new CurrencyPriceRequest(planId, body, ct), svc);
            })
            .Produces<CurrencyPriceDto>()
            .WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(CurrencyPriceRequest r, MaxioBillingService svc)
    {
        return Results.Ok(await svc.SetCurrencyPriceAsync(r.PlanId, r.Body, r.Ct));
    }
}
