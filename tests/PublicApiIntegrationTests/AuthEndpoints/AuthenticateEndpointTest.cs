using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.AuthEndpoints;

[TestClass]
public class AuthenticateEndpoint
{
    [TestMethod]
    public async Task IssuedTokenAuthenticatesAndContainsIdentityIdAndRole()
    {
        var client = ProgramTest.NewClient;
        const string userName = "admin@microsoft.com";
        using var scope = ProgramTest.Services.CreateScope();
        var signIn = scope.ServiceProvider.GetRequiredService<SignInManager<ApplicationUser>>();
        signIn.Context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        var endpoint = new Microsoft.eShopWeb.PublicApi.AuthEndpoints.AuthenticateEndpoint(signIn,
            scope.ServiceProvider.GetRequiredService<ITokenClaimsService>());
        var login = await endpoint.HandleAsync(new AuthenticateRequest { Username = userName, Password = AuthorizationConstants.DEFAULT_PASSWORD });
        Assert.IsNotNull(login.Value);
        Assert.IsTrue(login.Value.Result);
        var token = login.Value.Token;
        var principal = new JwtSecurityTokenHandler().ValidateToken(token, new TokenValidationParameters
        {
            ValidateIssuer = false,
            ValidateAudience = false,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(ApiTokenHelper.TestSigningKey))
        }, out _);
        var user = await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().FindByNameAsync(userName);
        Assert.IsNotNull(user);
        Assert.AreEqual(user.Id, principal.FindFirstValue(ClaimTypes.NameIdentifier));
        Assert.AreEqual(userName, principal.Identity!.Name);
        Assert.IsTrue(principal.IsInRole("Administrators"));

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        // An absent ID returns 404 only after the administrator role has been authorized.
        var authorized = await client.DeleteAsync("api/catalog-items/0");
        Assert.AreEqual(HttpStatusCode.NotFound, authorized.StatusCode, authorized.Headers.ToString());
    }

    [TestMethod]
    public async Task OldPublicKeyCannotForgeAnAdminToken()
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetForgedOldKeyAdminToken());
        var response = await client.DeleteAsync("api/catalog-items/0");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public void SigningKeyRequiresAtLeast32Utf8Bytes()
    {
        foreach (var value in new string?[] { null, "", "   ", new string('a', 31), new string('é', 15) })
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Jwt:SigningKey"] = value }).Build();
            var exception = Assert.ThrowsException<InvalidOperationException>(() => IdentityTokenClaimService.GetSigningKey(configuration));
            StringAssert.Contains(exception.Message, "Jwt:SigningKey");
        }

        var valid = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Jwt:SigningKey"] = new string('é', 16) }).Build();
        Assert.AreEqual(32, IdentityTokenClaimService.GetSigningKey(valid).Length);
    }

    [TestMethod]
    [DataRow("demouser@microsoft.com", AuthorizationConstants.DEFAULT_PASSWORD, true)]
    [DataRow("demouser@microsoft.com", "badpassword", false)]
    [DataRow("baduser@microsoft.com", "badpassword", false)]
    public async Task ReturnsExpectedResultGivenCredentials(string testUsername, string testPassword, bool expectedResult)
    {
        var request = new AuthenticateRequest()
        {
            Username = testUsername,
            Password = testPassword
        };
        var jsonContent = new StringContent(JsonSerializer.Serialize(request), Encoding.UTF8, "application/json");
        var response = await ProgramTest.NewClient.PostAsync("api/authenticate", jsonContent);
        response.EnsureSuccessStatusCode();
        var stringResponse = await response.Content.ReadAsStringAsync();
        var model = stringResponse.FromJson<AuthenticateResponse>();

        Assert.AreEqual(expectedResult, model!.Result);
    }
}
