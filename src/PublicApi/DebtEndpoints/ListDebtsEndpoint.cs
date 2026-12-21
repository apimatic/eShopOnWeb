using System.Linq;
using System.Security.Claims;
using System.Threading;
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
/// Lists every debt Spinwheel holds for the linked shopper (feature 1).
/// </summary>
public class ListDebtsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/debts",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ClaimsPrincipal user, DebtService svc, ILinkedUserStore store, CancellationToken ct) =>
                await HandleAsync(user, svc, store, ct))
            .Produces<DebtsResponse>()
            .WithTags("DebtEndpoints");
    }

    private static async Task<IResult> HandleAsync(ClaimsPrincipal user, DebtService svc,
        ILinkedUserStore store, CancellationToken ct)
    {
        if (!DebtApiHelpers.TryGetLinkedUser(user, store, out var userId, out var error))
            return error;

        try
        {
            var debts = await svc.GetLiabilitiesAsync(userId, ct);
            return Results.Ok(new DebtsResponse { Debts = debts.Select(d => d.ToDto()).ToList() });
        }
        catch (SpinwheelException ex)
        {
            return DebtApiHelpers.FromSpinwheel(ex);
        }
    }
}
