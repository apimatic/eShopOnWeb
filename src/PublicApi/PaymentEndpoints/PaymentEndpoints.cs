using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class CreateOrderEndpoint : IEndpoint<IResult, PlaceOrderApiRequest, IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlaceOrderApiRequest request, ClaimsPrincipal user, IPaymentService paymentService) =>
            {
                return await HandleAsync(request, user, paymentService);
            })
            .Produces<OrderView>()
            .WithTags("Orders");
    }

    public Task<IResult> HandleAsync(PlaceOrderApiRequest request, IPaymentService paymentService) =>
        HandleAsync(request, new ClaimsPrincipal(), paymentService);

    private static Task<IResult> HandleAsync(PlaceOrderApiRequest request, ClaimsPrincipal user, IPaymentService paymentService)
    {
        return PaymentEndpointHelpers.GuardAsync(async () =>
        {
            var buyerId = PaymentEndpointHelpers.CallerId(user);
            var lines = new List<PlaceOrderItem>();
            var raw = request.Items ?? request.OrderItems;
            if (raw is not null)
            {
                lines.AddRange(raw.Select(i => new PlaceOrderItem
                {
                    CatalogItemId = i.ResolveCatalogItemId(),
                    Quantity = i.ResolveQuantity()
                }));
            }
            else
            {
                var catalogId = request.CatalogItemId ?? request.ProductId ?? 0;
                if (catalogId > 0)
                {
                    lines.Add(new PlaceOrderItem
                    {
                        CatalogItemId = catalogId,
                        Quantity = request.Quantity ?? request.Units ?? 1
                    });
                }
            }

            PlaceOrderAddress? address = null;
            if (request.ShippingAddress is not null)
            {
                address = new PlaceOrderAddress
                {
                    Street = request.ShippingAddress.Street ?? "123 Main St.",
                    City = request.ShippingAddress.City ?? "Kent",
                    State = request.ShippingAddress.State ?? "OH",
                    Country = request.ShippingAddress.Country ?? "United States",
                    ZipCode = request.ShippingAddress.ZipCode ?? request.ShippingAddress.PostalCode ?? "44240"
                };
            }

            var order = await paymentService.PlaceOrderAsync(buyerId, lines, address);
            return Results.Created($"api/orders/{order.OrderId}", order);
        });
    }
}

public class PayOrderEndpoint : IEndpoint<IResult, PayOrderApiRequest, IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderApiRequest request, ClaimsPrincipal user, IPaymentService paymentService) =>
            {
                return await HandleAsync(orderId, request, user, paymentService);
            })
            .Produces<OrderView>()
            .WithTags("Orders");
    }

    public Task<IResult> HandleAsync(PayOrderApiRequest request, IPaymentService paymentService) =>
        HandleAsync(0, request, new ClaimsPrincipal(), paymentService);

    private static Task<IResult> HandleAsync(int orderId, PayOrderApiRequest request, ClaimsPrincipal user, IPaymentService paymentService)
    {
        return PaymentEndpointHelpers.GuardAsync(async () =>
        {
            var buyerId = PaymentEndpointHelpers.CallerId(user);
            var order = await paymentService.PayOrderAsync(buyerId, orderId, request.ToCommand());
            return Results.Ok(order);
        });
    }
}

public class FulfilOrderEndpoint : IEndpoint<IResult, int, IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/fulfil",
            [Authorize(Roles = PaymentEndpointHelpers.AdminRole, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, IPaymentService paymentService) =>
            {
                return await HandleAsync(orderId, paymentService);
            })
            .Produces<OrderView>()
            .WithTags("Orders");
    }

    public Task<IResult> HandleAsync(int orderId, IPaymentService paymentService)
    {
        return PaymentEndpointHelpers.GuardAsync(async () =>
        {
            var order = await paymentService.FulfilOrderAsync(orderId);
            return Results.Ok(order);
        });
    }
}

public class CancelOrderEndpoint : IEndpoint<IResult, int, IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/cancel",
            [Authorize(Roles = PaymentEndpointHelpers.AdminRole, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, IPaymentService paymentService) =>
            {
                return await HandleAsync(orderId, paymentService);
            })
            .Produces<OrderView>()
            .WithTags("Orders");
    }

    public Task<IResult> HandleAsync(int orderId, IPaymentService paymentService)
    {
        return PaymentEndpointHelpers.GuardAsync(async () =>
        {
            var order = await paymentService.CancelOrderAsync(orderId);
            return Results.Ok(order);
        });
    }
}

public class RefundOrderEndpoint : IEndpoint<IResult, RefundOrderApiRequest, IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundOrderApiRequest request, HttpContext httpContext, ClaimsPrincipal user, IPaymentService paymentService) =>
            {
                return await HandleAsync(orderId, request, httpContext, user, paymentService);
            })
            .Produces<RefundResult>()
            .WithTags("Orders");
    }

    public Task<IResult> HandleAsync(RefundOrderApiRequest request, IPaymentService paymentService) =>
        HandleAsync(0, request, null!, new ClaimsPrincipal(), paymentService);

    private static Task<IResult> HandleAsync(
        int orderId,
        RefundOrderApiRequest request,
        HttpContext httpContext,
        ClaimsPrincipal user,
        IPaymentService paymentService)
    {
        return PaymentEndpointHelpers.GuardAsync(async () =>
        {
            var callerId = PaymentEndpointHelpers.CallerId(user);
            var idempotencyKey = request?.IdempotencyKey;
            if (string.IsNullOrWhiteSpace(idempotencyKey))
                idempotencyKey = httpContext?.Request.Headers["Idempotency-Key"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(idempotencyKey))
                idempotencyKey = httpContext?.Request.Headers["X-Idempotency-Key"].FirstOrDefault();
            var result = await paymentService.RefundOrderAsync(
                orderId,
                callerId,
                PaymentEndpointHelpers.IsAdmin(user),
                request?.Amount,
                idempotencyKey ?? string.Empty);
            return Results.Ok(result);
        });
    }
}

