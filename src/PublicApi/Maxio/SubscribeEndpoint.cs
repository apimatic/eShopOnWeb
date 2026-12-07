using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public class SubscribeRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

/// <summary>
/// Subscribes the signed-in shopper to a plan, without card details
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, UserManager<ApplicationUser> users,
                IMaxioBillingService billing, CancellationToken ct) =>
                await MaxioEndpointSupport.RunAsync(async () =>
                {
                    var name = MaxioEndpointSupport.CallerName(user);
                    if (string.IsNullOrEmpty(name))
                        return MaxioEndpointSupport.Fail(401, "The token does not identify a user.");
                    if (string.IsNullOrWhiteSpace(request.PlanHandle))
                        return MaxioEndpointSupport.Fail(400, "A plan handle is required.");

                    var account = await users.FindByNameAsync(name);
                    var sub = await billing.SubscribeAsync(new Caller(name, account?.Email), request.PlanHandle, ct);
                    return Results.Created($"api/subscriptions/{sub.SubscriptionId}", sub);
                }))
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .WithTags(MaxioEndpointSupport.Tag);
    }
}
