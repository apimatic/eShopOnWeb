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
/// Refreshes balances for the shopper's debts that support it, waits until the data is ready, and answers
/// with the debts. 409 when nothing supports a refresh, or when the refresh is still running after 60 s.
/// POST /api/debts/refresh.
/// </summary>
public class RefreshDebtsEndpoint : IEndpoint<IResult, HttpContext, IDebtManagerService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/debts/refresh",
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
            var response = await service.RefreshBalancesAsync(userName, http.RequestAborted);
            return Results.Ok(response);
        }
        catch (DebtManagerException ex)
        {
            return DebtEndpointHelpers.Problem(ex);
        }
    }
}
