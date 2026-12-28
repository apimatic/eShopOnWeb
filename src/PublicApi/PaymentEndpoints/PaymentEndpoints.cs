using System;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MinimalApi.Endpoint;
using PayPalServerSdk;
using PayPalServerSdk.Core.Configuration;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public static class PayPalRegistration
{
    /// <summary>Binds <c>PayPal:</c>, refuses to start when it is incomplete, and registers one long-lived SDK client.</summary>
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        // Convenience: when a PayPal:* key is not configured, fall back to the matching PAYPAL_* environment variable.
        if (configuration is IConfigurationRoot && configuration is IConfigurationBuilder cb)
        {
            var fallback = new System.Collections.Generic.Dictionary<string, string?>();
            void Fb(string key, string env)
            {
                if (string.IsNullOrWhiteSpace(configuration[$"PayPal:{key}"]) && Environment.GetEnvironmentVariable(env) is { Length: > 0 } v)
                    fallback[$"PayPal:{key}"] = v;
            }
            Fb("ClientId", "PAYPAL_CLIENT_ID");
            Fb("ClientSecret", "PAYPAL_CLIENT_SECRET");
            Fb("Environment", "PAYPAL_ENVIRONMENT");
            Fb("Currency", "PAYPAL_CURRENCY");
            if (fallback.Count > 0) cb.AddInMemoryCollection(fallback);
        }

        services.AddOptions<PayPalSettings>().Bind(configuration.GetSection(PayPalSettings.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<PayPalSettings>, PayPalSettingsValidator>();

        services.AddPayPalServerSdkClient(options =>
            {
                // Built once, when the client is first resolved; a rotated secret needs a restart.
                var s = configuration.GetSection(PayPalSettings.SectionName).Get<PayPalSettings>() ?? new PayPalSettings();
                options.Environment = ServerEnvironment.Sandbox;
                options.Oauth2 = new OAuth2ClientCredentials { ClientId = s.ClientId!, ClientSecret = s.ClientSecret! };
                // PayPal:BaseUrl is used verbatim for every call, the OAuth token request included.
                if (!string.IsNullOrWhiteSpace(s.BaseUrl)) options.Server.Default.Sandbox.BaseUrl = s.BaseUrl!;
                options.Timeout = TimeSpan.FromSeconds(20);                       // per attempt
                options.Retry = new RetryOptions { MaxRetries = 1 };              // POSTs resend only on 408/425/429/503; all carry a PayPalRequestId
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton<PayPalGateway>();
        services.AddScoped<PaymentService>();
        return services;
    }
}

internal static class EndpointHelpers
{
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    public const string Jwt = JwtBearerDefaults.AuthenticationScheme;

    public static string Buyer(ClaimsPrincipal user)
    {
        var name = user.Identity?.Name ?? user.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(name)) throw new PaymentException(401, "unauthenticated", "The token carries no shopper identity.");
        return name;
    }

    public static string? Key(HttpRequest r) => r.Headers["Idempotency-Key"].FirstOrDefault();
}

public class CreateOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders",
                [Authorize(AuthenticationSchemes = EndpointHelpers.Jwt)] async (CreateOrderRequestDto body, ClaimsPrincipal user, HttpRequest http, PaymentService svc) =>
                {
                    var order = await svc.CreateOrderAsync(EndpointHelpers.Buyer(user), body, EndpointHelpers.Key(http));
                    return Results.Json(new { orderId = order.OrderId, total = order.Total, currency = order.Currency, state = order.Payment.State, order },
                        statusCode: StatusCodes.Status201Created);
                })
            .WithTags("PaymentEndpoints");
}

public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/my-orders",
                [Authorize(AuthenticationSchemes = EndpointHelpers.Jwt)] async (ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                    Results.Ok(new { orders = await svc.MyOrdersAsync(EndpointHelpers.Buyer(user), ct) }))
            .WithTags("PaymentEndpoints");
}

