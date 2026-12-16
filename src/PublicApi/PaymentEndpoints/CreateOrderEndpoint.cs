using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class CreateOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, IPaymentService paymentService, CancellationToken cancellationToken) =>
            {
                var buyerId = PaymentRequestParser.RequireUserName(httpContext);
                using var body = await PaymentRequestParser.ReadBodyAsync(httpContext, cancellationToken);
                if (body is null || body.RootElement.ValueKind != JsonValueKind.Object)
                {
                    throw new PaymentOperationException(400, "An order request body is required.", "ORDER_REQUEST_REQUIRED");
                }

                var items = PaymentRequestParser.ParseOrderItems(body.RootElement);
                var shipping = PaymentRequestParser.ParseShippingAddress(body.RootElement);
                var order = await paymentService.CreateOrderAsync(buyerId, items, shipping, cancellationToken);

                return Results.Created($"/api/orders/{order.OrderId}", new
                {
                    orderId = order.OrderId,
                    status = order.Status,
                    paymentStatus = order.PaymentStatus,
                    fulfillmentStatus = order.FulfillmentStatus,
                    orderDate = order.OrderDate,
                    total = order.Total,
                    currency = order.Currency,
                    items = order.Items,
                    payment = order.Payment,
                    order = order
                });
            })
            .Produces(StatusCodes.Status201Created)
            .WithTags("OrderPaymentEndpoints");
    }
}
