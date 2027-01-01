using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, SubscriptionPlansRequest, Maxio.MaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (Maxio.MaxioSubscriptionService subscriptions, CancellationToken cancellationToken) =>
                {
                    return await HandleAsync(new SubscriptionPlansRequest(cancellationToken), subscriptions);
                })
            .Produces<System.Collections.Generic.IReadOnlyList<Maxio.SubscriptionPlanDto>>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        SubscriptionPlansRequest request,
        Maxio.MaxioSubscriptionService subscriptions)
    {
        try
        {
            var plans = await subscriptions.GetPlansAsync(request.CancellationToken);
            return Results.Ok(plans);
        }
        catch (Maxio.MaxioBillingException)
        {
            return Results.Problem("The billing service could not retrieve subscription plans.", statusCode: StatusCodes.Status502BadGateway);
        }
    }
}

public sealed record SubscriptionPlansRequest(CancellationToken CancellationToken);
