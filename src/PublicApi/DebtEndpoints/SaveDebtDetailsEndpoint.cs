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
/// Saves account details (account number, billing address or card expiry) for one of the shopper's debts.
/// PUT /api/debts/{debtId}/details. Answers 404 when Spinwheel does not know the debt.
/// </summary>
public class SaveDebtDetailsEndpoint : IEndpoint<IResult, SaveDebtDetailsRequest, HttpContext, IDebtManagerService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/debts/{debtId}/details",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SaveDebtDetailsRequest request, HttpContext http, IDebtManagerService service) =>
                await HandleAsync(request, http, service))
            .WithTags("DebtEndpoints");
    }

    public async Task<IResult> HandleAsync(SaveDebtDetailsRequest request, HttpContext http, IDebtManagerService service)
    {
        var userName = DebtEndpointHelpers.GetUserName(http);
        if (string.IsNullOrEmpty(userName))
            return DebtEndpointHelpers.Unauthorized();

        var debtId = http.Request.RouteValues["debtId"]?.ToString();
        if (string.IsNullOrWhiteSpace(debtId))
            return Results.Problem(detail: "A debtId is required.", statusCode: 400);

        try
        {
            await service.SaveDetailsAsync(userName, debtId!, request ?? new SaveDebtDetailsRequest(), http.RequestAborted);
            return Results.Ok();
        }
        catch (DebtManagerException ex)
        {
            return DebtEndpointHelpers.Problem(ex);
        }
    }
}
