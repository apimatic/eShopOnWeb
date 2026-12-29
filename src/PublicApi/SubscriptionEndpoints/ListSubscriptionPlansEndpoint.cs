using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the available subscription plans (products of the configured product family)
/// </summary>
public class ListSubscriptionPlansEndpoint : IEndpoint<IResult, SubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (ClaimsPrincipal user, CallerIdentityResolver resolver, ISubscriptionService service, CancellationToken ct) =>
            {
                var caller = await resolver.ResolveAsync(user);
                if (caller is null) return Results.Unauthorized();
                return await HandleAsync(new SubscriptionRequest { Caller = caller, Cancellation = ct }, service);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscriptionRequest request, ISubscriptionService service) =>
        SubscriptionEndpointSupport.Execute(async () =>
        {
            var plans = await service.ListPlansAsync(request.Cancellation);
            return Results.Ok(new ListSubscriptionPlansResponse(request.CorrelationId()) { Plans = new(plans.Plans), Truncated = plans.Truncated });
        });
}
