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

/// <summary>
/// Refreshes up-to-date balances for every debt that supports it, waits up to 60s for the data, then
/// returns the shopper's debts (feature 4).
/// </summary>
public class RefreshDebtsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/debts/refresh",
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
                    var debts = await service.RefreshBalancesAsync(callerId, ct);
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
