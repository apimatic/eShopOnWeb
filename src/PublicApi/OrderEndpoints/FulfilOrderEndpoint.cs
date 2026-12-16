using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// Operator action: captures the authorized payment (fulfils the order), renewing a stale authorization first if needed.
/// </summary>
public class FulfilOrderEndpoint : IEndpoint<IResult, OrderActionRequest, PaymentWorkflowService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/fulfil",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PaymentWorkflowService workflow, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(new OrderActionRequest(orderId), workflow, cancellationToken);
            })
            .Produces<PaymentStateResponse>()
            .WithTags("OrderEndpoints");
    }

    public Task<IResult> HandleAsync(OrderActionRequest request, PaymentWorkflowService workflow)
    {
        return HandleAsync(request, workflow, CancellationToken.None);
    }

    private async Task<IResult> HandleAsync(OrderActionRequest request, PaymentWorkflowService workflow, CancellationToken cancellationToken)
    {
        var response = await workflow.FulfilOrderAsync(request.OrderId, cancellationToken);
        return Results.Ok(response);
    }
}
