using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.Extensions.Options;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class CreateOrderEndpoint : IEndpoint<IResult, CreateOrderRequest, IPaymentService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly IOptions<PayPalSettings> _payPalSettings;

    public CreateOrderEndpoint(IHttpContextAccessor httpContextAccessor, IOptions<PayPalSettings> payPalSettings)
    {
        _httpContextAccessor = httpContextAccessor;
        _payPalSettings = payPalSettings;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreateOrderRequest request, IPaymentService paymentService) => await HandleAsync(request, paymentService))
            .Produces<OrderDto>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateOrderRequest request, IPaymentService paymentService)
    {
        var buyerId = PaymentEndpointMapping.GetCallerIdentity(_httpContextAccessor.HttpContext!);
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "IDENTITY_REQUIRED", "A signed-in shopper identity is required.");
        }

        var order = await paymentService.CreateOrderAsync(
            buyerId,
            request.ResolveItems(),
            request.ResolveShippingAddress());

        var response = PaymentEndpointMapping.ToDto(order, _payPalSettings.Value.Currency);
        return Results.Created($"api/orders/{response.OrderId}", response);
    }
}
