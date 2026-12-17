using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListMySubscriptionsEndpoint : IEndpoint<IResult, ListMySubscriptionsRequest, IMaxioSubscriptionService, ClaimsPrincipal>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (
                ClaimsPrincipal user,
                IMaxioSubscriptionService service,
                CancellationToken cancellationToken) =>
            {
                return await HandleAsync(new ListMySubscriptionsRequest(), service, user, cancellationToken);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(
        ListMySubscriptionsRequest request,
        IMaxioSubscriptionService service,
        ClaimsPrincipal user)
    {
        return HandleAsync(request, service, user, CancellationToken.None);
    }

    public async Task<IResult> HandleAsync(
        ListMySubscriptionsRequest request,
        IMaxioSubscriptionService service,
        ClaimsPrincipal user,
        CancellationToken cancellationToken)
    {
        var userReference = user.FindFirst(ClaimTypes.Name)?.Value ?? user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userReference))
        {
            return Results.Unauthorized();
        }

        var subscriptions = await service.GetSubscriptionsAsync(
            userReference,
            request.CorrelationId(),
            cancellationToken);

        var response = new ListMySubscriptionsResponse(request.CorrelationId())
        {
            Subscriptions = subscriptions.ToList()
        };
        return Results.Ok(response);
    }
}
