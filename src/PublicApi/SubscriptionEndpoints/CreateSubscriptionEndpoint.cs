using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequest : BaseRequest
{
    /// <summary>Handle of one of the plans returned by GET /api/subscription-plans.</summary>
    public string? PlanHandle { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
}

public class SubscribeResponse : BaseResponse
{
    public SubscribeResponse(System.Guid correlationId) : base(correlationId) { }
    public SubscribeResponse() { }

    public SubscriptionDto Subscription { get; set; } = new();
}

/// <summary>
/// Subscribes the caller (identity from the JWT) to a plan. Repeating the call is safe.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, SubscribeRequest, IMaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, IMaxioSubscriptionService service, HttpContext http) =>
            {
                var userName = http.User.Identity?.Name;
                if (string.IsNullOrWhiteSpace(userName)) return Results.Unauthorized();
                if (string.IsNullOrWhiteSpace(request.PlanHandle))
                    return Results.BadRequest(new { message = "planHandle is required." });

                var result = await service.SubscribeAsync(userName, request.PlanHandle.Trim(),
                    request.FirstName, request.LastName, http.RequestAborted);
                var body = new SubscribeResponse(request.CorrelationId()) { Subscription = result.Subscription };
                return result.Created ? Results.Created("api/my-subscriptions", body) : Results.Ok(body);
            })
            .Produces<SubscribeResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscribeRequest request, IMaxioSubscriptionService service)
        => Task.FromResult(Results.Ok());
}