public class GetMyOrdersEndpoint : IEndpoint<IResult, GetMyOrdersApiRequest, IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, IPaymentService paymentService) =>
            {
                return await HandleAsync(new GetMyOrdersApiRequest { BuyerId = PaymentEndpointHelpers.CallerId(user) }, paymentService);
            })
            .Produces<MyOrdersApiResponse>()
            .WithTags("Orders");
    }

    public async Task<IResult> HandleAsync(GetMyOrdersApiRequest request, IPaymentService paymentService)
    {
        return await PaymentEndpointHelpers.GuardAsync(async () =>
        {
            var orders = await paymentService.GetMyOrdersAsync(request.BuyerId);
            return Results.Ok(new MyOrdersApiResponse { Orders = orders.ToList() });
        });
    }
}

public class ReconciliationEndpoint : IEndpoint<IResult, GetReconciliationApiRequest, IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = PaymentEndpointHelpers.AdminRole, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, IPaymentService paymentService) =>
            {
                var request = new GetReconciliationApiRequest
                {
                    From = httpContext.Request.Query["from"].FirstOrDefault(),
                    To = httpContext.Request.Query["to"].FirstOrDefault()
                };
                return await HandleAsync(request, paymentService);
            })
            .Produces<ReconciliationReport>()
            .WithTags("Reconciliation");
    }

    public Task<IResult> HandleAsync(GetReconciliationApiRequest request, IPaymentService paymentService)
    {
        return PaymentEndpointHelpers.GuardAsync(async () =>
        {
            if (string.IsNullOrWhiteSpace(request.From) || string.IsNullOrWhiteSpace(request.To))
                throw new PaymentOperationException(400, "Both 'from' and 'to' ISO-8601 date-times are required.");
            if (!DateTimeOffset.TryParse(request.From.Replace(" ", "+"), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var from) ||
                !DateTimeOffset.TryParse(request.To.Replace(" ", "+"), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var to))
                throw new PaymentOperationException(400, "'from' and 'to' must be valid ISO-8601 date-times.");
            var report = await paymentService.ReconcileAsync(from, to);
            return Results.Ok(report);
        });
    }
}

public class SavePaymentMethodEndpoint : IEndpoint<IResult, SaveCardApiRequest, IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SaveCardApiRequest request, ClaimsPrincipal user, IPaymentService paymentService) =>
            {
                return await HandleAsync(request, user, paymentService);
            })
            .Produces<SaveCardApiResponse>()
            .WithTags("PaymentMethods");
    }

    public Task<IResult> HandleAsync(SaveCardApiRequest request, IPaymentService paymentService) =>
        HandleAsync(request, new ClaimsPrincipal(), paymentService);

    private static Task<IResult> HandleAsync(SaveCardApiRequest request, ClaimsPrincipal user, IPaymentService paymentService)
    {
        return PaymentEndpointHelpers.GuardAsync(async () =>
        {
            var buyerId = PaymentEndpointHelpers.CallerId(user);
            var saved = await paymentService.SaveCardAsync(buyerId, request.ToCardDetails());
            var response = new SaveCardApiResponse
            {
                PaymentMethodId = saved.PaymentMethodId,
                Brand = saved.Brand,
                LastDigits = saved.LastDigits,
                Expiry = saved.Expiry,
                CardholderName = saved.CardholderName,
                CardType = saved.CardType,
                CreatedAt = saved.CreatedAt
            };
            return Results.Created($"api/payment-methods/{response.PaymentMethodId}", response);
        });
    }
}

public class ListPaymentMethodsEndpoint : IEndpoint<IResult, GetMyOrdersApiRequest, IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, IPaymentService paymentService) =>
            {
                return await HandleAsync(new GetMyOrdersApiRequest { BuyerId = PaymentEndpointHelpers.CallerId(user) }, paymentService);
            })
            .Produces<SavedCardsApiResponse>()
            .WithTags("PaymentMethods");
    }

    public async Task<IResult> HandleAsync(GetMyOrdersApiRequest request, IPaymentService paymentService)
    {
        return await PaymentEndpointHelpers.GuardAsync(async () =>
        {
            var cards = await paymentService.GetSavedCardsAsync(request.BuyerId);
            return Results.Ok(new SavedCardsApiResponse { PaymentMethods = cards.ToList() });
        });
    }
}

public class DeletePaymentMethodEndpoint : IEndpoint<IResult, int, IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int paymentMethodId, ClaimsPrincipal user, IPaymentService paymentService) =>
            {
                return await HandleAsync(paymentMethodId, user, paymentService);
            })
            .WithTags("PaymentMethods");
    }

    public Task<IResult> HandleAsync(int paymentMethodId, IPaymentService paymentService) =>
        HandleAsync(paymentMethodId, new ClaimsPrincipal(), paymentService);

    private static Task<IResult> HandleAsync(int paymentMethodId, ClaimsPrincipal user, IPaymentService paymentService)
    {
        return PaymentEndpointHelpers.GuardAsync(async () =>
        {
            var buyerId = PaymentEndpointHelpers.CallerId(user);
            await paymentService.DeleteSavedCardAsync(buyerId, paymentMethodId);
            return Results.Ok(new { paymentMethodId, deleted = true });
        });
    }
}
