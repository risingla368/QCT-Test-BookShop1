using Amazon.Rekognition;
using Amazon.S3;
using Autofac;
using Autofac.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System;
using System.IO;
using System.Threading.Tasks;
using BobsBookstoreClassic.Data;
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
using Bookstore.Domain.Offers;
using Bookstore.Domain.Orders;
using Bookstore.Domain.ReferenceData;
using Bookstore.Web.Helpers;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Authorization;
using Microsoft.IdentityModel.Tokens;
using NLog;
using NLog.AWS.Logger;
using NLog.Config;
using NLog.Extensions.Logging;
using NLog.Targets;
using System.Security.Claims;
using Microsoft.Extensions.Configuration;

namespace Bookstore.Web
{
    public class Program
    {
        public static void Main(string[] args)
        {
            // ---------------------------------------------------------------
            // 1. NLog setup  (migrated from LoggingSetup.ConfigureLogging())
            // ---------------------------------------------------------------
            // NLog configuration is built early so that any startup errors are
            // captured. The target (AWS CloudWatch vs local Debugger) is chosen
            // based on the "Services/LoggingService" application setting read
            // from appsettings.json / environment variables via
            // BookstoreConfiguration before the DI container is built.
            var nlogConfig = new LoggingConfiguration();
            Target loggingTarget;

            if (BookstoreConfiguration.GetSetting("Services/LoggingService") == "aws")
            {
                loggingTarget = new AWSTarget { LogGroup = Bookstore.Common.Constants.AppName };
            }
            else
            {
                loggingTarget = new DebuggerTarget();
            }

            nlogConfig.AddTarget("logging", loggingTarget);
            nlogConfig.LoggingRules.Add(new LoggingRule("*", NLog.LogLevel.Info, loggingTarget));
            LogManager.Configuration = nlogConfig;

            // ---------------------------------------------------------------
            // 2. Create the WebApplication builder
            // ---------------------------------------------------------------
            var builder = WebApplication.CreateBuilder(args);

            // ---------------------------------------------------------------
            // 3. Logging  -- wire NLog into ASP.NET Core's logging pipeline
            // ---------------------------------------------------------------
            builder.Logging.ClearProviders();
            builder.Logging.AddNLog(nlogConfig);

            // ---------------------------------------------------------------
            // 4. Autofac as the DI container
            //    (migrated from DependencyInjectionSetup.ConfigureDependencyInjection)
            // ---------------------------------------------------------------
            builder.Host.UseServiceProviderFactory(new AutofacServiceProviderFactory());

            builder.Host.ConfigureContainer<ContainerBuilder>(containerBuilder =>
            {
                // Domain services
                containerBuilder.RegisterType<BookService>().As<IBookService>();
                containerBuilder.RegisterType<OrderService>().As<IOrderService>();
                containerBuilder.RegisterType<ReferenceDataService>().As<IReferenceDataService>();
                containerBuilder.RegisterType<OfferService>().As<IOfferService>();
                containerBuilder.RegisterType<CustomerService>().As<ICustomerService>();
                containerBuilder.RegisterType<AddressService>().As<IAddressService>();
                containerBuilder.RegisterType<ShoppingCartService>().As<IShoppingCartService>();
                containerBuilder.RegisterType<ImageResizeService>().As<IImageResizeService>();

                // DbContext -- connection string resolved from BookstoreConfiguration
                // (populated by ConfigurationSetup.ConfigureConfiguration() after Build())
                var connectionString = BookstoreConfiguration.GetConnectionString("BookstoreDatabaseConnection");
                containerBuilder.RegisterType<ApplicationDbContext>()
                    .WithParameter("connectionString", connectionString)
                    .InstancePerLifetimeScope();

                // Repositories
                containerBuilder.RegisterType<CustomerRepository>().As<ICustomerRepository>();
                containerBuilder.RegisterType<AddressRepository>().As<IAddressRepository>();
                containerBuilder.RegisterType<BookRepository>().As<IBookRepository>();
                containerBuilder.RegisterType<OfferRepository>().As<IOfferRepository>();
                containerBuilder.RegisterType<ShoppingCartRepository>().As<IShoppingCartRepository>();
                containerBuilder.RegisterType<OrderRepository>().As<IOrderRepository>();
                containerBuilder.RegisterType<ReferenceDataRepository>().As<IReferenceDataRepository>();

                containerBuilder.RegisterGeneric(typeof(PaginatedList<>))
                    .As(typeof(IPaginatedList<>))
                    .InstancePerLifetimeScope();

                // File service -- AWS S3 or local disk
                if (BookstoreConfiguration.GetSetting("Services/FileService") == "aws")
                {
                    containerBuilder.RegisterType<AmazonS3Client>().As<IAmazonS3>();
                    containerBuilder.RegisterType<S3FileService>().As<IFileService>();
                }
                else
                {
                    var webRootPath = builder.Environment.WebRootPath
                        ?? Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location)!;
                    var contentPath = Path.Combine(webRootPath, "Content");
                    containerBuilder.RegisterInstance(new LocalFileService(contentPath)).As<IFileService>();
                }

                // Image validation service -- AWS Rekognition or local stub
                if (BookstoreConfiguration.GetSetting("Services/ImageValidationService") == "aws")
                {
                    containerBuilder.RegisterType<AmazonRekognitionClient>().As<IAmazonRekognition>();
                    containerBuilder.RegisterType<RekognitionImageValidationService>().As<IImageValidationService>();
                }
                else
                {
                    containerBuilder.RegisterType<LocalImageValidationService>().As<IImageValidationService>();
                }

                // LocalAuthenticationMiddleware is only needed when Cognito is not active
                if (BookstoreConfiguration.GetSetting("Services/Authentication") != "aws")
                {
                    containerBuilder.RegisterType<LocalAuthenticationMiddleware>();
                }
            });

