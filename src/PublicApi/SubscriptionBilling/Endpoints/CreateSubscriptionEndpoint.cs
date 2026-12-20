using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling.Endpoints;

/// <summary>Subscribes the authenticated eShopOnWeb user to a Maxio plan (idempotently).</summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionService>
{
    private readonly IUserReferenceProvider _userReferenceProvider;
    private readonly ILogger<CreateSubscriptionEndpoint> _logger;

    public CreateSubscriptionEndpoint(
        IUserReferenceProvider userReferenceProvider,
        ILogger<CreateSubscriptionEndpoint> logger)
    {
        _userReferenceProvider = userReferenceProvider;
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreateSubscriptionRequest request, ISubscriptionService subscriptionService, CancellationToken cancellationToken) =>
            {
                try
                {
                    return await HandleAsync(request, subscriptionService, cancellationToken);
                }
                catch (Exception ex)
                {
                    return SubscriptionErrorHandler.Handle(ex, _logger);
                }
            })
            .Produces<CreateSubscriptionResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionBilling");
    }

    public Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionService subscriptionService) =>
        HandleAsync(request, subscriptionService, CancellationToken.None);

    public async Task<IResult> HandleAsync(
        CreateSubscriptionRequest request,
        ISubscriptionService subscriptionService,
        CancellationToken cancellationToken)
    {
        var response = new CreateSubscriptionResponse(request.CorrelationId());

        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.BadRequest(new { error = "PlanHandle is required. Use a handle from /api/subscription-plans." });
        }

        var userReference = _userReferenceProvider.GetUserReference();
        response.Subscription = await subscriptionService.SubscribeAsync(userReference, request.PlanHandle, cancellationToken);

        _logger.LogInformation("Subscription request completed for a JWT-authenticated user; subscription {SubscriptionId}, existing={AlreadySubscribed}.",
            response.Subscription.Id, response.Subscription.AlreadySubscribed);

        return Results.Ok(response);
    }
}

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>The stable API handle of a plan returned by GET /api/subscription-plans.</summary>
    public string PlanHandle { get; set; } = string.Empty;
}

public class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId) { }
    public CreateSubscriptionResponse() { }

    public SubscriptionDto Subscription { get; set; } = new();
}
