using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// List the subscriptions that belong to the authenticated user
/// </summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, IMaxioClient, UserManager<ApplicationUser>>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public MySubscriptionListEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (IMaxioClient maxioClient, UserManager<ApplicationUser> userManager) =>
            {
                return await HandleAsync(maxioClient, userManager);
            })
           .Produces<ListMySubscriptionsResponse>()
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(IMaxioClient maxioClient, UserManager<ApplicationUser> userManager)
    {
        var response = new ListMySubscriptionsResponse();

        var principal = _httpContextAccessor.HttpContext?.User ?? new ClaimsPrincipal(new ClaimsIdentity());

        var user = await SubscriptionUserResolver.ResolveAsync(principal, userManager);
        if (user == null)
        {
            return Results.Unauthorized();
        }

        var customerReference = SubscriptionCustomerReference.ForUser(user.Id);

        var customer = await maxioClient.FindCustomerByReferenceAsync(customerReference);
        if (customer == null)
        {
            // The user has never subscribed: an empty list is the correct answer, not an error.
            return Results.Ok(response);
        }

        var subscriptions = await maxioClient.ListCustomerSubscriptionsAsync(customer.Id);

        foreach (var subscription in subscriptions.OrderByDescending(subscription => subscription.Id))
        {
            response.Subscriptions.Add(subscription.ToDto());
        }

        return Results.Ok(response);
    }
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse()
    {
    }

    public ListMySubscriptionsResponse(Guid correlationId) : base(correlationId)
    {
    }

    public List<SubscriptionDto> Subscriptions { get; } = new();
}