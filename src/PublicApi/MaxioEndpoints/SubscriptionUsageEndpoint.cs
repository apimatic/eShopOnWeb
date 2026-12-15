using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.MaxioBilling;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

/// <summary>
/// Shows the signed-in shopper's metered usage for one day.
/// </summary>
public class SubscriptionUsageEndpoint : IEndpoint<IResult, UsageRequest, MaxioGateway>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SubscriptionUsageEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                (int subscriptionId, DateOnly date, MaxioGateway gateway) =>
                {
                    return await HandleAsync(new UsageRequest(subscriptionId, date), gateway);
                })
            .Produces<UsageResponseDto>()
            .WithTags("MaxioEndpoints");
    }

    public async Task<IResult> HandleAsync(UsageRequest request, MaxioGateway gateway)
    {
        var userName = MaxioEndpointUser.RequireUserName(_httpContextAccessor);
        var cancellationToken = MaxioEndpointUser.RequestToken(_httpContextAccessor);
        await gateway.EnsureOwnedAsync(userName, request.SubscriptionId, cancellationToken);
        var usage = await gateway.GetUsageAsync(request.SubscriptionId, request.Date, cancellationToken);

        var response = new UsageResponseDto(request.CorrelationId())
        {
            Date = usage.Date,
            TotalQuantity = usage.TotalQuantity,
            Truncated = usage.Truncated,
            Components = usage.Components
                .Select(line => new UsageLineDto
                {
                    ComponentId = line.ComponentId,
                    ComponentHandle = line.ComponentHandle,
                    ComponentName = line.ComponentName,
                    Quantity = line.Quantity
                })
                .ToList()
        };
        return Results.Ok(response);
    }
}
