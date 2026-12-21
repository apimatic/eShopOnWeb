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
/// Saves the details the shopper entered for each debt that needed them, then reports which debts can now
/// be paid. A rejection for one debt does not stop the others. POST /api/debts/payable.
/// </summary>
public class MakeDebtsPayableEndpoint : IEndpoint<IResult, MakeDebtsPayableRequest, HttpContext, IDebtManagerService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/debts/payable",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (MakeDebtsPayableRequest request, HttpContext http, IDebtManagerService service) =>
                await HandleAsync(request, http, service))
            .Produces<MakeDebtsPayableResponse>()
            .WithTags("DebtEndpoints");
    }

    public async Task<IResult> HandleAsync(MakeDebtsPayableRequest request, HttpContext http, IDebtManagerService service)
    {
        var userName = DebtEndpointHelpers.GetUserName(http);
        if (string.IsNullOrEmpty(userName))
            return DebtEndpointHelpers.Unauthorized();

        try
        {
            var debts = request?.Debts ?? new System.Collections.Generic.List<PayableDebtInput>();
            var response = await service.MakePayableAsync(userName, debts, http.RequestAborted);
            return Results.Ok(response);
        }
        catch (DebtManagerException ex)
        {
            return DebtEndpointHelpers.Problem(ex);
        }
    }
}
