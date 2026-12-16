using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.PublicApi.Payments;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;
using PayPalServerSdk.Servers;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.PublicApi.Payments;

public class PayPalGatewayConnectionFailureTests
{
    private sealed class TokenThenThrowHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/v1/oauth2/token", StringComparison.Ordinal))
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"access_token\":\"test-token\",\"token_type\":\"Bearer\",\"expires_in\":3600}",
                        Encoding.UTF8,
                        "application/json")
                };
                response.RequestMessage = request;
                return Task.FromResult(response);
            }

            throw new HttpRequestException("connection reset");
        }
    }

    private static PayPalGateway CreateGateway()
    {
        var options = new PayPalServerSdkClientOptions
        {
            Oauth2 = new OAuth2ClientCredentials { ClientId = "test-client", ClientSecret = "test-secret" },
            Environment = ServerEnvironment.Sandbox,
            Retry = RetryOptions.Disabled(),
            Timeout = TimeSpan.FromSeconds(5)
        };
        var httpClient = new HttpClient(new TokenThenThrowHandler())
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        var client = new PayPalServerSdkClient(httpClient, options);
        return new PayPalGateway(
            client,
            Options.Create(new PayPalSettings { Currency = "USD" }),
            NullLogger<PayPalGateway>.Instance);
    }

    [Fact]
    public async Task AllWritesSurfaceUnknownOutcomeOnConnectionFailure()
    {
        var gateway = CreateGateway();
        var card = new PayPalCardSource(null, "4111111111111111", "2029-12", "123", "Test Shopper", null);

        await AssertUnknown(() => gateway.CreateOrderAsync(1, 10m, "req-create", "inv-1", card, CancellationToken.None));
        await AssertUnknown(() => gateway.AuthorizeOrderAsync("ORDER1", card, "req-auth", CancellationToken.None));
        await AssertUnknown(() => gateway.ReauthorizeAsync("AUTH1", 10m, "req-reauth", CancellationToken.None));
        await AssertUnknown(() => gateway.CaptureAuthorizationAsync("AUTH1", 10m, 1, "req-cap", CancellationToken.None));
        await AssertUnknown(() => gateway.VoidAuthorizationAsync("AUTH1", "req-void", CancellationToken.None));
        await AssertUnknown(() => gateway.RefundCaptureAsync("CAP1", 5m, "key-1", "req-refund", null, CancellationToken.None));
        await AssertUnknown(() => gateway.CreateVaultTokenAsync(card, "req-vault", CancellationToken.None));
        await AssertUnknown(async () =>
        {
            await gateway.DeleteVaultTokenAsync("TOKEN1", CancellationToken.None);
        });
    }

    private static async Task AssertUnknown(Func<Task> action)
    {
        var ex = await Assert.ThrowsAsync<PaymentException>(action);
        Assert.True(ex.IsUnknownOutcome);
        Assert.Equal(503, ex.StatusCode);
    }
}
