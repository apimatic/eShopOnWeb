using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Payments;
using Microsoft.Extensions.Options;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class PayOrderEndpoint : IEndpoint<IResult, PayOrderRequest>
{
    private readonly PaymentService _payments;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly PayPalOptions _payPalOptions;

    public PayOrderEndpoint(
        PaymentService payments,
        IHttpContextAccessor httpContextAccessor,
        IOptions<PayPalOptions> payPalOptions)
    {
        _payments = payments;
        _httpContextAccessor = httpContextAccessor;
        _payPalOptions = payPalOptions.Value;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int orderId, PayOrderRequest request) =>
            {
                request.OrderId = orderId;
                return await HandleAsync(request);
            })
            .Produces<OrderResponse>()
            .WithTags("Orders");
    }

    public async Task<IResult> HandleAsync(PayOrderRequest request)
    {
        var buyerId = EndpointIdentity.RequireBuyerId(_httpContextAccessor);
        var paymentMethodId = PaymentApiMapping.ParseOptionalInt(request.PaymentMethodId)
            ?? PaymentApiMapping.ParseOptionalInt(request.SavedPaymentMethodId);
        var card = PaymentApiMapping.ToCardPaymentInput(request, request.Card);

        var order = await _payments.PayOrderAsync(
            buyerId,
            request.OrderId,
            card,
            paymentMethodId,
            _httpContextAccessor.HttpContext?.RequestAborted ?? default);

        return Results.Ok(PaymentApiMapping.ToOrderResponse(order, _payPalOptions.Currency));
    }
}
