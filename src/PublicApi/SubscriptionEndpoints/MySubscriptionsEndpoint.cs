using System.Collections.Generic;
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

public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse(System.Guid correlationId) : base(correlationId)
    {
    }

    public ListMySubscriptionsResponse()
    {
    }

    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}

/// <summary>
/// List the authenticated user's subscriptions in the configured product family
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, ISubscriptionBilling, ClaimsPrincipal>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionBilling billing, ClaimsPrincipal user, CancellationToken ct) =>
            {
                return await HandleAsync(billing, user, ct);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(ISubscriptionBilling billing, ClaimsPrincipal user)
        => HandleAsync(billing, user, CancellationToken.None);

    public async Task<IResult> HandleAsync(ISubscriptionBilling billing, ClaimsPrincipal user, CancellationToken ct)
    {
        var userName = user.FindFirst(ClaimTypes.Name)?.Value;
        if (string.IsNullOrWhiteSpace(userName))
            return Results.Unauthorized();

        var response = new ListMySubscriptionsResponse();
        response.Subscriptions.AddRange(await billing.ListMineAsync(userName, ct));
        return Results.Ok(response);
    }
}
