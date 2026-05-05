using Amazon.Rekognition;
using Amazon.S3;
using Autofac;
using Autofac.Extensions.DependencyInjection;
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
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.IdentityModel.Tokens;
using NLog;
using NLog.AWS.Logger;
using NLog.Config;
using NLog.Extensions.Logging;
using NLog.Targets;
using NLog.Web;


var builder = WebApplication.CreateBuilder(args);
builder.Host.UseNLog();

// ---------------------------------------------------------------------------
// 1. Configuration — mirror ConfigurationSetup.ConfigureConfiguration()
// ---------------------------------------------------------------------------
// appsettings.json is loaded automatically by WebApplication.CreateBuilder().
// AWS Systems Manager Parameter Store values are loaded at runtime via
// BookstoreConfiguration when the relevant service mode is "aws".
// BookstoreConfiguration reads from IConfiguration so no extra wiring needed
// beyond making the configuration available (done below).


// ---------------------------------------------------------------------------
// 2. Logging — mirror LoggingSetup.ConfigureLogging()
// ---------------------------------------------------------------------------
var loggingConfig = new LoggingConfiguration();
Target loggingTarget;

if (BookstoreConfiguration.GetSetting("Services/LoggingService") == "aws")
{
    loggingTarget = new AWSTarget { LogGroup = "Bookstore" };
}
else
{
    loggingTarget = new DebuggerTarget();
}

loggingConfig.AddTarget("logging", loggingTarget);
loggingConfig.LoggingRules.Add(new LoggingRule("*", NLog.LogLevel.Info, loggingTarget));
LogManager.Configuration = loggingConfig;

builder.Logging.ClearProviders();
builder.Logging.AddNLog();

// ---------------------------------------------------------------------------
// 3. Autofac — mirror DependencyInjectionSetup.ConfigureDependencyInjection()
// ---------------------------------------------------------------------------
builder.Host.UseServiceProviderFactory(new AutofacServiceProviderFactory());

builder.Host.ConfigureContainer<ContainerBuilder>(containerBuilder =>
{
    // Service registrations
    containerBuilder.RegisterType<BookService>().As<IBookService>();
    containerBuilder.RegisterType<OrderService>().As<IOrderService>();
    containerBuilder.RegisterType<ReferenceDataService>().As<IReferenceDataService>();
    containerBuilder.RegisterType<CustomerService>().As<ICustomerService>();
    containerBuilder.RegisterType<AddressService>().As<IAddressService>();
    containerBuilder.RegisterType<ShoppingCartService>().As<IShoppingCartService>();
    containerBuilder.RegisterType<ImageResizeService>().As<IImageResizeService>();

    // Database
    var connectionString = BookstoreConfiguration.GetConnectionString("BookstoreDatabaseConnection");
    containerBuilder.RegisterType<ApplicationDbContext>()
        .WithParameter("connectionString", connectionString)
        .InstancePerLifetimeScope();

    // Repository registrations
    containerBuilder.RegisterType<CustomerRepository>().As<ICustomerRepository>();
    containerBuilder.RegisterType<AddressRepository>().As<IAddressRepository>();
    containerBuilder.RegisterType<BookRepository>().As<IBookRepository>();
    containerBuilder.RegisterType<ShoppingCartRepository>().As<IShoppingCartRepository>();
    containerBuilder.RegisterType<OrderRepository>().As<IOrderRepository>();
    containerBuilder.RegisterType<ReferenceDataRepository>().As<IReferenceDataRepository>();

    containerBuilder.RegisterGeneric(typeof(PaginatedList<>))
        .As(typeof(IPaginatedList<>))
        .InstancePerLifetimeScope();

    // File service — local or AWS S3
    if (BookstoreConfiguration.GetSetting("Services/FileService") == "aws")
    {
        containerBuilder.RegisterType<AmazonS3Client>().As<IAmazonS3>();
        containerBuilder.RegisterType<S3FileService>().As<IFileService>();
    }
    else
    {
        var webRootPath = Path.Combine(
            builder.Environment.ContentRootPath, "wwwroot", "Content");
        containerBuilder.RegisterInstance(new LocalFileService(webRootPath)).As<IFileService>();
    }

    // Image validation — local or AWS Rekognition
    if (BookstoreConfiguration.GetSetting("Services/ImageValidationService") == "aws")
    {
        containerBuilder.RegisterType<AmazonRekognitionClient>().As<IAmazonRekognition>();
        containerBuilder.RegisterType<RekognitionImageValidationService>().As<IImageValidationService>();
    }
    else
    {
        containerBuilder.RegisterType<LocalImageValidationService>().As<IImageValidationService>();
    }

    // Local authentication middleware (only registered when not using Cognito)
    if (BookstoreConfiguration.GetSetting("Services/Authentication") != "aws")
    {
        containerBuilder.RegisterType<LocalAuthenticationMiddleware>();
    }
});

