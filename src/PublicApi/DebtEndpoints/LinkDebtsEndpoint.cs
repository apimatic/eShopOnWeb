using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Spinwheel;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// Links the signed-in shopper to their Spinwheel user id. A shopper links once; every other debt
/// endpoint then works on that linked user's debts.
/// </summary>
public class LinkDebtsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/debts/link",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (LinkDebtsRequest request, ClaimsPrincipal user, ISpinwheelDebtService service) =>
            {
                var callerId = DebtEndpointHelpers.GetCallerId(user);
                if (string.IsNullOrWhiteSpace(callerId))
                {
                    return Results.Json(new DebtErrorResponse { Reason = "The caller could not be identified." },
                        statusCode: StatusCodes.Status401Unauthorized);
                }

                if (string.IsNullOrWhiteSpace(request?.UserId))
                {
                    return Results.Json(new DebtErrorResponse { Reason = "A Spinwheel userId is required." },
                        statusCode: StatusCodes.Status400BadRequest);
                }

                service.LinkUser(callerId, request.UserId!.Trim());
                return Results.Ok(new LinkDebtsResponse { Linked = true });
            })
            .Produces<LinkDebtsResponse>()
            .WithTags("DebtEndpoints");
    }
}
