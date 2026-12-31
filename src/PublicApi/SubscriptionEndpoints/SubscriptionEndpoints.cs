using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class ListSubscriptionPlansEndpoint(SubscriptionService service, BillingAction billing)
    : EndpointBaseAsync.WithoutRequest.WithActionResult<ListPlansResponse>
{
    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "List the available subscription plans", Tags = new[] { "Subscriptions" })]
    public override Task<ActionResult<ListPlansResponse>> HandleAsync(CancellationToken cancellationToken = default) =>
        billing.RunAsync(service.ListPlansAsync, cancellationToken);
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class SubscribeEndpoint(SubscriptionService service, BillingAction billing)
    : EndpointBaseAsync.WithRequest<SubscribeRequest>.WithActionResult<SubscribeResponse>
{
    [HttpPost("api/subscriptions")]
    [SwaggerOperation(Summary = "Enroll in a plan or return the existing subscription", Tags = new[] { "Subscriptions" })]
    [ProducesResponseType(typeof(ProblemDetails), 409)]
    [ProducesResponseType(typeof(ProblemDetails), 422)]
    public override Task<ActionResult<SubscribeResponse>> HandleAsync(
        [FromBody] SubscribeRequest request, CancellationToken cancellationToken = default) =>
        billing.RunAsync(ct => service.SubscribeAsync(User, request.ProductHandle, ct), cancellationToken);
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class MySubscriptionsEndpoint(SubscriptionService service, BillingAction billing)
    : EndpointBaseAsync.WithoutRequest.WithActionResult<MySubscriptionsResponse>
{
    [HttpGet("api/my-subscriptions")]
    [SwaggerOperation(Summary = "Read the current shopper's subscriptions", Tags = new[] { "Subscriptions" })]
    public override Task<ActionResult<MySubscriptionsResponse>> HandleAsync(CancellationToken cancellationToken = default) =>
        billing.RunAsync(ct => service.ListMineAsync(User, ct), cancellationToken);
}