public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/pay",
                [Authorize(AuthenticationSchemes = EndpointHelpers.Jwt)] async (int orderId, PayRequestDto body, ClaimsPrincipal user, PaymentService svc) =>
                {
                    var order = await svc.PayAsync(EndpointHelpers.Buyer(user), orderId, body);
                    return Results.Ok(new { orderId = order.OrderId, state = order.Payment.State, payment = order.Payment });
                })
            .WithTags("PaymentEndpoints");
}

public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/fulfil",
                [Authorize(Roles = EndpointHelpers.Admins, AuthenticationSchemes = EndpointHelpers.Jwt)] async (int orderId, PaymentService svc) =>
                {
                    var order = await svc.FulfilAsync(orderId);
                    return Results.Ok(new { orderId = order.OrderId, state = order.Payment.State, payment = order.Payment });
                })
            .WithTags("PaymentEndpoints");
}

public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/cancel",
                [Authorize(Roles = EndpointHelpers.Admins, AuthenticationSchemes = EndpointHelpers.Jwt)] async (int orderId, PaymentService svc) =>
                {
                    var order = await svc.CancelAsync(orderId);
                    return Results.Ok(new { orderId = order.OrderId, state = order.Payment.State, payment = order.Payment });
                })
            .WithTags("PaymentEndpoints");
}

public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/refunds",
                [Authorize(AuthenticationSchemes = EndpointHelpers.Jwt)] async (int orderId, RefundRequestDto? body, ClaimsPrincipal user, HttpRequest http, PaymentService svc) =>
                {
                    body ??= new RefundRequestDto(null, null, null);
                    var key = string.IsNullOrWhiteSpace(body.IdempotencyKey) ? EndpointHelpers.Key(http) : body.IdempotencyKey;
                    var r = await svc.RefundAsync(EndpointHelpers.Buyer(user), orderId, body with { IdempotencyKey = key });
                    return Results.Ok(r);
                })
            .WithTags("PaymentEndpoints");
}

public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/reconciliation",
                [Authorize(Roles = EndpointHelpers.Admins, AuthenticationSchemes = EndpointHelpers.Jwt)] async (string? from, string? to, PaymentService svc, CancellationToken ct) =>
                {
                    // ISO-8601 date-times; one without an offset is read as UTC.
                    const DateTimeStyles Styles = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;
                    if (!DateTimeOffset.TryParse(from, CultureInfo.InvariantCulture, Styles, out var f)
                        || !DateTimeOffset.TryParse(to, CultureInfo.InvariantCulture, Styles, out var t))
                        throw new PaymentException(400, "invalid_range", "'from' and 'to' are required ISO-8601 date-times, e.g. 2026-12-01T00:00:00Z.");
                    return Results.Ok(await svc.ReconcileAsync(f, t, ct));
                })
            .WithTags("PaymentEndpoints");
}

public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/payment-methods",
                [Authorize(AuthenticationSchemes = EndpointHelpers.Jwt)] async (SavePaymentMethodRequestDto body, ClaimsPrincipal user, HttpRequest http, PaymentService svc) =>
                {
                    var m = await svc.SaveCardAsync(EndpointHelpers.Buyer(user), body, EndpointHelpers.Key(http));
                    return Results.Json(new { paymentMethodId = m.PaymentMethodId, brand = m.Brand, last4 = m.Last4, expiry = m.Expiry, description = m.Description },
                        statusCode: StatusCodes.Status201Created);
                })
            .WithTags("PaymentEndpoints");
}

public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/payment-methods",
                [Authorize(AuthenticationSchemes = EndpointHelpers.Jwt)] async (ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                    Results.Ok(new { paymentMethods = await svc.ListCardsAsync(EndpointHelpers.Buyer(user), ct) }))
            .WithTags("PaymentEndpoints");
}

public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapDelete("api/payment-methods/{paymentMethodId}",
                [Authorize(AuthenticationSchemes = EndpointHelpers.Jwt)] async (string paymentMethodId, ClaimsPrincipal user, PaymentService svc) =>
                {
                    await svc.DeleteCardAsync(EndpointHelpers.Buyer(user), paymentMethodId);
                    return Results.NoContent();
                })
            .WithTags("PaymentEndpoints");
}
