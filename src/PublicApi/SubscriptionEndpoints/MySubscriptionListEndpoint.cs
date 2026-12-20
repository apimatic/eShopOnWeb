using System;
using System.Linq;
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

/// <summary>Lists the subscriptions belonging to the authenticated user.</summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, MySubscriptionListEndpoint.ListMySubscriptionsRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, ISubscriptionService subscriptions) =>
            {
                var identity = SubscriptionPresentation.IdentityFrom(httpContext);
                var request = new ListMySubscriptionsRequest
                {
                    UserId = identity.UserId,
                    RequestAborted = httpContext.RequestAborted,
                };
                return await HandleAsync(request, subscriptions);
            })
            .Produces<MySubscriptionListResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ListMySubscriptionsRequest request, ISubscriptionService subscriptions)
    {
        var response = new MySubscriptionListResponse(request.CorrelationId());

        try
        {
            if (string.IsNullOrWhiteSpace(request.UserId))
            {
                throw new ArgumentException("The access token does not identify a user.");
            }

            var subscriptionsForUser = await subscriptions.GetSubscriptionsAsync(request.UserId, request.RequestAborted);
            response.Subscriptions.AddRange(subscriptionsForUser.Select(SubscriptionPresentation.ToDto));
            return Results.Ok(response);
        }
        catch (Exception exception)
        {
            return SubscriptionPresentation.FromException(exception);
        }
    }

    public class ListMySubscriptionsRequest : BaseRequest
    {
        public string? UserId { get; set; }
        public CancellationToken RequestAborted { get; set; }
    }
}
