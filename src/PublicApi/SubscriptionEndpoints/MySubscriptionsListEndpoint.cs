using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists all subscriptions belonging to the authenticated user, as recorded in Maxio.
/// Users without a Maxio customer (i.e. who never subscribed) get an empty list.
/// </summary>
public class MySubscriptionsListEndpoint : IEndpoint<IResult, IMaxioClient>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (IMaxioClient maxioClient, ClaimsPrincipal user) =>
            {
                return await HandleAsync(maxioClient, user);
            })
           .Produces<MySubscriptionsListResponse>()
           .WithTags("SubscriptionEndpoints");
    }

    /// <summary>
    /// Interface implementation without caller identity; the route always supplies the
    /// authenticated principal, so this overload is never exercised by the HTTP pipeline.
    /// </summary>
    public Task<IResult> HandleAsync(IMaxioClient maxioClient)
    {
        return Task.FromResult(Results.Unauthorized());
    }

    public async Task<IResult> HandleAsync(IMaxioClient maxioClient, ClaimsPrincipal user)
    {
        var response = new MySubscriptionsListResponse();

        var userKey = SubscriptionUserIdentity.GetUserKey(user);
        if (string.IsNullOrWhiteSpace(userKey))
        {
            return Results.Unauthorized();
        }

        var customer = await maxioClient.GetCustomerByReferenceAsync(
            SubscriptionUserIdentity.GetCustomerReference(userKey));

        if (customer is not null)
        {
            var subscriptions = await maxioClient.ListCustomerSubscriptionsAsync(customer.Id);
            foreach (var subscription in subscriptions)
            {
                response.Subscriptions.Add(MaxioSubscriptionMapper.MapSubscription(subscription));
            }
        }

        return Results.Ok(response);
    }
}

public class MySubscriptionsListResponse : BaseResponse
{
    public MySubscriptionsListResponse(Guid correlationId) : base(correlationId)
    {
    }

    public MySubscriptionsListResponse()
    {
    }

    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}