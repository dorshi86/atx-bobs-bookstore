using System;
using System.IO;
using System.Reflection;
using System.Security.Claims;
using System.Threading.Tasks;
using Amazon.Rekognition;
using Amazon.S3;
using Amazon.SimpleSystemsManagement;
using Amazon.SimpleSystemsManagement.Model;
using Autofac;
using Autofac.Extensions.DependencyInjection;
using Bookstore.Common;
using Bookstore.Data;
using Bookstore.Data.FileServices;
using Bookstore.Data.ImageResizeService;
using Bookstore.Data.ImageValidationServices;
using Bookstore.Data.Repositories;
using Bookstore.Domain;
using Bookstore.Domain.Addresses;
using Bookstore.Domain.Books;
using Bookstore.Domain.Carts;
using Bookstore.Domain.Customers;
using Bookstore.Domain.Orders;
using Bookstore.Domain.ReferenceData;
using Bookstore.Web.Helpers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using NLog;
using NLog.AWS.Logger;
using NLog.Config;
using NLog.Extensions.Logging;
using NLog.Targets;
using LogLevel = NLog.LogLevel;

var builder = WebApplication.CreateBuilder(args);

// ---------------------------------------------------------------------------
// 1. CONFIGURATION – initialise BookstoreConfiguration from IConfiguration
//    so that all existing GetSetting() / GetConnectionString() calls work.
// ---------------------------------------------------------------------------
var configuration = builder.Configuration;

// Seed BookstoreConfiguration from appsettings.json / environment variables
foreach (var kvp in configuration.AsEnumerable())
{
    if (!string.IsNullOrEmpty(kvp.Key) && kvp.Value != null)
    {
        BookstoreConfiguration.AddSetting(kvp.Key, kvp.Value);
    }
}

// Seed connection strings
var dbConnString = configuration.GetConnectionString("BookstoreDatabaseConnection");
if (!string.IsNullOrEmpty(dbConnString))
{
    BookstoreConfiguration.AddConnectionString("BookstoreDatabaseConnection", dbConnString);
}

// AWS SSM Parameter Store – pull runtime secrets when running with AWS services
var rootPath = "/" + Constants.AppName;
const string databasePath       = "/Database";
const string authenticationPath = "/Authentication";
const string fileServicePath    = "/Files";

if (BookstoreConfiguration.GetSetting("Services/Database") == "aws")
{
    using var ssmDb = new AmazonSimpleSystemsManagementClient();
    var req = new GetParameterRequest
    {
        Name = $"{rootPath}{databasePath}/ConnectionStrings/BookstoreDatabaseConnection"
    };
    var resp = ssmDb.GetParameterAsync(req).GetAwaiter().GetResult();
    var paramKey = resp.Parameter.Name.Replace($"{rootPath}{databasePath}/", string.Empty);
    BookstoreConfiguration.AddSetting(paramKey, resp.Parameter.Value);
    BookstoreConfiguration.AddConnectionString("BookstoreDatabaseConnection", resp.Parameter.Value);
}

if (BookstoreConfiguration.GetSetting("Services/Authentication") == "aws")
{
    using var ssmAuth = new AmazonSimpleSystemsManagementClient();
    var req = new GetParametersByPathRequest { Path = $"{rootPath}{authenticationPath}/", Recursive = true };
    var resp = ssmAuth.GetParametersByPathAsync(req).GetAwaiter().GetResult();
    foreach (var parameter in resp.Parameters)
    {
        BookstoreConfiguration.AddSetting(parameter.Name.Replace($"{rootPath}/", string.Empty), parameter.Value);
        configuration[parameter.Name.Replace($"{rootPath}/", string.Empty)] = parameter.Value;
    }
}

if (BookstoreConfiguration.GetSetting("Services/FileService") == "aws")
{
    using var ssmFiles = new AmazonSimpleSystemsManagementClient();
    var req = new GetParametersByPathRequest { Path = $"{rootPath}{fileServicePath}/", Recursive = true };
    var resp = ssmFiles.GetParametersByPathAsync(req).GetAwaiter().GetResult();
    foreach (var parameter in resp.Parameters)
    {
        BookstoreConfiguration.AddSetting(parameter.Name.Replace($"{rootPath}/", string.Empty), parameter.Value);
        configuration[parameter.Name.Replace($"{rootPath}/", string.Empty)] = parameter.Value;
    }
}

// ---------------------------------------------------------------------------
// 2. LOGGING – NLog (replaces LoggingSetup.ConfigureLogging)
// ---------------------------------------------------------------------------
var nlogConfig = new LoggingConfiguration();

NLog.Targets.Target loggingTarget;
if (BookstoreConfiguration.GetSetting("Services/LoggingService") == "aws")
{
    loggingTarget = new AWSTarget { LogGroup = Constants.AppName };
}
else
{
    loggingTarget = new DebuggerTarget();
}

nlogConfig.AddTarget("bookstore", loggingTarget);
nlogConfig.LoggingRules.Add(new LoggingRule("*", LogLevel.Info, loggingTarget));
LogManager.Configuration = nlogConfig;

