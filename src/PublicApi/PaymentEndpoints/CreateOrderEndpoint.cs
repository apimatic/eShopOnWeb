using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class CreateOrderEndpoint : IEndpoint<IResult, CreateOrderRequest>
{
    private readonly PaymentService _paymentService;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public CreateOrderEndpoint(PaymentService paymentService, IHttpContextAccessor httpContextAccessor)
    {
        _paymentService = paymentService;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreateOrderRequest request) => await HandleAsync(request))
            .Produces<OrderView>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateOrderRequest request)
    {
        var buyerId = PaymentEndpointHelpers.GetBuyerId(_httpContextAccessor.HttpContext);
        var input = new CreateOrderInput
        {
            Items = request.Items
                .Select(i => new CreateOrderItemInput { CatalogItemId = i.ResolveCatalogItemId(), Quantity = i.Quantity })
                .ToList(),
            ShippingAddress = request.ShippingAddress == null
                ? null
                : new CreateOrderShippingAddress
                {
                    Street = request.ShippingAddress.Street ?? request.ShippingAddress.AddressLine1,
                    City = request.ShippingAddress.City,
                    State = request.ShippingAddress.State,
                    Country = request.ShippingAddress.Country ?? request.ShippingAddress.CountryCode,
                    ZipCode = request.ShippingAddress.ZipCode ?? request.ShippingAddress.PostalCode
                }
        };

        var order = await _paymentService.CreateOrderAsync(buyerId, input, PaymentEndpointHelpers.GetCancellationToken(_httpContextAccessor.HttpContext));
        return Results.Created($"api/orders/{order.OrderId}", order);
    }
}
