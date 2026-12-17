using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AutoMapper;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists available subscription plans
/// </summary>
public class ListSubscriptionPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ISubscriptionService subscriptionService, IMapper mapper, CancellationToken cancellationToken) =>
                await HandleAsync(subscriptionService, mapper, cancellationToken))
            .Produces<ListSubscriptionPlansResponse>()
            .Produces(StatusCodes.Status401Unauthorized)
            .WithTags("SubscriptionEndpoints");
    }

    private static async Task<IResult> HandleAsync(
        ISubscriptionService subscriptionService,
        IMapper mapper,
        CancellationToken cancellationToken)
    {
        var response = new ListSubscriptionPlansResponse();
        var plans = await subscriptionService.GetAvailablePlansAsync(cancellationToken);
        response.Plans.AddRange(mapper.Map<IEnumerable<SubscriptionPlanDto>>(plans));
        return Results.Ok(response);
    }
}