builder.Logging
    .ClearProviders()
    .AddNLog(nlogConfig);

// ---------------------------------------------------------------------------
// 3. USE AUTOFAC as the DI container
// ---------------------------------------------------------------------------
builder.Host.UseServiceProviderFactory(new AutofacServiceProviderFactory());

// ---------------------------------------------------------------------------
// 4. MVC SERVICES – AddControllersWithViews with global filters
//    (replaces AreaRegistration.RegisterAllAreas + FilterConfig.RegisterGlobalFilters)
// ---------------------------------------------------------------------------
builder.Services
    .AddControllersWithViews(options =>
    {
        // Equivalent to FilterConfig: AuthorizeAttribute (HandleErrorAttribute is handled via middleware in ASP.NET Core)
        options.Filters.Add(new AuthorizeFilter(new AuthorizationPolicyBuilder()
            .RequireAuthenticatedUser()
            .Build()));
    })
    .AddRazorRuntimeCompilation();

// ---------------------------------------------------------------------------
// 5. AUTHENTICATION
//    – AWS Cognito: Cookie + OpenIdConnect
//    – Local dev:   LocalAuthenticationMiddleware (registered in Autofac)
// ---------------------------------------------------------------------------
var authService = BookstoreConfiguration.GetSetting("Services/Authentication");

if (authService == "aws")
{
    builder.Services
        .AddAuthentication(options =>
        {
            options.DefaultScheme          = CookieAuthenticationDefaults.AuthenticationScheme;
            options.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
        })
        .AddCookie(CookieAuthenticationDefaults.AuthenticationScheme)
        .AddOpenIdConnect(OpenIdConnectDefaults.AuthenticationScheme, options =>
        {
            options.ClientId         = BookstoreConfiguration.GetSetting("Authentication/Cognito/LocalClientId");
            options.MetadataAddress  = BookstoreConfiguration.GetSetting("Authentication/Cognito/MetadataAddress");
            options.ResponseType     = OpenIdConnectResponseType.Code;
            options.UsePkce          = true;
            options.Scope.Clear();
            options.Scope.Add("openid");
            options.Scope.Add("profile");
            options.SaveTokens        = true;
            options.UseTokenLifetime  = false;
            options.TokenValidationParameters = new TokenValidationParameters
            {
                NameClaimType = "cognito:username",
                RoleClaimType = "cognito:groups"
            };
            options.Events = new OpenIdConnectEvents
            {
                OnRedirectToIdentityProvider = context =>
                {
                    // Preserve the original redirect URI
                    var returnUrl = context.Request.Path + context.Request.QueryString;
                    context.ProtocolMessage.RedirectUri =
                        $"{context.Request.Scheme}://{context.Request.Host}{returnUrl}";
                    return Task.CompletedTask;
                },
                OnAuthorizationCodeReceived = context =>
                {
                    var returnUrl = context.Request.Path + context.Request.QueryString;
                    context.TokenEndpointRequest.RedirectUri =
                        $"{context.Request.Scheme}://{context.Request.Host}{returnUrl}";
                    return Task.CompletedTask;
                },
                OnTokenValidated = async context =>
                {
                    var customerService = context.HttpContext.RequestServices
                        .GetRequiredService<ICustomerService>();

                    var identity = (ClaimsIdentity?)context.Principal?.Identity;
                    if (identity == null) return;

                    var dto = new CreateOrUpdateCustomerDto(
                        identity.FindFirst(c => c.Type.Contains("nameidentifier"))?.Value
                            ?? identity.FindFirst("sub")?.Value
                            ?? string.Empty,
                        identity.Name ?? string.Empty,
                        identity.FindFirst(c => c.Type.Contains("givenname") || c.Type == "given_name")?.Value ?? string.Empty,
                        identity.FindFirst(c => c.Type.Contains("surname") || c.Type == "family_name")?.Value ?? string.Empty);

                    await customerService.CreateOrUpdateCustomerAsync(dto);
                }
            };
        });
}
else
{
    // Local authentication: cookie-only; LocalAuthenticationMiddleware handles identity.
    builder.Services
        .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
        .AddCookie(CookieAuthenticationDefaults.AuthenticationScheme, options =>
        {
            options.LoginPath  = "/Authentication/Login";
            options.ExpireTimeSpan = TimeSpan.FromDays(1);
        });
}

builder.Services.AddAuthorization();

// IHttpContextAccessor – needed by LocalAuthenticationMiddleware
builder.Services.AddHttpContextAccessor();

