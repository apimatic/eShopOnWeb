using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Services.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscription plans the authenticated user holds in Maxio, including plan,
/// price, state and next billing date for each.
/// </summary>
public class GetMySubscriptionsEndpoint : IEndpoint<IResult, GetMySubscriptionsRequest, IMaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (ClaimsPrincipal user, IMaxioSubscriptionService service, CancellationToken cancellationToken) =>
            {
                var request = new GetMySubscriptionsRequest(user.GetUserName(), cancellationToken);
                return await HandleAsync(request, service);
            })
            .Produces<GetMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(GetMySubscriptionsRequest request, IMaxioSubscriptionService service)
    {
        var response = new GetMySubscriptionsResponse(request.CorrelationId());

        if (string.IsNullOrWhiteSpace(request.UserName))
        {
            return Results.Problem(
                detail: "The access token does not contain a user identity.",
                title: "Unable to identify the caller",
                statusCode: StatusCodes.Status401Unauthorized);
        }

        try
        {
            var subscriptions = await service.GetSubscriptionsAsync(request.UserName, request.CancellationToken);
            response.Subscriptions.AddRange(subscriptions);
        }
        catch (MaxioConfigurationException ex)
        {
            return Results.Problem(
                detail: ex.Message,
                title: "Maxio integration is not configured",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        catch (MaxioApiException ex)
        {
            return MaxioProblemResults.FromMaxioException(ex);
        }

        return Results.Ok(response);
    }
}