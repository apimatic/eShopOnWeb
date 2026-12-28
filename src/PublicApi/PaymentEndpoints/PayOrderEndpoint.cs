using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class PayOrderRequest : BaseRequest
{
    public int OrderId { get; init; }
    public string Shopper { get; init; } = string.Empty;
    public PayInput Body { get; init; } = default!;
}

/// <summary>Authorizes (holds, does not take) the order total with a one-off card or a saved card.</summary>
public class PayOrderEndpoint : IEndpoint<IResult, PayOrderRequest, IOrderPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayInput body, ClaimsPrincipal user, IOrderPaymentService service) =>
            {
                return await HandleAsync(new PayOrderRequest { OrderId = orderId, Shopper = PaymentResults.Shopper(user), Body = body }, service);
            })
            .Produces<OrderView>()
            .WithTags("PaymentEndpoints");
    }

    public Task<IResult> HandleAsync(PayOrderRequest request, IOrderPaymentService service) =>
        PaymentResults.RunAsync(async () =>
        {
            return Results.Ok(await service.PayAsync(request.OrderId, request.Shopper, request.Body));
        });
}
