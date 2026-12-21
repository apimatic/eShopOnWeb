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
/// Links the signed-in shopper to their Spinwheel user, so every other debt endpoint works on that
/// user's debts. PUT /api/debts/link with { userId }.
/// </summary>
public class LinkDebtsEndpoint : IEndpoint<IResult, LinkDebtsRequest, HttpContext, IDebtManagerService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/debts/link",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (LinkDebtsRequest request, HttpContext http, IDebtManagerService service) =>
                await HandleAsync(request, http, service))
            .WithTags("DebtEndpoints");
    }

    public async Task<IResult> HandleAsync(LinkDebtsRequest request, HttpContext http, IDebtManagerService service)
    {
        var userName = DebtEndpointHelpers.GetUserName(http);
        if (string.IsNullOrEmpty(userName))
            return DebtEndpointHelpers.Unauthorized();

        try
        {
            await service.LinkAsync(userName, request?.UserId ?? string.Empty, http.RequestAborted);
            return Results.Ok();
        }
        catch (DebtManagerException ex)
        {
            return DebtEndpointHelpers.Problem(ex);
        }
    }
}
