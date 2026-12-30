using System;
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

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the plans offered by the configured Maxio product family.</summary>
public class SubscriptionPlansEndpoint : IEndpoint<IResult, CallerRequest, IMaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, IMaxioSubscriptionService service, CancellationToken ct) =>
            {
                return await HandleAsync(new CallerRequest { UserName = user.UserNameOf(), Ct = ct }, service);
            })
            .Produces<ListPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CallerRequest request, IMaxioSubscriptionService service)
    {
        var (plans, complete) = await service.ListPlansAsync(request.Ct);
        return Results.Ok(new ListPlansResponse(request.CorrelationId()) { Plans = plans, Complete = complete });
    }
}
