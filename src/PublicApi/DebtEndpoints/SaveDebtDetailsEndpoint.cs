using System.Net;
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
/// Saves the account number, billing address or card expiry for one of the shopper's debts
/// (feature 2).
/// </summary>
public class SaveDebtDetailsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/debts/{debtId}/details",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (string debtId, SaveDebtDetailsRequest request, ClaimsPrincipal user,
                DebtService svc, ILinkedUserStore store, CancellationToken ct) =>
                await HandleAsync(debtId, request, user, svc, store, ct))
            .Produces<SaveDebtDetailsResponse>()
            .WithTags("DebtEndpoints");
    }

    private static async Task<IResult> HandleAsync(string debtId, SaveDebtDetailsRequest request,
        ClaimsPrincipal user, DebtService svc, ILinkedUserStore store, CancellationToken ct)
    {
        if (!DebtApiHelpers.TryGetLinkedUser(user, store, out var userId, out var error))
            return error;

        try
        {
            var debts = await svc.GetLiabilitiesAsync(userId, ct);
            var debt = DebtMapper.FindById(debts, debtId);
            if (debt is null)
                return DebtApiHelpers.Problem((int)HttpStatusCode.NotFound,
                    $"Spinwheel does not know a debt with id '{debtId}'.");

            var result = await svc.SaveDetailsAsync(userId, debt.Kind, debt.DebtId, request.ToDetails(), ct);
            if (!result.Saved)
                return DebtApiHelpers.Problem(result.FailureStatus, result.Reason ?? "The details could not be saved.");

            return Results.Ok(new SaveDebtDetailsResponse { DebtId = debt.DebtId, Saved = true });
        }
        catch (SpinwheelException ex)
        {
            return DebtApiHelpers.FromSpinwheel(ex);
        }
    }
}
