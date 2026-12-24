using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.PublicApi.Billing;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class SubscribeRequest : BaseRequest
{
    [Required, MaxLength(255)]
    public required string ProductHandle { get; init; }
}

public sealed class SubscriptionPlansResponse : BaseResponse
{
    public required List<SubscriptionPlan> Plans { get; init; }
}

public sealed class MySubscriptionsResponse : BaseResponse
{
    public required List<AccountSubscription> Subscriptions { get; init; }
}

public sealed class SubscribeResponse(SubscribeRequest request) : BaseResponse(request.CorrelationId())
{
    public required AccountSubscription Subscription { get; init; }
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class SubscriptionPlansEndpoint(BillingActions billing) : EndpointBaseAsync
    .WithoutRequest.WithActionResult<SubscriptionPlansResponse>
{
    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "List available subscription plans", Tags = new[] { "Subscriptions" })]
    public override Task<ActionResult<SubscriptionPlansResponse>> HandleAsync(CancellationToken cancellationToken = default) =>
        billing.RunAsync(User, async (service, _, ct) => new SubscriptionPlansResponse
        {
            Plans = await service.ListPlansAsync(ct)
        }, cancellationToken);
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class SubscribeEndpoint(BillingActions billing) : EndpointBaseAsync
    .WithRequest<SubscribeRequest>.WithActionResult<SubscribeResponse>
{
    [HttpPost("api/subscriptions")]
    [ProducesResponseType(typeof(SubscribeResponse), 200)]
    [ProducesResponseType(typeof(ProblemDetails), 202)]
    [SwaggerOperation(Summary = "Enroll in a plan or return the existing enrollment", Tags = new[] { "Subscriptions" })]
    public override Task<ActionResult<SubscribeResponse>> HandleAsync(SubscribeRequest request, CancellationToken cancellationToken = default) =>
        billing.RunAsync(User, async (service, user, ct) => new SubscribeResponse(request)
        {
            Subscription = await service.SubscribeAsync(user, request.ProductHandle, ct)
        }, cancellationToken);
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class MySubscriptionsEndpoint(BillingActions billing) : EndpointBaseAsync
    .WithoutRequest.WithActionResult<MySubscriptionsResponse>
{
    [HttpGet("api/my-subscriptions")]
    [SwaggerOperation(Summary = "List my current billing records", Tags = new[] { "Subscriptions" })]
    public override Task<ActionResult<MySubscriptionsResponse>> HandleAsync(CancellationToken cancellationToken = default) =>
        billing.RunAsync(User, async (service, user, ct) => new MySubscriptionsResponse
        {
            Subscriptions = await service.MySubscriptionsAsync(user, ct)
        }, cancellationToken);
}
