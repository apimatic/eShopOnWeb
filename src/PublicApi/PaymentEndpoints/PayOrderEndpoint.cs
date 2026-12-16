using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Services;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class PayOrderEndpoint : IEndpoint<IResult, PayOrderRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, int orderId, PayOrderRequest request, PaymentService paymentService) =>
            {
                request.OrderId = orderId;
                request.ShopperId = PaymentEndpointHelpers.GetShopperId(httpContext.User);
                return await HandleAsync(request, paymentService);
            })
            .Produces<PayOrderResponse>()
            .WithTags("OrderPaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(PayOrderRequest request, PaymentService paymentService)
    {
        var paymentMethodId = request.PaymentMethodId ?? request.SavedPaymentMethodId ?? request.SavedCardId ?? request.PaymentMethod ?? request.CardId;
        if (paymentMethodId.HasValue && paymentMethodId.Value <= 0)
        {
            throw new PaymentValidationException("paymentMethodId must be a positive integer.");
        }

        var card = paymentMethodId.HasValue ? null : PaymentEndpointHelpers.ParseCard(request);
        var result = await paymentService.PayOrderAsync(
            request.ShopperId,
            request.OrderId,
            new PayOrderData(paymentMethodId, card));

        var order = result.Order;
        var response = new PayOrderResponse
        {
            OrderId = order.Id,
            PaymentStatus = order.PaymentStatus.ToString(),
            PaymentState = order.PaymentStatus.ToString(),
            FulfillmentStatus = order.FulfillmentStatus.ToString(),
            PayPalOrderId = order.PayPalOrderId,
            PayPalInvoiceId = order.PayPalInvoiceId,
            AuthorizationId = order.PayPalAuthorizationId,
            AuthorizationStatus = order.PayPalAuthorizationStatus,
            AuthorizationExpiresAt = order.AuthorizationExpiresAt,
            Amount = order.Total(),
            Currency = order.Currency,
            CardBrand = result.CardBrand,
            CardLast4 = result.CardLast4,
            AlreadyAuthorized = result.AlreadyAuthorized
        };
        return Results.Ok(response);
    }
}