// ---------------------------------------------------------------------------
// 6. AUTOFAC CONTAINER REGISTRATION
//    (replaces DependencyInjectionSetup.ConfigureDependencyInjection)
// ---------------------------------------------------------------------------
builder.Host.ConfigureContainer<ContainerBuilder>(containerBuilder =>
{
    // Domain services
    containerBuilder.RegisterType<BookService>().As<IBookService>().InstancePerLifetimeScope();
    containerBuilder.RegisterType<OrderService>().As<IOrderService>().InstancePerLifetimeScope();
    containerBuilder.RegisterType<ReferenceDataService>().As<IReferenceDataService>().InstancePerLifetimeScope();
    containerBuilder.RegisterType<CustomerService>().As<ICustomerService>().InstancePerLifetimeScope();
    containerBuilder.RegisterType<AddressService>().As<IAddressService>().InstancePerLifetimeScope();
    containerBuilder.RegisterType<ShoppingCartService>().As<IShoppingCartService>().InstancePerLifetimeScope();
    containerBuilder.RegisterType<ImageResizeService>().As<IImageResizeService>().InstancePerLifetimeScope();

    // DbContext – InstancePerRequest maps to InstancePerLifetimeScope in ASP.NET Core
    var connString = BookstoreConfiguration.GetConnectionString("BookstoreDatabaseConnection");
    containerBuilder.RegisterType<ApplicationDbContext>()
        .WithParameter("connectionString", connString)
        .InstancePerLifetimeScope();

    // Repositories
    containerBuilder.RegisterType<CustomerRepository>().As<ICustomerRepository>().InstancePerLifetimeScope();
    containerBuilder.RegisterType<AddressRepository>().As<IAddressRepository>().InstancePerLifetimeScope();
    containerBuilder.RegisterType<BookRepository>().As<IBookRepository>().InstancePerLifetimeScope();
    containerBuilder.RegisterType<ShoppingCartRepository>().As<IShoppingCartRepository>().InstancePerLifetimeScope();
    containerBuilder.RegisterType<OrderRepository>().As<IOrderRepository>().InstancePerLifetimeScope();
    containerBuilder.RegisterType<ReferenceDataRepository>().As<IReferenceDataRepository>().InstancePerLifetimeScope();

    containerBuilder.RegisterGeneric(typeof(PaginatedList<>)).As(typeof(IPaginatedList<>)).InstancePerLifetimeScope();

    // File service
    if (BookstoreConfiguration.GetSetting("Services/FileService") == "aws")
    {
        containerBuilder.RegisterType<AmazonS3Client>().As<IAmazonS3>().InstancePerLifetimeScope();
        containerBuilder.RegisterType<S3FileService>().As<IFileService>().InstancePerLifetimeScope();
    }
    else
    {
        // wwwroot/Content is the static-files root in ASP.NET Core
        var webRootPath = Path.Combine(
            Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? string.Empty,
            "wwwroot", "Content");
        containerBuilder.RegisterInstance(new LocalFileService(webRootPath)).As<IFileService>().SingleInstance();
    }

    // Image validation service
    if (BookstoreConfiguration.GetSetting("Services/ImageValidationService") == "aws")
    {
        containerBuilder.RegisterType<AmazonRekognitionClient>().As<IAmazonRekognition>().InstancePerLifetimeScope();
        containerBuilder.RegisterType<RekognitionImageValidationService>().As<IImageValidationService>().InstancePerLifetimeScope();
    }
    else
    {
        containerBuilder.RegisterType<LocalImageValidationService>().As<IImageValidationService>().InstancePerLifetimeScope();
    }

    // LocalAuthenticationMiddleware – only registered for non-aws auth
    if (BookstoreConfiguration.GetSetting("Services/Authentication") != "aws")
    {
        containerBuilder.RegisterType<LocalAuthenticationMiddleware>().InstancePerLifetimeScope();
    }
});

// ---------------------------------------------------------------------------
// BUILD
// ---------------------------------------------------------------------------
var app = builder.Build();

// ---------------------------------------------------------------------------
// 7. MIDDLEWARE PIPELINE
// ---------------------------------------------------------------------------

// Exception handling (equivalent to Application_Error + HandleErrorAttribute)
if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}
else
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

// Log unhandled exceptions via NLog (Application_Error equivalent)
app.Use(async (context, next) =>
{
    try
    {
        await next(context);
    }
    catch (Exception ex)
    {
        var logger = LogManager.GetCurrentClassLogger();
        logger.Error(ex, "Unhandled exception");
        throw;
    }
});

app.UseHttpsRedirection();
app.UseStaticFiles();

app.UseRouting();

// Authentication & authorisation middleware
app.UseAuthentication();
app.UseAuthorization();

// Local authentication middleware for non-AWS environments
// (replaces DependencyInjectionSetup's app.UseAutofacMiddleware + AuthenticationConfig local path)
if (BookstoreConfiguration.GetSetting("Services/Authentication") != "aws")
{
    app.UseMiddleware<LocalAuthenticationMiddleware>();
}

// ---------------------------------------------------------------------------
// 8. ENDPOINT ROUTING
//    – Area route  (Admin/{controller}/{action}/{id?})
//    – Default MVC route ({controller}/{action}/{id?})
//    (replaces RouteConfig.RegisterRoutes + AreaRegistration.RegisterAllAreas)
// ---------------------------------------------------------------------------
app.MapControllerRoute(
    name: "areas",
    pattern: "{area:exists}/{controller=Home}/{action=Index}/{id?}",
    defaults: null,
    constraints: null,
    dataTokens: new { area = "Admin" });

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");

// ---------------------------------------------------------------------------
// 9. RUN
// ---------------------------------------------------------------------------
app.Run();
