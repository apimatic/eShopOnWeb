using System.Linq;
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

public class CreateOrderEndpoint : IEndpoint<IResult, CreateOrderRequest>
{
    private readonly PaymentService _payments;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly PayPalOptions _payPalOptions;

    public CreateOrderEndpoint(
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
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (CreateOrderRequest request) =>
            {
                return await HandleAsync(request);
            })
            .Produces<OrderResponse>()
            .WithTags("Orders");
    }

    public async Task<IResult> HandleAsync(CreateOrderRequest request)
    {
        var buyerId = EndpointIdentity.RequireBuyerId(_httpContextAccessor);
        var items = request.Items
            .Select(i => (i.CatalogItemId, i.Quantity))
            .ToList();
        var address = PaymentApiMapping.ToAddress(request.ShippingAddress);
        var order = await _payments.CreateOrderAsync(
            buyerId,
            address,
            items,
            _httpContextAccessor.HttpContext?.RequestAborted ?? default);

        return Results.Created(
            $"api/orders/{order.Id}",
            PaymentApiMapping.ToOrderResponse(order, _payPalOptions.Currency));
    }
}