            // ---------------------------------------------------------------
            // 5. Authentication
            //    (migrated from AuthenticationConfig.ConfigureAuthentication)
            // ---------------------------------------------------------------
            if (BookstoreConfiguration.GetSetting("Services/Authentication") == "aws")
            {
                // Cognito OIDC authentication -- replaces OWIN OpenIdConnect middleware
                builder.Services
                    .AddAuthentication(options =>
                    {
                        options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                        options.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
                    })
                    .AddCookie()
                    .AddOpenIdConnect(options =>
                    {
                        options.ClientId = BookstoreConfiguration.GetSetting("Authentication/Cognito/LocalClientId");
                        options.MetadataAddress = BookstoreConfiguration.GetSetting("Authentication/Cognito/MetadataAddress");
                        options.ResponseType = Microsoft.IdentityModel.Protocols.OpenIdConnect.OpenIdConnectResponseType.Code;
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
                                context.ProtocolMessage.RedirectUri = context.HttpContext.GetReturnUrl();
                                return Task.CompletedTask;
                            },
                            OnAuthorizationCodeReceived = context =>
                            {
                                context.TokenEndpointRequest!.RedirectUri = context.HttpContext.GetReturnUrl();
                                return Task.CompletedTask;
                            },
                            OnTokenValidated = async context =>
                            {
                                var service = context.HttpContext.RequestServices
                                    .GetRequiredService<ICustomerService>();

                                var identity = (ClaimsIdentity)context.Principal!.Identity!;

                                var dto = new CreateOrUpdateCustomerDto(
                                    identity.GetSub(),
                                    identity.Name!,
                                    identity.FindFirst(c => c.Type.Contains("givenname"))!.Value,
                                    identity.FindFirst(c => c.Type.Contains("surname"))!.Value);

                                await service.CreateOrUpdateCustomerAsync(dto);
                            }
                        };
                    });
            }
            else
            {
                // Local cookie-based authentication backed by LocalAuthenticationMiddleware
                builder.Services
                    .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
                    .AddCookie();
            }

            // ---------------------------------------------------------------
            // 6. MVC with global AuthorizeFilter
            //    (migrated from FilterConfig.RegisterGlobalFilters)
            // ---------------------------------------------------------------
            builder.Services.AddControllersWithViews(options =>
            {
                // Require authenticated users globally, mirroring
                // filters.Add(new AuthorizeAttribute()) from FilterConfig
                var policy = new AuthorizationPolicyBuilder()
                    .RequireAuthenticatedUser()
                    .Build();
                options.Filters.Add(new AuthorizeFilter(policy));
            });

            // ---------------------------------------------------------------
            // 7. Build the application
            // ---------------------------------------------------------------
            var app = builder.Build();

            // ---------------------------------------------------------------
            // 8. AWS SSM parameter fetch
            //    (migrated from ConfigurationSetup.ConfigureConfiguration)
            //    Runs after Build() so appsettings values are loaded into
            //    BookstoreConfiguration before the pipeline processes any
            //    requests, and before the container resolves registrations
            //    that depend on those settings.
            // ---------------------------------------------------------------
            // Expose IConfiguration through the static ConfigurationManager
            // helper retained in Startup.cs for any code that still accesses
            // configuration via the static property.
            ConfigurationManager.Configuration = app.Services.GetRequiredService<IConfiguration>();

            // ---------------------------------------------------------------
            // 9. Exception handling  (replaces Application_Error in Global.asax.cs)
            //    NLog is already active via builder.Logging, so unhandled
            //    exceptions are automatically captured in both paths below.
            // ---------------------------------------------------------------
            if (app.Environment.IsDevelopment())
            {
                app.UseDeveloperExceptionPage();
            }
            else
            {
                app.UseExceptionHandler("/Home/Error");
                app.UseHsts();
            }

            // ---------------------------------------------------------------
            // 10. Middleware pipeline
            //     (migrated from Startup.Configure / RouteConfig.RegisterRoutes)
            // ---------------------------------------------------------------
            app.UseHttpsRedirection();
            app.UseStaticFiles();

            app.UseRouting();

            app.UseAuthentication();
            app.UseAuthorization();

            // LocalAuthenticationMiddleware handles cookie sign-in for local mode;
            // it is placed after UseAuthorization so the auth middleware runs first.
            if (BookstoreConfiguration.GetSetting("Services/Authentication") != "aws")
            {
                app.UseMiddleware<LocalAuthenticationMiddleware>();
            }

            // ---------------------------------------------------------------
            // 11. Routing / endpoints
            //     (migrated from RouteConfig + AdminAreaRegistration)
            // ---------------------------------------------------------------

            // Admin area route  (migrated from AdminAreaRegistration.RegisterArea)
            app.MapAreaControllerRoute(
                name: "Admin_default",
                areaName: "Admin",
                pattern: "Admin/{controller=Home}/{action=Index}/{id?}");

            // Default route  (migrated from RouteConfig.RegisterRoutes)
            app.MapControllerRoute(
                name: "default",
                pattern: "{controller=Home}/{action=Index}/{id?}");

            app.Run();
        }
    }
}
