using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Models;
using PayPalServerSdk.Servers;

namespace PublicApiIntegrationTests.Payments;

[TestClass]
public class PayPalServiceTests
{
    [TestMethod]
    public async Task CreateOrder_WhenConnectionFails_ReportsUnknownOutcomeAndDoesNotResendWrite()
    {
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/v1/oauth2/token", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, """{"access_token":"token","token_type":"Bearer","expires_in":3600}""");
            }
            throw new HttpRequestException("connection reset");
        });
        var service = CreateService(handler);

        var ex = await Assert.ThrowsExceptionAsync<PayPalException>(() =>
            service.CreateOrderAsync(7, 10m, "USD", "ESHOP-7-test", new PaymentSource { Card = new CardRequest() }, CancellationToken.None));

        Assert.IsTrue(ex.OutcomeUnknown);
        Assert.AreEqual(502, ex.StatusCode);
        Assert.AreEqual(1, handler.Requests.Count(r => !r.RequestUri!.AbsolutePath.EndsWith("/v1/oauth2/token", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task CaptureAuthorizedPayment_WhenConnectionFails_ReportsUnknownOutcome()
    {
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/v1/oauth2/token", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, """{"access_token":"token","token_type":"Bearer","expires_in":3600}""");
            }
            throw new HttpRequestException("connection reset");
        });
        var service = CreateService(handler);

        var ex = await Assert.ThrowsExceptionAsync<PayPalException>(() =>
            service.CaptureAuthorizedPaymentAsync(7, "AUTH-1", 10m, "USD", "ESHOP-7-test", CancellationToken.None));

        Assert.IsTrue(ex.OutcomeUnknown);
        Assert.AreEqual(502, ex.StatusCode);
        Assert.AreEqual(1, handler.Requests.Count(r => r.RequestUri!.AbsolutePath.Contains("/capture", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task AuthorizeOrder_WhenConnectionFails_ReportsUnknownOutcome()
    {
        var handler = FailingWriteHandler();
        var service = CreateService(handler);

        var ex = await Assert.ThrowsExceptionAsync<PayPalException>(() =>
            service.AuthorizeOrderAsync(7, "ORDER-1", "ESHOP-7-test", null, CancellationToken.None));

        Assert.IsTrue(ex.OutcomeUnknown);
        Assert.AreEqual(1, handler.Requests.Count(r => !r.RequestUri!.AbsolutePath.EndsWith("/v1/oauth2/token", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task ReauthorizePayment_WhenConnectionFails_ReportsUnknownOutcome()
    {
        var handler = FailingWriteHandler();
        var service = CreateService(handler);

        var ex = await Assert.ThrowsExceptionAsync<PayPalException>(() =>
            service.ReauthorizePaymentAsync(7, "AUTH-1", 10m, "USD", "ESHOP-7-test", CancellationToken.None));

        Assert.IsTrue(ex.OutcomeUnknown);
        Assert.AreEqual(1, handler.Requests.Count(r => r.RequestUri!.AbsolutePath.Contains("/reauthorize", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task VoidPayment_WhenConnectionFails_ReportsUnknownOutcome()
    {
        var handler = FailingWriteHandler();
        var service = CreateService(handler);

        var ex = await Assert.ThrowsExceptionAsync<PayPalException>(() =>
            service.VoidPaymentAsync(7, "AUTH-1", "ESHOP-7-test", CancellationToken.None));

        Assert.IsTrue(ex.OutcomeUnknown);
        Assert.AreEqual(1, handler.Requests.Count(r => r.RequestUri!.AbsolutePath.Contains("/void", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task RefundCapturedPayment_WhenConnectionFails_ReportsUnknownOutcome()
    {
        var handler = FailingWriteHandler();
        var service = CreateService(handler);

        var ex = await Assert.ThrowsExceptionAsync<PayPalException>(() =>
            service.RefundCapturedPaymentAsync("CAP-1", 5m, "USD", "ESHOPR-ref-key", "eshop-refund-ref-key", "ESHOP-7-test", CancellationToken.None));

        Assert.IsTrue(ex.OutcomeUnknown);
        Assert.AreEqual(1, handler.Requests.Count(r => r.RequestUri!.AbsolutePath.Contains("/refund", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task CreatePaymentToken_WhenConnectionFails_ReportsUnknownOutcome()
    {
        var handler = FailingWriteHandler();
        var service = CreateService(handler);

        var ex = await Assert.ThrowsExceptionAsync<PayPalException>(() =>
            service.CreatePaymentTokenAsync("customer-1", new PaymentTokenRequestCard { Number = "4111111111111111", Expiry = "2030-12", SecurityCode = "123" }, "eshop-save-test", CancellationToken.None));

        Assert.IsTrue(ex.OutcomeUnknown);
        Assert.AreEqual(1, handler.Requests.Count(r => r.RequestUri!.AbsolutePath.Contains("/v3/vault/payment-tokens", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task DeletePaymentToken_WhenConnectionFails_ReportsUnknownOutcome()
    {
        var handler = FailingWriteHandler();
        var service = CreateService(handler);

        var ex = await Assert.ThrowsExceptionAsync<PayPalException>(() =>
            service.DeletePaymentTokenAsync("VAULT-1", CancellationToken.None));

        Assert.IsTrue(ex.OutcomeUnknown);
        Assert.AreEqual(1, handler.Requests.Count(r => r.RequestUri!.AbsolutePath.Contains("/v3/vault/payment-tokens", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task CreateOrder_WhenProviderReturnsError_CarriesProviderIdentityAndNeverEchoesCardValue()
    {
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/v1/oauth2/token", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, """{"access_token":"token","token_type":"Bearer","expires_in":3600}""");
            }
            return Json((HttpStatusCode)422, """
                {
                  "name": "UNPROCESSABLE_ENTITY",
                  "message": "The requested action could not be performed.",
                  "debug_id": "debug-123",
                  "details": [
                    { "issue": "INVALID_CARD", "description": "Card is invalid", "field": "payment_source.card.number", "value": "4111111111111111" }
                  ]
                }
                """);
        });
        var service = CreateService(handler);

        var ex = await Assert.ThrowsExceptionAsync<PayPalException>(() =>
            service.CreateOrderAsync(7, 10m, "USD", "ESHOP-7-test", new PaymentSource { Card = new CardRequest() }, CancellationToken.None));

        Assert.AreEqual(422, ex.StatusCode);
        Assert.AreEqual("UNPROCESSABLE_ENTITY", ex.ProviderName);
        Assert.AreEqual("debug-123", ex.ProviderDebugId);
        Assert.IsTrue(ex.Message.Contains("INVALID_CARD"));
        Assert.IsFalse(ex.Message.Contains("4111111111111111"));
    }

    [TestMethod]
    public async Task BaseUrlOverride_AppliesToTokenRequestAndApiRequest()
    {
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/v1/oauth2/token", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, """{"access_token":"token","token_type":"Bearer","expires_in":3600}""");
            }
            return Json((HttpStatusCode)422, """{"name":"UNPROCESSABLE_ENTITY","message":"stop","debug_id":"d"}""");
        });
        var options = new PayPalServerSdkClientOptions
        {
            Oauth2 = new OAuth2ClientCredentials { ClientId = "id", ClientSecret = "secret" },
            Environment = ServerEnvironment.Sandbox,
            Timeout = TimeSpan.FromSeconds(5),
            Server = new ServerOptions()
        };
        options.Server.Default.Sandbox.BaseUrl = "http://override.example.test:9999";
        var client = new PayPalServerSdkClient(new HttpClient(handler), options);
        var service = new PayPalService(client, Microsoft.Extensions.Options.Options.Create(new PayPalSettings { Currency = "USD" }), NullLogger<PayPalService>.Instance);

        await Assert.ThrowsExceptionAsync<PayPalException>(() =>
            service.CreateOrderAsync(7, 10m, "USD", "ESHOP-7-test", new PaymentSource { Card = new CardRequest() }, CancellationToken.None));

        Assert.IsTrue(handler.Requests.Count >= 2);
        Assert.IsTrue(handler.Requests.All(r => r.RequestUri!.Host == "override.example.test" && r.RequestUri.Port == 9999));
        Assert.IsTrue(handler.Requests.Any(r => r.RequestUri!.AbsolutePath.EndsWith("/v1/oauth2/token", StringComparison.Ordinal)));
    }

    private static StubHandler FailingWriteHandler()
    {
        return new StubHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/v1/oauth2/token", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, """{"access_token":"token","token_type":"Bearer","expires_in":3600}""");
            }
            throw new HttpRequestException("connection reset");
        });
    }

    private static PayPalService CreateService(StubHandler handler)
    {
        var options = new PayPalServerSdkClientOptions
        {
            Oauth2 = new OAuth2ClientCredentials { ClientId = "id", ClientSecret = "secret" },
            Environment = ServerEnvironment.Sandbox,
            Timeout = TimeSpan.FromSeconds(5),
            Retry = PayPalServerSdk.Core.Configuration.RetryOptions.Disabled()
        };
        var client = new PayPalServerSdkClient(new HttpClient(handler), options);
        return new PayPalService(client, Microsoft.Extensions.Options.Options.Create(new PayPalSettings { Currency = "USD" }), NullLogger<PayPalService>.Instance);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json)
    {
        return new HttpResponseMessage(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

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
}
