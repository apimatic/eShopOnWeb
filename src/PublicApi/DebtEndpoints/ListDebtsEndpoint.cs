using System;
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
/// Lists every debt Spinwheel holds for the signed-in shopper
/// </summary>
public class ListDebtsEndpoint : IEndpoint<IResult, DebtCall, DebtService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/debts",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (DebtService service, ClaimsPrincipal user, CancellationToken ct) =>
            {
                return await HandleAsync(new DebtCall(user, ct), service);
            })
            .Produces<ListDebtsResponse>()
            .WithTags("DebtEndpoints");
    }

    public async Task<IResult> HandleAsync(DebtCall call, DebtService service)
    {
        var response = new ListDebtsResponse(Guid.NewGuid());
        response.Debts.AddRange(await service.ListDebtsAsync(call.User, call.Ct));
        return Results.Ok(response);
    }
}
