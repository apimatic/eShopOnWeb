using System.Globalization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class PayOrderEndpoint : IEndpoint<IResult, PayOrderRequest, IOrderPaymentService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public PayOrderEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PayOrderRequest request, IOrderPaymentService orderPaymentService) =>
            {
                return await HandleAsync(request, orderPaymentService);
            })
            .Produces<PayOrderResponse>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(PayOrderRequest request, IOrderPaymentService orderPaymentService)
    {
        var routeValue = _httpContextAccessor.HttpContext?.Request.RouteValues["orderId"]?.ToString();
        if (!int.TryParse(routeValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var orderId))
        {
            throw new PaymentOperationException(400, "A valid orderId route value is required.");
        }

        var buyerId = UserIdentity.GetUserName(_httpContextAccessor.HttpContext);
        var command = new PayOrderCommand
        {
            PaymentMethodId = request.PaymentMethodId ?? request.SavedCardId,
            Card = request.ResolveCard()?.ToPayPalCardDetails()
        };

        var order = await orderPaymentService.PayOrderAsync(buyerId, orderId, command, default);
        var response = new PayOrderResponse(request.CorrelationId())
        {
            OrderId = order.Id,
            PaymentStatus = order.PaymentStatus.ToString(),
            PayPalOrderId = order.PayPalOrderId,
            AuthorizationId = order.PayPalAuthorizationId,
            AuthorizationStatus = order.AuthorizationStatus,
            AuthorizationExpiresAt = order.AuthorizationExpiresAt,
            AuthorizedAt = order.AuthorizedAt,
            Amount = order.Total(),
            Currency = order.PaymentCurrency ?? string.Empty
        };

        return Results.Ok(response);
    }
}
