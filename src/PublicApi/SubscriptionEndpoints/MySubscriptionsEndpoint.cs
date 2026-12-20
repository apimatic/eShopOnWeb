using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscriptions owned by the authenticated shopper.
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, MySubscriptionsEndpoint.MySubscriptionsRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ISubscriptionService subscriptionService) =>
            {
                var userEmail = user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name;
                if (string.IsNullOrWhiteSpace(userEmail))
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(new MySubscriptionsRequest(userEmail), subscriptionService);
            })
            .Produces<MySubscriptionsResponse>()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints")
            .WithName("ListMySubscriptions");
    }

    public async Task<IResult> HandleAsync(MySubscriptionsRequest request, ISubscriptionService subscriptionService)
    {
        try
        {
            var subscriptions = await subscriptionService.GetMySubscriptionsAsync(request.UserEmail);
            var response = new MySubscriptionsResponse(request.CorrelationId())
            {
                Subscriptions = subscriptions.Select(CreateSubscriptionEndpoint.ToDto).ToList()
            };
            return Results.Ok(response);
        }
        catch (MaxioApiException ex)
        {
            return Results.Problem(title: "Billing provider error", detail: ex.Message, statusCode: StatusCodes.Status502BadGateway);
        }
    }

    public class MySubscriptionsRequest : BaseRequest
    {
        public string UserEmail { get; }

        public MySubscriptionsRequest(string userEmail)
        {
            UserEmail = userEmail;
        }
    }
}
