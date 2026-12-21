using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Spinwheel;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>Lists every debt Spinwheel holds for the linked shopper (feature 1).</summary>
public class ListDebtsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/debts",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ClaimsPrincipal user, ISpinwheelDebtService service, CancellationToken ct) =>
            {
                var callerId = DebtEndpointHelpers.GetCallerId(user);
                if (string.IsNullOrWhiteSpace(callerId))
                {
                    return Results.Json(new DebtErrorResponse { Reason = "The caller could not be identified." },
                        statusCode: StatusCodes.Status401Unauthorized);
                }

                try
                {
                    var debts = await service.GetDebtsAsync(callerId, ct);
                    return Results.Ok(new DebtsResponse { Debts = debts.ToList() });
                }
                catch (SpinwheelException ex)
                {
                    return ex.ToResult();
                }
            })
            .Produces<DebtsResponse>()
            .WithTags("DebtEndpoints");
    }
}
