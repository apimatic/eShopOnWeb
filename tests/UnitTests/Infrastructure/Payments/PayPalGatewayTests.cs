using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Configuration;
using Microsoft.eShopWeb.Infrastructure.Payments;
using Microsoft.Extensions.Logging.Abstractions;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;
using PayPalServerSdk.Servers;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Payments;

public class PayPalGatewayTests
{
    [Fact]
    public async Task Refund_ConnectionFailure_SettlesByReadingOrderRefund()
    {
        var handler = new StubHandler(
            TokenResponse(),
            _ => throw new HttpRequestException("connection reset"),
            _ => JsonResponse("""
                {
                  "id": "PPO-1",
                  "purchase_units": [
                    {
                      "payments": {
                        "refunds": [
                          {
                            "id": "REF-1",
                            "status": "COMPLETED",
                            "custom_id": "key-1",
                            "amount": { "currency_code": "USD", "value": "5.00" }
                          }
                        ]
                      }
                    }
                  ]
                }
                """));
        var gateway = CreateGateway(handler);

        var result = await gateway.RefundCaptureAsync(
            "PPO-1", "CAP-1", 5.00m, "USD", "eshop-1-x", "key-1", "req-1", CancellationToken.None);

        Assert.Equal("REF-1", result.RefundId);
        Assert.Equal(5.00m, result.Amount);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task Capture_ConnectionFailure_SettlesByReadingOrderCapture()
    {
        var handler = new StubHandler(
            TokenResponse(),
            _ => throw new HttpRequestException("connection reset"),
            _ => JsonResponse("""
                {
                  "id": "PPO-1",
                  "purchase_units": [
                    {
                      "payments": {
                        "captures": [
                          {
                            "id": "CAP-1",
                            "status": "COMPLETED",
                            "amount": { "currency_code": "USD", "value": "17.00" },
                            "seller_receivable_breakdown": {
                              "gross_amount": { "currency_code": "USD", "value": "17.00" },
                              "paypal_fee": { "currency_code": "USD", "value": "0.93" },
                              "net_amount": { "currency_code": "USD", "value": "16.07" }
                            }
                          }
                        ]
                      }
                    }
                  ]
                }
                """));
        var gateway = CreateGateway(handler);

        var result = await gateway.CaptureAuthorizationAsync(
            "PPO-1", "AUTH-1", 17.00m, "USD", "eshop-1-x", "req-2", CancellationToken.None);

        Assert.Equal("CAP-1", result.CaptureId);
        Assert.Equal(17.00m, result.CapturedAmount);
        Assert.Equal(0.93m, result.PayPalFee);
        Assert.Equal(16.07m, result.NetAmount);
        Assert.Equal(3, handler.Requests.Count);
    }

    private static PayPalGateway CreateGateway(StubHandler handler)
    {
        var options = new PayPalServerSdkClientOptions
        {
            Environment = ServerEnvironment.Sandbox,
            Oauth2 = new OAuth2ClientCredentials { ClientId = "id", ClientSecret = "secret" },
            Retry = RetryOptions.Disabled(),
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance },
            Timeout = TimeSpan.FromSeconds(5)
        };
        options.Server.Default.Sandbox.BaseUrl = "https://api.test";
        var client = new PayPalServerSdkClient(
            new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan },
            options);
        return new PayPalGateway(
            client,
            new PayPalOptions { Currency = "USD" },
            NullLogger<PayPalGateway>.Instance);
    }

    private static Func<HttpRequestMessage, HttpResponseMessage> TokenResponse()
        => _ => JsonResponse("""{ "access_token": "token", "token_type": "Bearer", "expires_in": 3600 }""");

    private static HttpResponseMessage JsonResponse(string json)
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _responders;

        public StubHandler(params Func<HttpRequestMessage, HttpResponseMessage>[] responders)
        {
            _responders = new Queue<Func<HttpRequestMessage, HttpResponseMessage>>(responders);
        }

        public List<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var responder = _responders.Count > 0
                ? _responders.Dequeue()
                : _ => new HttpResponseMessage(HttpStatusCode.NotFound);
            var response = responder(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}
