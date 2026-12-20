using System;
using System.Collections.Generic;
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

/// <summary>Lists the authenticated user's subscriptions as recorded in Maxio.</summary>
public class MySubscriptionsListEndpoint : IEndpoint<IResult, ISubscriptionService>
{
    private readonly IUserReferenceProvider _userReferenceProvider;
    private readonly ILogger<MySubscriptionsListEndpoint> _logger;

    public MySubscriptionsListEndpoint(
        IUserReferenceProvider userReferenceProvider,
        ILogger<MySubscriptionsListEndpoint> logger)
    {
        _userReferenceProvider = userReferenceProvider;
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ISubscriptionService subscriptionService, CancellationToken cancellationToken) =>
            {
                try
                {
                    return await HandleAsync(subscriptionService, cancellationToken);
                }
                catch (Exception ex)
                {
                    return SubscriptionErrorHandler.Handle(ex, _logger);
                }
            })
            .Produces<ListMySubscriptionsResponse>()
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionBilling");
    }

    public Task<IResult> HandleAsync(ISubscriptionService subscriptionService) =>
        HandleAsync(subscriptionService, CancellationToken.None);

    public async Task<IResult> HandleAsync(ISubscriptionService subscriptionService, CancellationToken cancellationToken)
    {
        var response = new ListMySubscriptionsResponse();
        var userReference = _userReferenceProvider.GetUserReference();
        var subscriptions = await subscriptionService.ListMySubscriptionsAsync(userReference, cancellationToken);
        response.Subscriptions.AddRange(subscriptions);
        return Results.Ok(response);
    }
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public ListMySubscriptionsResponse() { }

    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}
