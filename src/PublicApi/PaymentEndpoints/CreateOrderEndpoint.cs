using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class CreateOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateOrderRequest request, HttpContext httpContext, IOrderPaymentService paymentService, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(request, httpContext, paymentService, cancellationToken);
            })
            .Produces<CreateOrderResponse>(StatusCodes.Status201Created)
            .WithTags("OrderPaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(
        CreateOrderRequest request,
        HttpContext httpContext,
        IOrderPaymentService paymentService,
        CancellationToken cancellationToken)
    {
        var username = PaymentEndpointHelpers.GetUsername(httpContext);
        var items = request.Items ?? request.OrderItems;
        var itemInputs = (items ?? new List<CreateOrderItemRequest>())
            .Select(i => new CreateOrderItemInput(
                i.CatalogItemId != 0 ? i.CatalogItemId : (i.Id != 0 ? i.Id : i.ProductId),
                i.Quantity))
            .ToList();

        var address = request.ShippingAddress;
        var shippingAddress = new Address(
            address?.Street ?? address?.AddressLine1 ?? "123 Main St",
            address?.City ?? "San Jose",
            address?.State ?? "CA",
            address?.Country ?? address?.CountryCode ?? "US",
            address?.ZipCode ?? address?.PostalCode ?? "95131");

        var order = await paymentService.CreateOrderAsync(username, itemInputs, shippingAddress, cancellationToken);
        var response = new CreateOrderResponse
        {
            OrderId = order.Id,
            Status = order.PaymentStatus.ToString(),
            PaymentStatus = order.PaymentStatus.ToString(),
            Total = order.Total(),
            Currency = order.Currency ?? string.Empty,
            OrderDate = order.OrderDate
        };
        return Results.Created($"api/orders/{order.Id}", response);
    }
}

public class CreateOrderRequest : BaseRequest
{
    public List<CreateOrderItemRequest>? Items { get; set; }
    public List<CreateOrderItemRequest>? OrderItems { get; set; }
    public ShippingAddressRequest? ShippingAddress { get; set; }
}

public class CreateOrderItemRequest
{
    public int CatalogItemId { get; set; }
    public int Id { get; set; }
    public int ProductId { get; set; }
    public int Quantity { get; set; } = 1;
}

public class ShippingAddressRequest
{
    public string? Street { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? CountryCode { get; set; }
    public string? ZipCode { get; set; }
    public string? PostalCode { get; set; }
}

public class CreateOrderResponse : BaseResponse
{
    public int OrderId { get; set; }
    public string Status { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
}
