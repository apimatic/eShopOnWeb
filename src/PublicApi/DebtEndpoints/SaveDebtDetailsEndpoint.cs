using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// Saves the account number, billing address or card expiry of one of the shopper's debts
/// </summary>
public class SaveDebtDetailsEndpoint : IEndpoint<IResult, DebtCall<(string DebtId, SaveDetailsRequest Body)>, DebtService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/debts/{debtId}/details",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string debtId, SaveDetailsRequest request, DebtService service, ClaimsPrincipal user, CancellationToken ct) =>
            {
                return await HandleAsync(new DebtCall<(string, SaveDetailsRequest)>((debtId, request), user, ct), service);
            })
            .Produces<SaveDetailsResponse>()
            .WithTags("DebtEndpoints");
    }

    public async Task<IResult> HandleAsync(DebtCall<(string DebtId, SaveDetailsRequest Body)> call, DebtService service)
    {
        var (debtId, body) = call.Body;
        await service.SaveDetailsAsync(call.User, debtId, body?.ToDetails(), call.Ct);
        return Results.Ok(new SaveDetailsResponse(body!.CorrelationId()) { DebtId = debtId, Saved = true });
    }
}
