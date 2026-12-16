using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class PlaceOrderEndpoint : IEndpoint<IResult, PlaceOrderRequest, IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, [FromBody] PlaceOrderRequest request, IPaymentService paymentService) =>
            {
                request.BuyerId = httpContext.User.Identity?.Name ?? string.Empty;
                return await HandleAsync(request, paymentService);
            })
            .Produces<PlaceOrderResponse>(201)
            .Produces(400)
            .Produces(401)
            .Produces(404)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(PlaceOrderRequest request, IPaymentService paymentService)
    {
        if (string.IsNullOrWhiteSpace(request.BuyerId))
        {
            return Results.Unauthorized();
        }

        var items = request.Items?.Select(i => new PlaceOrderItemInput
        {
            CatalogItemId = i.CatalogItemId != 0 ? i.CatalogItemId : (i.Id != 0 ? i.Id : i.ProductId),
            Quantity = i.Quantity != 0 ? i.Quantity : i.Units
        }).ToList() ?? new();
        if (items.Count == 0 && request.CatalogItemId.HasValue)
        {
            items.Add(new PlaceOrderItemInput
            {
                CatalogItemId = request.CatalogItemId.Value,
                Quantity = request.Quantity ?? 1
            });
        }

        var command = new PlaceOrderCommand
        {
            BuyerId = request.BuyerId,
            Items = items,
            ShippingAddress = request.ShippingAddress is null ? null : new ShippingAddressInput
            {
                Street = request.ShippingAddress.Street,
                City = request.ShippingAddress.City,
                State = request.ShippingAddress.State,
                Country = request.ShippingAddress.Country,
                ZipCode = request.ShippingAddress.ZipCode ?? request.ShippingAddress.PostalCode ?? request.ShippingAddress.Zip
            }
        };

        var result = await paymentService.PlaceOrderAsync(command);
        if (!result.Success || result.Value is null)
        {
            return PaymentEndpointResults.Error(result);
        }

        var summary = result.Value;
        var response = new PlaceOrderResponse(request.CorrelationId())
        {
            OrderId = summary.OrderId,
            PaymentStatus = summary.PaymentStatus,
            FulfilmentStatus = summary.FulfilmentStatus,
            Total = summary.Total,
            Currency = summary.Currency,
            Order = summary
        };

        return Results.Created($"api/orders/{summary.OrderId}", response);
    }
}

