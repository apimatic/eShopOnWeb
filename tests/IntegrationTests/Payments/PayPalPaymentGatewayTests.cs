using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Payments;
using Microsoft.Extensions.Logging.Abstractions;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;
using PayPalServerSdk.Servers;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Payments;

public class PayPalPaymentGatewayTests
{
    [Fact]
    public async Task DeleteCardToken_TransportFailure_SettlesViaGetPaymentTokenNotFound()
    {
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/v1/oauth2/token", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, """{"access_token":"token","token_type":"Bearer","expires_in":3600}""");
            }

            if (request.Method == HttpMethod.Delete)
            {
                throw new HttpRequestException("connection reset");
            }

            if (path.Contains("/v3/vault/payment-tokens/", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.NotFound, """{"name":"RESOURCE_NOT_FOUND","message":"not found","debug_id":"d1"}""");
            }

            return Json(HttpStatusCode.InternalServerError, """{"name":"INTERNAL_SERVER_ERROR","message":"unexpected","debug_id":"d2"}""");
        });

        var client = NewClient(handler);
        var gateway = new PayPalPaymentGateway(client, NullLogger<PayPalPaymentGateway>.Instance);

        await gateway.DeleteCardTokenAsync("TOKEN1", CancellationToken.None);

        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal(HttpMethod.Delete, handler.Requests[1].Method);
        Assert.Equal(HttpMethod.Get, handler.Requests[2].Method);
    }

    [Fact]
    public async Task DeleteCardToken_TransportFailureAndTokenStillExists_ReportsUnknown()
    {
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/v1/oauth2/token", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, """{"access_token":"token","token_type":"Bearer","expires_in":3600}""");
            }

            if (request.Method == HttpMethod.Delete)
            {
                throw new HttpRequestException("connection reset");
            }

            if (path.Contains("/v3/vault/payment-tokens/", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, """{"id":"TOKEN1"}""");
            }

            return Json(HttpStatusCode.InternalServerError, """{"name":"INTERNAL_SERVER_ERROR","message":"unexpected","debug_id":"d2"}""");
        });

        var client = NewClient(handler);
        var gateway = new PayPalPaymentGateway(client, NullLogger<PayPalPaymentGateway>.Instance);

        var ex = await Assert.ThrowsAsync<ApplicationCore.Exceptions.PaymentProviderException>(
            () => gateway.DeleteCardTokenAsync("TOKEN1", CancellationToken.None));

        Assert.True(ex.OutcomeUnknown);
    }

    private static PayPalServerSdkClient NewClient(HttpMessageHandler handler)
    {
        var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var options = new PayPalServerSdkClientOptions
        {
            Environment = ServerEnvironment.Sandbox,
            Oauth2 = new OAuth2ClientCredentials { ClientId = "test-id", ClientSecret = "test-secret" },
            Retry = RetryOptions.Disabled(),
            Timeout = TimeSpan.FromSeconds(5)
        };
        return new PayPalServerSdkClient(http, options);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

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