// ---------------------------------------------------------------------------
// 4. MVC — mirror FilterConfig.RegisterGlobalFilters() and area registration
// ---------------------------------------------------------------------------
builder.Services.AddControllersWithViews(options =>
{
    // Mirror FilterConfig: HandleErrorAttribute equivalent — use built-in exception handling
    // Mirror FilterConfig: global AuthorizeAttribute
    options.Filters.Add(new AuthorizeFilter(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build()));
});

// ---------------------------------------------------------------------------
// 5. Authentication — mirror AuthenticationSetup.ConfigureAuthentication()
// ---------------------------------------------------------------------------
if (BookstoreConfiguration.GetSetting("Services/Authentication") == "aws")
{
    // Cognito OpenIdConnect authentication
    builder.Services
        .AddAuthentication(options =>
        {
            options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            options.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
        })
        .AddCookie(CookieAuthenticationDefaults.AuthenticationScheme)
        .AddOpenIdConnect(OpenIdConnectDefaults.AuthenticationScheme, options =>
        {
            options.ClientId = BookstoreConfiguration.GetSetting("Authentication/Cognito/LocalClientId");
            options.MetadataAddress = BookstoreConfiguration.GetSetting("Authentication/Cognito/MetadataAddress");
            options.ResponseType = "code";
            options.UsePkce = true;
            options.Scope.Clear();
            options.Scope.Add("openid");
            options.Scope.Add("profile");
            options.SaveTokens = true;
            options.UseTokenLifetime = false;
            options.TokenValidationParameters = new TokenValidationParameters
            {
                NameClaimType = "cognito:username",
                RoleClaimType = "cognito:groups"
            };
            options.Events = new OpenIdConnectEvents
            {
                OnRedirectToIdentityProvider = context =>
                {
                    // Compute the redirect URI from the current request
                    var request = context.Request;
                    context.ProtocolMessage.RedirectUri =
                        $"{request.Scheme}://{request.Host}/signin-oidc";
                    return Task.CompletedTask;
                },
                OnAuthorizationCodeReceived = context =>
                {
                    var request = context.Request;
                    context.TokenEndpointRequest!.RedirectUri =
                        $"{request.Scheme}://{request.Host}/signin-oidc";
                    return Task.CompletedTask;
                },
                OnTokenValidated = async context =>
                {
                    var customerService = context.HttpContext
                        .RequestServices.GetRequiredService<ICustomerService>();

                    var identity = context.Principal?.Identity as System.Security.Claims.ClaimsIdentity;
                    if (identity == null) return;

                    var sub = identity.FindFirst("sub")?.Value ?? string.Empty;
                    var name = identity.Name ?? string.Empty;
                    var givenName = identity.FindFirst(c => c.Type.Contains("givenname"))?.Value ?? string.Empty;
                    var familyName = identity.FindFirst(c => c.Type.Contains("surname"))?.Value ?? string.Empty;

                    var dto = new CreateOrUpdateCustomerDto(sub, name, givenName, familyName);
                    await customerService.CreateOrUpdateCustomerAsync(dto);
                }
            };
        });
}
else
{
    // Local authentication — cookie-based, wired to LocalAuthenticationMiddleware
    builder.Services
        .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
        .AddCookie(CookieAuthenticationDefaults.AuthenticationScheme, options =>
        {
            options.LoginPath = "/Authentication/Login";
        });
}

builder.Services.AddHttpContextAccessor();

// ---------------------------------------------------------------------------
// 6. Build the application
// ---------------------------------------------------------------------------
var app = builder.Build();

// ---------------------------------------------------------------------------
// 7. Middleware pipeline
// ---------------------------------------------------------------------------
if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}
else
{
    // Mirror Global.asax Application_Error — structured error page + NLog logging
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

app.UseHttpsRedirection();

// Mirror BundleConfig — static files replace bundled assets
app.UseStaticFiles();

app.UseRouting();

// Authentication & authorisation middleware
app.UseAuthentication();
app.UseAuthorization();

// ---------------------------------------------------------------------------
// 8. Routing — mirror RouteConfig.RegisterRoutes() and AdminAreaRegistration
// ---------------------------------------------------------------------------

// Admin area route (mirror AdminAreaRegistration: "Admin/{controller}/{action}/{id}")
app.MapControllerRoute(
    name: "Admin_default",
    pattern: "Admin/{controller=Dashboard}/{action=Index}/{id?}",
    defaults: new { area = "Admin" },
    constraints: null,
    dataTokens: new { area = "Admin" }
);

// Default route (mirror RouteConfig: "{controller}/{action}/{id}")
app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}"
);

app.Run();
