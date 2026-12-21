using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// Lists every debt Spinwheel holds for the signed-in shopper
/// </summary>
public class ListDebtsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/debts",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (System.Security.Claims.ClaimsPrincipal user, HttpContext http, DebtLinkStore store, SpinwheelDebtService debts) =>
            {
                return await DebtEndpointSupport.RunAsync(async ct =>
                {
                    var userId = await DebtEndpointSupport.LinkedUserAsync(store, user);
                    return Results.Ok(await debts.GetDebtsAsync(userId, ct));
                }, http, DebtEndpointSupport.ReadBudget, write: false);
            })
            .Produces<System.Collections.Generic.List<DebtDto>>()
            .WithTags("DebtEndpoints");
    }
}
