using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using BlazorShared;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.ApplicationCore.Configuration;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.Logging;
using Microsoft.eShopWeb.Infrastructure.Payments;
using Microsoft.eShopWeb.PublicApi;
using Microsoft.eShopWeb.PublicApi.Middleware;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using MinimalApi.Endpoint.Configurations.Extensions;
using MinimalApi.Endpoint.Extensions;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;
using PayPalServerSdk.Servers;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddEndpoints();

// Use to force loading of appsettings.json of test project
builder.Configuration.AddConfigurationFile("appsettings.test.json");
builder.Logging.AddConsole();

Microsoft.eShopWeb.Infrastructure.Dependencies.ConfigureServices(builder.Configuration, builder.Services);

builder.Services.AddIdentity<ApplicationUser, IdentityRole>()
        .AddEntityFrameworkStores<AppIdentityDbContext>()
        .AddDefaultTokenProviders();

builder.Services.AddScoped(typeof(IRepository<>), typeof(EfRepository<>));
builder.Services.AddScoped(typeof(IReadRepository<>), typeof(EfRepository<>));
builder.Services.Configure<CatalogSettings>(builder.Configuration);
var catalogSettings = builder.Configuration.Get<CatalogSettings>() ?? new CatalogSettings();
builder.Services.AddSingleton<IUriComposer>(new UriComposer(catalogSettings));
builder.Services.AddScoped(typeof(IAppLogger<>), typeof(LoggerAdapter<>));
builder.Services.AddScoped<ITokenClaimsService, IdentityTokenClaimService>();

var configSection = builder.Configuration.GetRequiredSection(BaseUrlConfiguration.CONFIG_NAME);
builder.Services.Configure<BaseUrlConfiguration>(configSection);
var baseUrlConfig = configSection.Get<BaseUrlConfiguration>();

builder.Services.AddMemoryCache();
builder.Services.AddHttpContextAccessor();

var payPalSettings = builder.Configuration.GetSection("PayPal").Get<PayPalSettings>() ?? new PayPalSettings();
var webBase = builder.Configuration["baseUrls:webBase"];
if (!string.IsNullOrWhiteSpace(webBase))
{
    payPalSettings.ReturnUrl ??= new Uri(new Uri(webBase), "payment/return").ToString();
    payPalSettings.CancelUrl ??= new Uri(new Uri(webBase), "payment/cancel").ToString();
}
var useOnlyInMemoryDatabase = bool.TryParse(builder.Configuration["UseOnlyInMemoryDatabase"], out var inMemory)
                              && inMemory;
ValidatePayPalSettings(payPalSettings, useOnlyInMemoryDatabase);
builder.Services.AddSingleton(payPalSettings);

builder.Services.AddPayPalServerSdkClient(options =>
{
    if (!string.IsNullOrWhiteSpace(payPalSettings.ClientId))
    {
        options.Oauth2 = new OAuth2ClientCredentials
        {
            ClientId = payPalSettings.ClientId,
            ClientSecret = payPalSettings.ClientSecret
        };
    }

    options.Environment = Enum.TryParse<ServerEnvironment>(payPalSettings.Environment, true, out var environment)
        ? environment
        : ServerEnvironment.Sandbox;

    options.Timeout = TimeSpan.FromSeconds(30);
    options.Logging = new LoggingOptions
    {
        LogRequestBody = false,
        LogRequestHeaders = false,
        LogResponseHeaders = false
    };

    if (!string.IsNullOrWhiteSpace(payPalSettings.BaseUrl))
    {
        options.Server.Default.Sandbox.BaseUrl = payPalSettings.BaseUrl!;
    }
})
.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    PooledConnectionLifetime = TimeSpan.FromMinutes(5)
});

builder.Services.AddScoped<IPaymentGateway, PayPalPaymentGateway>();
builder.Services.AddScoped<IPaymentClaimStore, PaymentClaimStore>();
builder.Services.AddScoped<IPaymentService, PaymentService>();

