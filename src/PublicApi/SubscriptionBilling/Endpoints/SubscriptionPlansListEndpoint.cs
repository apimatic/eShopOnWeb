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

/// <summary>Lists the subscribable plans in the configured Maxio product family.</summary>
public class SubscriptionPlansListEndpoint : IEndpoint<IResult, ISubscriptionService>
{
    private readonly ILogger<SubscriptionPlansListEndpoint> _logger;

    public SubscriptionPlansListEndpoint(ILogger<SubscriptionPlansListEndpoint> logger)
    {
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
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
            .Produces<ListSubscriptionPlansResponse>()
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionBilling");
    }

    public Task<IResult> HandleAsync(ISubscriptionService subscriptionService) =>
        HandleAsync(subscriptionService, CancellationToken.None);

    public async Task<IResult> HandleAsync(ISubscriptionService subscriptionService, CancellationToken cancellationToken)
    {
        var response = new ListSubscriptionPlansResponse();
        var plans = await subscriptionService.ListPlansAsync(cancellationToken);
        response.Plans.AddRange(plans);
        return Results.Ok(response);
    }
}

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public ListSubscriptionPlansResponse() { }

    public List<SubscriptionPlanDto> Plans { get; set; } = new();
}
