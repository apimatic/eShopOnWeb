using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Spinwheel;
using Microsoft.Extensions.DependencyInjection;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// Saves details for several debts and reports which can now be paid (feature 3).
/// A rejection for one debt does not stop the others; every debt sent is reported.
/// </summary>
public class MakeDebtsPayableEndpoint : IEndpoint<IResult, MakeDebtsPayableRequest, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/debts/payable",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (MakeDebtsPayableRequest request, HttpContext context) => await HandleAsync(request, context))
            .Produces<MakeDebtsPayableResponse>()
            .WithTags("DebtEndpoints");
    }

    public async Task<IResult> HandleAsync(MakeDebtsPayableRequest request, HttpContext context)
    {
        var links = context.RequestServices.GetRequiredService<ISpinwheelUserLinkStore>();
        if (!DebtEndpointHelpers.TryResolveLinkedUser(context, links, out _, out var spinwheelUserId, out var error))
        {
            return error!;
        }

        if (request?.Debts is null || request.Debts.Count == 0)
        {
            return DebtEndpointHelpers.Error(StatusCodes.Status400BadRequest, "Provide at least one debt.");
        }

        var client = context.RequestServices.GetRequiredService<ISpinwheelClient>();
        var ct = context.RequestAborted;

        var debtsResult = await client.GetDebtsAsync(spinwheelUserId, ct);
        if (!debtsResult.IsSuccess)
        {
            return DebtEndpointHelpers.FromUpstream(debtsResult.UpstreamStatusCode, debtsResult.Reason);
        }

        var knownDebts = debtsResult.Value!.ToDictionary(d => d.DebtId);

        var results = new List<PayableDebtResult>();
        var toResolve = new List<(string DebtId, DebtType Type)>();

        foreach (var requested in request.Debts)
        {
            var debtId = requested.DebtId?.Trim();
            if (string.IsNullOrWhiteSpace(debtId))
            {
                results.Add(new PayableDebtResult { DebtId = string.Empty, Saved = false, Reason = "A debtId is required.", CanBePaid = false });
                continue;
            }

            if (!knownDebts.TryGetValue(debtId, out var debt))
            {
                results.Add(new PayableDebtResult { DebtId = debtId, Saved = false, Reason = "Spinwheel does not know this debt.", CanBePaid = false });
                continue;
            }

            SaveDetailsOutcome outcome;
            var details = requested.ToInput();
            if (details.IsEmpty)
            {
                outcome = SaveDetailsOutcome.Failure("No account details were supplied.");
            }
            else
            {
                outcome = await client.SaveDetailsAsync(spinwheelUserId, debt.Type, debtId, details, ct);
            }

            // Ask Spinwheel whether this debt can be paid regardless of the save outcome,
            // so the report reflects the debt's current payability.
            toResolve.Add((debtId, debt.Type));
            results.Add(new PayableDebtResult { DebtId = debtId, Saved = outcome.Saved, Reason = outcome.Reason });
        }

        var payableByDebtId = new Dictionary<string, bool>();
        if (toResolve.Count > 0)
        {
            var railsResult = await client.ResolvePaymentRailsAsync(spinwheelUserId, toResolve, ct);
            if (railsResult.IsSuccess)
            {
                foreach (var outcome in railsResult.Value!)
                {
                    payableByDebtId[outcome.DebtId] = outcome.CanBePaid;
                }
            }
        }

        foreach (var result in results)
        {
            result.CanBePaid = !string.IsNullOrEmpty(result.DebtId)
                && payableByDebtId.TryGetValue(result.DebtId, out var canBePaid)
                && canBePaid;
        }

        return Results.Ok(new MakeDebtsPayableResponse { Debts = results });
    }
}