var key = Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY);
builder.Services.AddAuthentication(config =>
{
    config.DefaultScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(config =>
{
    config.RequireHttpsMetadata = false;
    config.SaveToken = true;
    config.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = new SymmetricSecurityKey(key),
        ValidateIssuer = false,
        ValidateAudience = false
    };
});

const string CORS_POLICY = "CorsPolicy";
builder.Services.AddCors(options =>
{
    options.AddPolicy(name: CORS_POLICY,
        corsPolicyBuilder =>
        {
            corsPolicyBuilder.WithOrigins(baseUrlConfig!.WebBase.Replace("host.docker.internal", "localhost").TrimEnd('/'));
            corsPolicyBuilder.AllowAnyMethod();
            corsPolicyBuilder.AllowAnyHeader();
        });
});

builder.Services.AddControllers();
builder.Services.AddAutoMapper(typeof(MappingProfile).Assembly);
builder.Configuration.AddEnvironmentVariables();

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo { Title = "My API", Version = "v1" });
    c.EnableAnnotations();
    c.SchemaFilter<CustomSchemaFilters>();
    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Description = @"JWT Authorization header using the Bearer scheme. \r\n\r\n 
                      Enter 'Bearer' [space] and then your token in the text input below.
                      \r\n\r\nExample: 'Bearer 12345abcdef'",
        Name = "Authorization",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.ApiKey,
        Scheme = "Bearer"
    });

    c.AddSecurityRequirement(new OpenApiSecurityRequirement()
            {
                    {
                        new OpenApiSecurityScheme
                        {
                            Reference = new OpenApiReference
                            {
                                Type = ReferenceType.SecurityScheme,
                                Id = "Bearer"
                            },
                            Scheme = "oauth2",
                            Name = "Bearer",
                            In = ParameterLocation.Header,

                        },
                        new List<string>()
                    }
            });
});

var app = builder.Build();

app.Logger.LogInformation("PublicApi App created...");

app.Logger.LogInformation("Seeding Database...");

using (var scope = app.Services.CreateScope())
{
    var scopedProvider = scope.ServiceProvider;
    try
    {
        var catalogContext = scopedProvider.GetRequiredService<CatalogContext>();
        await CatalogContextSeed.SeedAsync(catalogContext, app.Logger);

        var userManager = scopedProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var roleManager = scopedProvider.GetRequiredService<RoleManager<IdentityRole>>();
        var identityContext = scopedProvider.GetRequiredService<AppIdentityDbContext>();
        await AppIdentityDbContextSeed.SeedAsync(identityContext, userManager, roleManager);
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "An error occurred seeding the DB.");
    }
}

if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}

app.UseMiddleware<ExceptionMiddleware>();

app.UseHttpsRedirection();

app.UseRouting();

app.UseCors(CORS_POLICY);

app.UseAuthorization();

// Enable middleware to serve generated Swagger as a JSON endpoint.
app.UseSwagger();

// Enable middleware to serve swagger-ui (HTML, JS, CSS, etc.), 
// specifying the Swagger JSON endpoint.
app.UseSwaggerUI(c =>
{
    c.SwaggerEndpoint("/swagger/v1/swagger.json", "My API V1");
});

app.MapControllers();
app.MapEndpoints();

app.Logger.LogInformation("LAUNCHING PublicApi");
app.Run();

static void ValidatePayPalSettings(PayPalSettings settings, bool useOnlyInMemoryDatabase)
{
    var hasCredentials = !string.IsNullOrWhiteSpace(settings.ClientId)
                         || !string.IsNullOrWhiteSpace(settings.ClientSecret);

    if (useOnlyInMemoryDatabase && !hasCredentials)
    {
        // The in-memory provider is the test/development path. Existing API tests boot
        // without PayPal credentials; the payment endpoints fail on use instead.
        return;
    }

    if (string.IsNullOrWhiteSpace(settings.ClientId))
    {
        throw new InvalidOperationException(
            "PayPal:ClientId is not configured. Set PAYPAL_CLIENT_ID (or the PayPal:ClientId user-secret) before starting the app.");
    }

    if (string.IsNullOrWhiteSpace(settings.ClientSecret))
    {
        throw new InvalidOperationException(
            "PayPal:ClientSecret is not configured. Set PAYPAL_CLIENT_SECRET (or the PayPal:ClientSecret user-secret) before starting the app.");
    }

    if (string.IsNullOrWhiteSpace(settings.Environment))
    {
        throw new InvalidOperationException(
            "PayPal:Environment is not configured. Set PAYPAL_ENVIRONMENT (or the PayPal:Environment user-secret) before starting the app.");
    }

    if (!string.Equals(settings.Environment, "sandbox", StringComparison.OrdinalIgnoreCase))
    {
        throw new InvalidOperationException("PayPal:Environment must be 'sandbox' for this build.");
    }

    if (string.IsNullOrWhiteSpace(settings.Currency) || settings.Currency.Length != 3)
    {
        throw new InvalidOperationException(
            "PayPal:Currency is not configured with a 3-letter ISO-4217 code. Set PAYPAL_CURRENCY (or the PayPal:Currency user-secret) before starting the app.");
    }
}

public partial class Program { }
