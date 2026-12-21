using System.Linq;
using System.Threading;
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
/// Saves the account number, billing address or card expiry for one of the linked
/// shopper's debts (feature 2). Answers 404 when Spinwheel does not know the debt.
/// </summary>
public class SaveDebtDetailsEndpoint : IEndpoint<IResult, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/debts/{debtId}/details",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (HttpContext context, CancellationToken cancellationToken) => await HandleAsync(context))
            .Produces<SaveDebtDetailsResponse>()
            .WithTags("DebtEndpoints");
    }

    public async Task<IResult> HandleAsync(HttpContext context)
    {
        var links = context.RequestServices.GetRequiredService<ISpinwheelUserLinkStore>();
        if (!DebtEndpointHelpers.TryResolveLinkedUser(context, links, out _, out var spinwheelUserId, out var error))
        {
            return error!;
        }

        var debtId = context.Request.RouteValues.TryGetValue("debtId", out var raw) ? raw?.ToString() : null;
        if (string.IsNullOrWhiteSpace(debtId))
        {
            return DebtEndpointHelpers.Error(StatusCodes.Status400BadRequest, "A debtId is required.");
        }

        SaveDebtDetailsRequest? request;
        try
        {
            request = await context.Request.ReadFromJsonAsync<SaveDebtDetailsRequest>(context.RequestAborted);
        }
        catch (System.Text.Json.JsonException)
        {
            return DebtEndpointHelpers.Error(StatusCodes.Status400BadRequest, "The request body is not valid JSON.");
        }

        var details = (request ?? new SaveDebtDetailsRequest()).ToInput();
        if (details.IsEmpty)
        {
            return DebtEndpointHelpers.Error(StatusCodes.Status400BadRequest, "No account details were supplied.");
        }

        var client = context.RequestServices.GetRequiredService<ISpinwheelClient>();

        // Resolve the debt's type from the held profile; the update endpoint is type-specific.
        var debtsResult = await client.GetDebtsAsync(spinwheelUserId, context.RequestAborted);
        if (!debtsResult.IsSuccess)
        {
            return DebtEndpointHelpers.FromUpstream(debtsResult.UpstreamStatusCode, debtsResult.Reason);
        }

        var debt = debtsResult.Value!.FirstOrDefault(d => d.DebtId == debtId);
        if (debt is null)
        {
            return DebtEndpointHelpers.Error(StatusCodes.Status404NotFound,
                $"Spinwheel does not know a debt with id '{debtId}'.");
        }

        var outcome = await client.SaveDetailsAsync(spinwheelUserId, debt.Type, debtId, details, context.RequestAborted);
        if (!outcome.Saved)
        {
            // A local validation failure is a 400; an upstream rejection keeps its status.
            return outcome.UpstreamStatusCode == 0
                ? DebtEndpointHelpers.Error(StatusCodes.Status400BadRequest, outcome.Reason ?? "The account details were rejected.")
                : DebtEndpointHelpers.FromUpstream(outcome.UpstreamStatusCode, outcome.Reason);
        }

        return Results.Ok(new SaveDebtDetailsResponse { DebtId = debtId, Saved = true });
    }
}
