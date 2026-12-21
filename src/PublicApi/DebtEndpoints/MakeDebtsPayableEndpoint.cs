using System.Linq;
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
/// Saves the details entered for several debts, then reports which of them can now be paid
/// </summary>
public class MakeDebtsPayableEndpoint : IEndpoint<IResult, DebtCall<MakePayableRequest>, DebtService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/debts/payable",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (MakePayableRequest request, DebtService service, ClaimsPrincipal user, CancellationToken ct) =>
            {
                return await HandleAsync(new DebtCall<MakePayableRequest>(request, user, ct), service);
            })
            .Produces<MakePayableResponse>()
            .WithTags("DebtEndpoints");
    }

    public async Task<IResult> HandleAsync(DebtCall<MakePayableRequest> call, DebtService service)
    {
        var request = call.Body;
        var sent = (request.Debts ?? new()).Select(d => (d?.DebtId, (DebtDetails?)(d == null ? null : new DebtDetails
        {
            AccountNumber = d.AccountNumber,
            BillingAddress = d.BillingAddress,
            CardExpiry = d.CardExpiry
        }))).ToList();

        var response = new MakePayableResponse(request.CorrelationId());
        response.Debts.AddRange(await service.MakePayableAsync(call.User, sent, call.Ct));
        return Results.Ok(response);
    }
}
