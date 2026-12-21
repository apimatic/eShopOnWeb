using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// Saves the account number, billing address or card expiry of one debt
/// </summary>
public class SaveDebtDetailsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/debts/{debtId}/details",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string debtId, DebtDetailsDto request, System.Security.Claims.ClaimsPrincipal user, HttpContext http, DebtLinkStore store, SpinwheelDebtService debts) =>
            {
                return await DebtEndpointSupport.RunAsync(async ct =>
                {
                    var userId = await DebtEndpointSupport.LinkedUserAsync(store, user);
                    await debts.SaveDetailsAsync(userId, debtId, request, ct);
                    return Results.Ok(new { debtId, saved = true });
                }, http, DebtEndpointSupport.WriteBudget, write: true);
            })
            .Produces(200)
            .WithTags("DebtEndpoints");
    }
}
