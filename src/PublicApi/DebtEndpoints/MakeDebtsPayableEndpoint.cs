using System.Collections.Generic;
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
/// Saves the details for each debt that needed them, then asks Spinwheel which debts can now be
/// paid (feature 3). A debt whose details Spinwheel rejects does not stop the others.
/// </summary>
public class MakeDebtsPayableEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/debts/payable",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (MakeDebtsPayableRequest request, ClaimsPrincipal user, DebtService svc,
                ILinkedUserStore store, CancellationToken ct) =>
                await HandleAsync(request, user, svc, store, ct))
            .Produces<MakeDebtsPayableResponse>()
            .WithTags("DebtEndpoints");
    }

    private static async Task<IResult> HandleAsync(MakeDebtsPayableRequest request, ClaimsPrincipal user,
        DebtService svc, ILinkedUserStore store, CancellationToken ct)
    {
        if (!DebtApiHelpers.TryGetLinkedUser(user, store, out var userId, out var error))
            return error;

        if (request.Debts is null || request.Debts.Count == 0)
            return DebtApiHelpers.Problem((int)HttpStatusCode.BadRequest, "At least one debt is required.");

        foreach (var d in request.Debts)
        {
            if (string.IsNullOrWhiteSpace(d.DebtId))
                return DebtApiHelpers.Problem((int)HttpStatusCode.BadRequest, "Every debt needs a debtId.");
        }

        try
        {
            var liabilities = await svc.GetLiabilitiesAsync(userId, ct);

            var results = new List<PayableResultDto>();
            var known = new List<(DebtKind Kind, string DebtId)>();

            // Save each debt's details. Failures are recorded per debt and do not stop the rest.
            foreach (var input in request.Debts)
            {
                var debtId = input.DebtId!.Trim();
                var row = new PayableResultDto { DebtId = debtId };

                var debt = DebtMapper.FindById(liabilities, debtId);
                if (debt is null)
                {
                    row.Saved = false;
                    row.Reason = "Spinwheel does not know this debt.";
                    results.Add(row);
                    continue;
                }

                known.Add((debt.Kind, debt.DebtId));

                var save = await svc.SaveDetailsAsync(userId, debt.Kind, debt.DebtId, input.ToDetails(), ct);
                row.Saved = save.Saved;
                row.Reason = save.Reason;
                results.Add(row);
            }

            // Ask Spinwheel which of the debts can now be paid.
            var payable = await svc.ResolvePayableAsync(userId, known, ct);
            foreach (var row in results)
                row.CanBePaid = payable.Contains(row.DebtId);

            return Results.Ok(new MakeDebtsPayableResponse { Debts = results });
        }
        catch (SpinwheelException ex)
        {
            return DebtApiHelpers.FromSpinwheel(ex);
        }
    }
}
