using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// Asks Spinwheel for fresh balances, waits for them (up to 60 seconds) and lists the debts
/// </summary>
public class RefreshDebtBalancesEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/debts/refresh",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (System.Security.Claims.ClaimsPrincipal user, HttpContext http, DebtLinkStore store, SpinwheelDebtService debts) =>
            {
                // The refresh itself runs inside the service (shared per user, not tied to this request);
                // this request only waits for it, for at most SpinwheelDebtService.RefreshWait.
                return await DebtEndpointSupport.RunAsync(async ct =>
                {
                    var userId = await DebtEndpointSupport.LinkedUserAsync(store, user);
                    return Results.Ok(await debts.RefreshAsync(userId, ct));
                }, http, SpinwheelDebtService.RefreshWait + System.TimeSpan.FromSeconds(15), write: false);
            })
            .Produces<System.Collections.Generic.List<DebtDto>>()
            .WithTags("DebtEndpoints");
    }
}
