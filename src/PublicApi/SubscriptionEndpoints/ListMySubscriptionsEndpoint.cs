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

/// <summary>
/// Lists the authenticated caller's subscriptions from Maxio
/// </summary>
public record ListMySubscriptionsCall(ClaimsPrincipal User, CancellationToken Ct);

public class ListMySubscriptionsEndpoint : IEndpoint<IResult, ListMySubscriptionsCall, MaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, MaxioSubscriptionService service, CancellationToken ct) => await HandleAsync(new ListMySubscriptionsCall(user, ct), service))
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ListMySubscriptionsCall call, MaxioSubscriptionService service)
    {
        var (user, ct) = call;
        var userName = user.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(userName)) return Results.Unauthorized();
        try
        {
            var response = new ListMySubscriptionsResponse();
            response.Subscriptions.AddRange(await service.ListMySubscriptionsAsync(userName, ct));
            return Results.Ok(response);
        }
        catch (MaxioServiceException ex)
        {
            return SubscriptionEndpointHelper.ToResult(ex);
        }
    }
}
