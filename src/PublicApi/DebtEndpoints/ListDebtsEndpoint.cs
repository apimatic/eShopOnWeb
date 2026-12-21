using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.DebtEndpoints.Spinwheel;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// Lists every debt Spinwheel holds for the signed-in shopper's linked user. GET /api/debts.
/// </summary>
public class ListDebtsEndpoint : IEndpoint<IResult, HttpContext, IDebtManagerService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/debts",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, IDebtManagerService service) =>
                await HandleAsync(http, service))
            .Produces<DebtsResponse>()
            .WithTags("DebtEndpoints");
    }

    public async Task<IResult> HandleAsync(HttpContext http, IDebtManagerService service)
    {
        var userName = DebtEndpointHelpers.GetUserName(http);
        if (string.IsNullOrEmpty(userName))
            return DebtEndpointHelpers.Unauthorized();

        try
        {
            var response = await service.GetDebtsAsync(userName, http.RequestAborted);
            return Results.Ok(response);
        }
        catch (DebtManagerException ex)
        {
            return DebtEndpointHelpers.Problem(ex);
        }
    }
}
