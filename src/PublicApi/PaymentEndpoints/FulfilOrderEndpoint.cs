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

public class FulfilOrderEndpoint : IEndpoint<IResult, FulfilOrderRequest>
{
    private readonly PaymentService _payments;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly PayPalOptions _payPalOptions;

    public FulfilOrderEndpoint(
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
        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int orderId) =>
            {
                return await HandleAsync(new FulfilOrderRequest { OrderId = orderId });
            })
            .Produces<OrderResponse>()
            .WithTags("Orders");
    }

    public async Task<IResult> HandleAsync(FulfilOrderRequest request)
    {
        var order = await _payments.FulfilOrderAsync(
            request.OrderId,
            _httpContextAccessor.HttpContext?.RequestAborted ?? default);

        return Results.Ok(PaymentApiMapping.ToOrderResponse(order, _payPalOptions.Currency));
    }
}
