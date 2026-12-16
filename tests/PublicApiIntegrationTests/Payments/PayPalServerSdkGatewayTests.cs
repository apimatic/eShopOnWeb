using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;
using PayPalServerSdk.Servers;

namespace PublicApiIntegrationTests.Payments;

[TestClass]
public class PayPalServerSdkGatewayTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        public List<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var response = _responder(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json)
    {
        return new HttpResponseMessage(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private static HttpResponseMessage Token()
    {
        return Json(HttpStatusCode.OK, """{"access_token":"test-token","token_type":"Bearer","expires_in":3600}""");
    }

    private static (PayPalServerSdkGateway Gateway, StubHandler Handler) CreateGateway(
        Func<HttpRequestMessage, HttpResponseMessage> responder,
        string? baseUrl = null)
    {
        var handler = new StubHandler(responder);
        var options = new PayPalServerSdkClientOptions
        {
            Oauth2 = new OAuth2ClientCredentials { ClientId = "test-client", ClientSecret = "test-secret" },
            Environment = ServerEnvironment.Sandbox,
            Timeout = TimeSpan.FromSeconds(5),
            Retry = RetryOptions.Disabled(),
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        };
        if (!string.IsNullOrWhiteSpace(baseUrl))
        {
            options.Server.Default.Sandbox.BaseUrl = baseUrl;
        }

        var client = new PayPalServerSdkClient(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }, options);
        return (new PayPalServerSdkGateway(client, NullLogger<PayPalServerSdkGateway>.Instance), handler);
    }

    private static string OrderJson(string? authorizationId = null, string? captureId = null, string? refundId = null, string? refundCustomId = null)
    {
        var payments = new
        {
            authorizations = authorizationId is null
                ? null
                : new[]
                {
                    new
                    {
                        id = authorizationId,
                        status = "CREATED",
                        amount = new { currency_code = "USD", value = "12.00" },
                        expiration_time = "2030-01-01T00:00:00Z"
                    }
                },
            captures = captureId is null
                ? null
                : new[]
                {
                    new
                    {
                        id = captureId,
                        status = "COMPLETED",
                        amount = new { currency_code = "USD", value = "12.00" },
                        custom_id = "cid",
                        invoice_id = "inv",
                        seller_receivable_breakdown = new
                        {
                            gross_amount = new { currency_code = "USD", value = "12.00" },
                            paypal_fee = new { currency_code = "USD", value = "0.80" },
                            net_amount = new { currency_code = "USD", value = "11.20" }
                        }
                    }
                },
            refunds = refundId is null
                ? null
                : new[]
                {
                    new
                    {
                        id = refundId,
                        status = "COMPLETED",
                        amount = new { currency_code = "USD", value = "2.00" },
                        custom_id = refundCustomId,
                        invoice_id = "inv"
                    }
                }
        };

        return JsonSerializer.Serialize(new
        {
            id = "POID",
            status = "COMPLETED",
            purchase_units = new[]
            {
                new
                {
                    amount = new { currency_code = "USD", value = "12.00" },
                    custom_id = "eshop-order-1",
                    invoice_id = "eshop-invoice-1",
                    payments
                }
            }
        });
    }

    [TestMethod]
    public async Task AuthorizeOrderSettlesUnknownOutcomeByReadingOrder()
    {
        var (gateway, handler) = CreateGateway(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/v1/oauth2/token")
            {
                return Token();
            }

            if (request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath.EndsWith("/authorize", StringComparison.Ordinal))
            {
                throw new HttpRequestException("connection reset");
            }

            if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath == "/v2/checkout/orders/POID")
            {
                return Json(HttpStatusCode.OK, OrderJson(authorizationId: "AUTH1"));
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var result = await gateway.AuthorizeOrderAsync(
            "POID",
            new PayPalCardDetails("Test User", "4111111111111111", "2030-12", "123", null),
            null,
            12m,
            "USD",
            "req-auth",
            default);

        Assert.AreEqual("AUTH1", result.AuthorizationId);
        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/authorize", StringComparison.Ordinal)));
        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath == "/v2/checkout/orders/POID"));
    }

    [TestMethod]
    public async Task CaptureSettlesUnknownOutcomeByReadingOrder()
    {
        var (gateway, handler) = CreateGateway(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/v1/oauth2/token")
            {
                return Token();
            }

            if (request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath == "/v2/payments/authorizations/AUTH1/capture")
            {
                throw new HttpRequestException("connection reset");
            }

            if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath == "/v2/checkout/orders/POID")
            {
                return Json(HttpStatusCode.OK, OrderJson(captureId: "CAP1"));
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var result = await gateway.CaptureAuthorizationAsync("POID", "AUTH1", 12m, "USD", "inv", "req-cap", default);

        Assert.AreEqual("CAP1", result.CaptureId);
        Assert.AreEqual("COMPLETED", result.Status);
        Assert.AreEqual(0.80m, result.PayPalFee);
        Assert.AreEqual(11.20m, result.NetAmount);
        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/capture", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task RefundSettlesUnknownOutcomeByReadingOrder()
    {
        var (gateway, handler) = CreateGateway(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/v1/oauth2/token")
            {
                return Token();
            }

            if (request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath == "/v2/payments/captures/CAP1/refund")
            {
                throw new HttpRequestException("connection reset");
            }

            if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath == "/v2/checkout/orders/POID")
            {
                return Json(HttpStatusCode.OK, OrderJson(refundId: "REF1", refundCustomId: "cid"));
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var result = await gateway.RefundCaptureAsync("POID", "CAP1", 2m, "USD", "cid", "req-ref", default);

        Assert.AreEqual("REF1", result.RefundId);
        Assert.AreEqual("COMPLETED", result.Status);
        Assert.AreEqual(2m, result.Amount);
        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/refund", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task VoidSettlesUnknownOutcomeByReadingAuthorization()
    {
        var (gateway, handler) = CreateGateway(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/v1/oauth2/token")
            {
                return Token();
            }

            if (request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath == "/v2/payments/authorizations/AUTH1/void")
            {
                throw new HttpRequestException("connection reset");
            }

            if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath == "/v2/payments/authorizations/AUTH1")
            {
                return Json(HttpStatusCode.OK, """{"id":"AUTH1","status":"VOIDED","amount":{"currency_code":"USD","value":"12.00"},"expiration_time":"2030-01-01T00:00:00Z"}""");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var result = await gateway.VoidAuthorizationAsync("AUTH1", "req-void", default);

        Assert.AreEqual("VOIDED", result.Status);
        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/void", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task BaseUrlOverrideAppliesToTokenAndApiCalls()
    {
        var (gateway, handler) = CreateGateway(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/v1/oauth2/token")
            {
                return Token();
            }

            if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath == "/v2/checkout/orders/POID")
            {
                return Json(HttpStatusCode.OK, OrderJson(authorizationId: "AUTH1"));
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }, "https://custom-paypal.example.test");

        await gateway.GetOrderAsync("POID", default);

        Assert.IsTrue(handler.Requests.Count >= 2);
        Assert.IsTrue(handler.Requests.All(r => r.RequestUri!.Host == "custom-paypal.example.test"), "Every PayPal call including token fetch must use PayPal:BaseUrl.");
        Assert.IsTrue(handler.Requests.Any(r => r.RequestUri!.AbsolutePath == "/v1/oauth2/token"));
    }

    [TestMethod]
    public async Task CreateOrderReissuesWithSamePayPalRequestIdAfterConnectionFailure()
    {
        var createAttempts = 0;
        var (gateway, handler) = CreateGateway(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/v1/oauth2/token")
            {
                return Token();
            }

            if (request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath == "/v2/checkout/orders")
            {
                createAttempts++;
                if (createAttempts == 1)
                {
                    throw new HttpRequestException("connection reset");
                }

                return Json(HttpStatusCode.OK, """{"id":"POID","status":"CREATED"}""");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var result = await gateway.CreateOrderAsync(12m, "USD", "desc", "eshop-order-1-ref", "eshop-invoice-1-ref", "req-create", default);

        Assert.AreEqual("POID", result.PayPalOrderId);
        var createRequests = handler.Requests.Where(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/v2/checkout/orders").ToList();
        Assert.AreEqual(2, createRequests.Count);
        Assert.AreEqual("req-create", createRequests[0].Headers.GetValues("PayPal-Request-Id").First());
        Assert.AreEqual("req-create", createRequests[1].Headers.GetValues("PayPal-Request-Id").First());
    }

    [TestMethod]
    public async Task ReauthorizeSettlesUnknownOutcomeByReadingAuthorization()
    {
        var (gateway, handler) = CreateGateway(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/v1/oauth2/token")
            {
                return Token();
            }

            if (request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath == "/v2/payments/authorizations/AUTH1/reauthorize")
            {
                throw new HttpRequestException("connection reset");
            }

            if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath == "/v2/payments/authorizations/AUTH1")
            {
                return Json(HttpStatusCode.OK, """{"id":"AUTH1","status":"CREATED","amount":{"currency_code":"USD","value":"12.00"},"expiration_time":"2030-01-01T00:00:00Z"}""");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var result = await gateway.ReauthorizeAsync("AUTH1", 12m, "USD", "req-reauth", default);

        Assert.AreEqual("AUTH1", result.AuthorizationId);
        Assert.AreEqual("CREATED", result.Status);
        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath == "/v2/payments/authorizations/AUTH1"));
    }

    [TestMethod]
    public async Task CreatePaymentTokenReissuesWithSamePayPalRequestIdAfterConnectionFailure()
    {
        var tokenAttempts = 0;
        var (gateway, handler) = CreateGateway(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/v1/oauth2/token")
            {
                return Token();
            }

            if (request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath == "/v3/vault/payment-tokens")
            {
                tokenAttempts++;
                if (tokenAttempts == 1)
                {
                    throw new HttpRequestException("connection reset");
                }

                return Json(HttpStatusCode.OK, """{"id":"TOK1"}""");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var result = await gateway.CreatePaymentTokenAsync(
            new PayPalCardDetails("Test User", "4111111111111111", "2030-12", "123", null),
            "customer-1",
            "req-token",
            default);

        Assert.AreEqual("TOK1", result.TokenId);
        Assert.AreEqual("1111", result.Last4);
        var tokenRequests = handler.Requests.Where(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/v3/vault/payment-tokens").ToList();
        Assert.AreEqual(2, tokenRequests.Count);
        Assert.AreEqual("req-token", tokenRequests[0].Headers.GetValues("PayPal-Request-Id").First());
        Assert.AreEqual("req-token", tokenRequests[1].Headers.GetValues("PayPal-Request-Id").First());
    }

    [TestMethod]
    public async Task DeletePaymentTokenReissuesAfterConnectionFailure()
    {
        var deleteAttempts = 0;
        var (gateway, handler) = CreateGateway(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/v1/oauth2/token")
            {
                return Token();
            }

            if (request.Method == HttpMethod.Delete && request.RequestUri.AbsolutePath == "/v3/vault/payment-tokens/TOK1")
            {
                deleteAttempts++;
                if (deleteAttempts == 1)
                {
                    throw new HttpRequestException("connection reset");
                }

                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        await gateway.DeletePaymentTokenAsync("TOK1", default);

        Assert.AreEqual(2, handler.Requests.Count(r => r.Method == HttpMethod.Delete && r.RequestUri!.AbsolutePath == "/v3/vault/payment-tokens/TOK1"));
    }
}
