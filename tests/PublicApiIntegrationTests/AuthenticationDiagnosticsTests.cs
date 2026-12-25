using System;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class AuthenticationDiagnosticsTests
{
    [TestMethod]
    public void DemoTokenValidatesAgainstApiSettings()
    {
        using var factory = new WebApplicationFactory<Program>();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        var options = factory.Services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>().Get(JwtBearerDefaults.AuthenticationScheme);
        try { new JwtSecurityTokenHandler().ValidateToken(ApiTokenHelper.GetAdminUserToken(), options.TokenValidationParameters, out _); }
        catch (Exception e) { Assert.Fail(e.ToString()); }
    }

    [TestMethod]
    public async Task DemoTokenAuthenticatesHttpRequests()
    {
        using var factory = new WebApplicationFactory<Program>();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());
        var response = await client.PostAsync("/api/subscriptions", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, string.Join(",", response.Headers.WwwAuthenticate));
    }

    [TestMethod]
    public void ProductionRequiresPrivateJwtKey()
    {
        var environment = new TestEnvironment { EnvironmentName = "Production" };
        var empty = new ConfigurationBuilder().Build();
        Assert.ThrowsException<InvalidOperationException>(() => JwtSigningKey.Resolve(empty, environment));
        var publicKey = new ConfigurationBuilder().AddInMemoryCollection(new[] { new System.Collections.Generic.KeyValuePair<string, string?>("Jwt:Key", AuthorizationConstants.JWT_SECRET_KEY) }).Build();
        Assert.ThrowsException<InvalidOperationException>(() => JwtSigningKey.Resolve(publicKey, environment));
        var privateKey = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var configured = new ConfigurationBuilder().AddInMemoryCollection(new[] { new System.Collections.Generic.KeyValuePair<string, string?>("Jwt:Key", privateKey) }).Build();
        CollectionAssert.AreEqual(System.Text.Encoding.UTF8.GetBytes(privateKey), JwtSigningKey.Resolve(configured, environment));
    }

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Production";
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = ".";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
