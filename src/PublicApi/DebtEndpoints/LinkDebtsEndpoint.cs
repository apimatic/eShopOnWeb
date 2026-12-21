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
/// Links the signed-in shopper to their Spinwheel user
/// </summary>
public class LinkDebtsEndpoint : IEndpoint<IResult, DebtCall<LinkRequest>, DebtService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/debts/link",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (LinkRequest request, DebtService service, ClaimsPrincipal user, CancellationToken ct) =>
            {
                return await HandleAsync(new DebtCall<LinkRequest>(request, user, ct), service);
            })
            .Produces<LinkResponse>()
            .WithTags("DebtEndpoints");
    }

    public async Task<IResult> HandleAsync(DebtCall<LinkRequest> call, DebtService service)
    {
        await service.LinkAsync(call.User, call.Body.UserId, call.Ct);
        return Results.Ok(new LinkResponse(call.Body.CorrelationId()) { UserId = call.Body.UserId!.Trim() });
    }
}
