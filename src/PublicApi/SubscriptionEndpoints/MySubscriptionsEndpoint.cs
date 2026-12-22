using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// List the authenticated user's subscriptions, read live from Maxio (the billing system
/// of record) via the user's Maxio customer.
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, MaxioSubscriptionService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public MySubscriptionsEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (MaxioSubscriptionService service) =>
            {
                return await HandleAsync(service);
            })
           .Produces<MySubscriptionsResponse>()
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(MaxioSubscriptionService service)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        if (httpContext is null || UserIdentity.GetUserName(httpContext.User) is not { } userName)
        {
            return Results.Unauthorized();
        }

        var response = new MySubscriptionsResponse();

        try
        {
            response.Subscriptions.AddRange(await service.ListMySubscriptionsAsync(userName, httpContext.RequestAborted));
        }
        catch (MaxioBillingException ex)
        {
            return MaxioBillingErrorResults.Map(ex);
        }

        return Results.Ok(response);
    }
}