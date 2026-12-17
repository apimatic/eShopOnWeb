using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class CreateOrderEndpoint : IEndpoint<IResult, CreateOrderRequest, PaymentService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public CreateOrderEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateOrderRequest request, PaymentService paymentService) =>
            {
                return await HandleAsync(request, paymentService);
            })
            .Produces<OrderPaymentView>(StatusCodes.Status201Created)
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateOrderRequest request, PaymentService paymentService)
    {
        try
        {
            var buyerId = EndpointHelpers.GetCallerId(_httpContextAccessor.HttpContext);
            var itemRequests = request.Items ?? request.OrderItems ?? new List<OrderItemRequest>();
            var input = new CreateOrderInput
            {
                Items = itemRequests.Select(item => new OrderItemInput
                {
                    CatalogItemId = item.CatalogItemId != 0 ? item.CatalogItemId : item.Id != 0 ? item.Id : item.ProductId,
                    Quantity = item.Quantity
                }).ToList(),
                ShippingAddress = (request.ShippingAddress ?? request.ShipToAddress)?.ToAddress()
            };

            var result = await paymentService.CreateOrderAsync(buyerId, input);
            return Results.Created($"api/orders/{result.OrderId}", result);
        }
        catch (PaymentOperationException ex)
        {
            return EndpointHelpers.Error(ex);
        }
    }
}

public class CreateOrderRequest : BaseRequest
{
    public List<OrderItemRequest>? Items { get; set; }
    public List<OrderItemRequest>? OrderItems { get; set; }
    public AddressRequest? ShippingAddress { get; set; }
    public AddressRequest? ShipToAddress { get; set; }
}

public class OrderItemRequest
{
    public int CatalogItemId { get; set; }
    public int Id { get; set; }
    public int ProductId { get; set; }
    public int Quantity { get; set; }
}

public class AddressRequest
{
    public string? Street { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Region { get; set; }
    public string? Country { get; set; }
    public string? CountryCode { get; set; }
    public string? ZipCode { get; set; }
    public string? PostalCode { get; set; }

    public Address ToAddress()
    {
        var street = FirstNonEmpty(Street, AddressLine1) ?? "123 Main St";
        var city = FirstNonEmpty(City) ?? "Kent";
        var state = FirstNonEmpty(State, Region) ?? "OH";
        var country = FirstNonEmpty(CountryCode, Country) ?? "US";
        var zip = FirstNonEmpty(ZipCode, PostalCode) ?? "44240";
        return new Address(street, city, state, country, zip);
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
    }
}
