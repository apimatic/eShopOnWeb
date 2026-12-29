using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class MySubscriptionsResponse : BaseResponse
{
    public MySubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public MySubscriptionsResponse() { }

    public List<SubscriptionDto> Subscriptions { get; set; } = new();

    /// <summary>True when the list was cut short by the page cap.</summary>
    public bool IsTruncated { get; set; }
}

/// <summary>
/// Lists the caller's subscriptions
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService service, IShopperDirectory directory, ClaimsPrincipal user, CancellationToken ct) =>
                await HandleAsync(service, directory, user, ct))
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(ISubscriptionService service, IShopperDirectory directory, ClaimsPrincipal user, CancellationToken ct) =>
        SubscriptionEndpointSupport.RunAsync(user, directory, ct, async shopper =>
        {
            var result = await service.ListMineAsync(shopper, ct);
            var response = new MySubscriptionsResponse { IsTruncated = result.IsTruncated };
            response.Subscriptions.AddRange(result.Subscriptions.Select(SubscriptionDto.From));
            return Results.Ok(response);
        });
}
