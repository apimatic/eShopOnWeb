using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class ListSubscriptionPlansEndpoint(SubscriptionActions actions) : EndpointBaseAsync
    .WithoutRequest.WithActionResult<SubscriptionPlansResponse>
{
    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "List available recurring plans", Tags = new[] { "Subscriptions" })]
    public override Task<ActionResult<SubscriptionPlansResponse>> HandleAsync(CancellationToken cancellationToken = default) =>
        actions.ExecuteAsync<SubscriptionPlansResponse>(this, async (service, _, ct) =>
            await service.PlansAsync(ct), cancellationToken);
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class SubscribeEndpoint(SubscriptionActions actions) : EndpointBaseAsync
    .WithRequest<SubscribeRequest>.WithActionResult<SubscriptionDetails>
{
    [HttpPost("api/subscriptions")]
    [SwaggerOperation(Summary = "Enroll once in a plan or return the existing enrollment", Tags = new[] { "Subscriptions" })]
    public override Task<ActionResult<SubscriptionDetails>> HandleAsync([FromBody] SubscribeRequest request,
        CancellationToken cancellationToken = default) =>
        actions.ExecuteAsync<SubscriptionDetails>(this, async (service, user, ct) =>
        {
            if (string.IsNullOrWhiteSpace(user.Email))
                return Problem(statusCode: 422, title: "A shopper email is required for billing.");

            var subscription = await service.SubscribeAsync(user, request.PlanHandle, ct);
            if (subscription == null)
                return Problem(statusCode: 400, title: "Choose an available plan handle.");
            return subscription;
        }, cancellationToken);
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class MySubscriptionsEndpoint(SubscriptionActions actions) : EndpointBaseAsync
    .WithoutRequest.WithActionResult<MySubscriptionsResponse>
{
    [HttpGet("api/my-subscriptions")]
    [SwaggerOperation(Summary = "List the signed-in shopper's subscriptions", Tags = new[] { "Subscriptions" })]
    public override Task<ActionResult<MySubscriptionsResponse>> HandleAsync(CancellationToken cancellationToken = default) =>
        actions.ExecuteAsync<MySubscriptionsResponse>(this, async (service, user, ct) =>
            await service.MineAsync(user.Id, ct), cancellationToken);
}
