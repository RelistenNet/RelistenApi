using System;
using System.Linq;
using Dapper;
using Hangfire;
using Hangfire.Console;
using Hangfire.Redis.StackExchange;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;
using Newtonsoft.Json;
using Npgsql;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Relisten.Api.Models;
using Relisten.Api.Models.Api;
using Relisten.Controllers.V4;
using Relisten.Data;
using Relisten.Import;
using Relisten.Ingestion;
using Relisten.Services.Auth;
using Relisten.Services.Health;
using Relisten.Services.Indexing;
using Relisten.Services.Notifications;
using Relisten.Services.Popularity;
using Relisten.Vendor.ArchiveOrg;
using Serilog;
using SimpleMigrations;
using SimpleMigrations.DatabaseProvider;
using StackExchange.Redis;

namespace Relisten
{
    public class Startup
    {
        public Startup(IConfiguration configuration, IHostEnvironment hostEnvironment)
        {
            Configuration = configuration;
            HostEnvironment = hostEnvironment;
        }

        private IConfiguration Configuration { get; }
        private IHostEnvironment HostEnvironment { get; }

        // This method gets called by the runtime. Use this method to add services to the container.
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddCors();
            services.AddV4Catalog();
            services.Configure<ClientKeyOptions>(Configuration.GetSection("Catalog:ClientKeys"));
            services.AddSingleton<ClientKeyRegistry>();
            services.AddHostedService(provider => provider.GetRequiredService<ClientKeyRegistry>());
            Relisten.GraphQL.CatalogGraphRegistration.AddCatalogGraph(services, Configuration);
            services.AddResponseCompression();
            services.AddHttpContextAccessor();
            services.AddTransient<
                IConfigureOptions<MvcNewtonsoftJsonOptions>,
                RelistenApiJsonOptionsWrapper
            >();

            SetupAuthentication(services);

            // Add framework services.
            services
                .AddMvc(mvcOptions =>
                {
                    mvcOptions.EnableEndpointRouting = false;
                })
                .AddNewtonsoftJson();

            var otlpEndpoint = Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT");
            if (otlpEndpoint != null)
            {
                services
                    .AddOpenTelemetry()
                    .ConfigureResource(resource => resource.AddService(serviceName: "relistenapi"))
                    .WithTracing(tracing =>
                        tracing
                            .AddAspNetCoreInstrumentation(options =>
                            {
                                options.EnrichWithHttpResponse = (activity, response) =>
                                {
                                    var endpoint = response.HttpContext.GetEndpoint();
                                    if (endpoint is RouteEndpoint routeEndpoint)
                                    {
                                        var descriptor =
                                            routeEndpoint.Metadata.GetMetadata<ControllerActionDescriptor>();
                                        if (descriptor is not null)
                                        {
                                            var controller = descriptor.ControllerName;
                                            var action = descriptor.ActionName;

                                            var pathParameters = descriptor
                                                .Parameters.Where(p =>
                                                    p.BindingInfo is null
                                                    || p.BindingInfo.BindingSource?.Id == "Path"
                                                )
                                                .Select(p => $"{{{p.Name}}}");

                                            var route = string.Join(
                                                "/",
                                                [controller, action, .. pathParameters]
                                            );

                                            activity.DisplayName = $"{route}";
                                            activity.SetTag("http.route", route);
                                        }
                                    }
                                };
                            })
                            .AddNpgsql()
                            .AddHttpClientInstrumentation(options =>
                            {
                                options.FilterHttpRequestMessage = request =>
                                    !request.Options.TryGetValue(
                                        DiscordWebhookNotifier.SuppressTracingKey,
                                        out var suppressTracing
                                    ) || !suppressTracing;
                            })
                            .AddHangfireInstrumentation()
                            .AddSource("Relisten.Import")
                            .AddSource("Relisten.GraphQL")
                            .AddOtlpExporter(otlpOptions =>
                            {
                                otlpOptions.Endpoint = new Uri(otlpEndpoint);

                                otlpOptions.Protocol = OtlpExportProtocol.Grpc;
                            })
                    )
                    .WithMetrics(metrics =>
                        metrics
                            .AddAspNetCoreInstrumentation()
                            .AddMeter("Npgsql")
                            .AddMeter("Relisten.Catalog")
                            .AddMeter("Relisten.GraphQL")
                            .AddOtlpExporter(otlpOptions =>
                            {
                                otlpOptions.Endpoint = new Uri(otlpEndpoint);
                                otlpOptions.Protocol = OtlpExportProtocol.Grpc;
                            })
                    );
            }

            services.AddSwaggerGen(c =>
            {
                c.SwaggerDoc(
                    "v2",
                    new OpenApiInfo
                    {
                        Version = "v2",
                        Title = "Relisten API",
                        Contact = new OpenApiContact
                        {
                            Name = "Alec Gorge",
                            Url = new Uri("https://twitter.com/alecgorge"),
                        },
                        License = new OpenApiLicense
                        {
                            Name = "MIT",
                            Url = new Uri("https://opensource.org/licenses/MIT"),
                        },
                    }
                );

                c.SwaggerDoc(
                    "v3",
                    new OpenApiInfo
                    {
                        Version = "v3",
                        Title = "Relisten API",
                        Contact = new OpenApiContact
                        {
                            Name = "Alec Gorge",
                            Url = new Uri("https://twitter.com/alecgorge"),
                        },
                        License = new OpenApiLicense
                        {
                            Name = "MIT",
                            Url = new Uri("https://opensource.org/licenses/MIT"),
                        },
                    }
                );

                c.SchemaFilter<SwaggerSkipV2PropertyFilter>();
            });

            services.AddSwaggerGenNewtonsoftSupport();

            SqlMapper.AddTypeHandler(new PersistentIdentifierHandler());
            SqlMapper.AddTypeHandler(new DateTimeHandler());

            JsonConvert.DefaultSettings = () =>
                new JsonSerializerSettings { DateTimeZoneHandling = DateTimeZoneHandling.Utc };

            services.AddSingleton<DbService>(serviceProvider =>
            {
                var dbUrl =
                    Configuration["DATABASE_URL"]
                    ?? throw new InvalidOperationException("DATABASE_URL is required");
                var writeHost = Configuration["PGBOUNCER_WRITE_HOST"];
                var readOnlyHost = Configuration["PGBOUNCER_READ_ONLY_HOST"];

                if (
                    HostEnvironment.IsProduction()
                    && (
                        string.IsNullOrWhiteSpace(writeHost)
                        || string.IsNullOrWhiteSpace(readOnlyHost)
                    )
                )
                {
                    throw new InvalidOperationException(
                        "PGBOUNCER_WRITE_HOST and PGBOUNCER_READ_ONLY_HOST are required in production"
                    );
                }

                var logger = serviceProvider.GetRequiredService<ILogger<DbService>>();
                var db = new DbService(dbUrl, writeHost, readOnlyHost, HostEnvironment, logger);

                // Run migrations immediately after construction
                using (var pg = db.CreateConnection(longTimeout: true, readOnly: false))
                {
                    var migrationsAssembly = typeof(Startup).Assembly;
                    var databaseProvider = new PostgresqlDatabaseProvider(pg);
                    var migrator = new SimpleMigrator(migrationsAssembly, databaseProvider);
                    try
                    {
                        migrator.Load();
                    }
                    catch (MissingMigrationException ex) when (HostEnvironment.IsDevelopment())
                    {
                        Log.Warning(
                            ex,
                            "Skipping migration validation because the local development database is ahead of this checkout."
                        );
                        return db;
                    }

                    if (migrator.CurrentMigration == null || migrator.CurrentMigration.Version == 0)
                    {
                        migrator.Baseline(2);
                    }

                    migrator.MigrateTo(migrator.LatestMigration.Version);

                    if (migrator.LatestMigration.Version != migrator.CurrentMigration!.Version)
                    {
                        var msg =
                            $"The newest available migration ({migrator.LatestMigration.Version}) != The current database migration ({migrator.CurrentMigration!.Version}). You probably need to add a call to run the migration.";
                        if (HostEnvironment.IsDevelopment())
                        {
                            Log.Warning(msg);
                        }
                        else
                        {
                            throw new Exception(msg);
                        }
                    }
                }

                return db;
            });
            services.AddSingleton<IReadinessCheck, DatabaseReadinessCheck>();

            var configurationOptions = RedisService.BuildConfiguration(Configuration["REDIS_URL"]!);

            // use the static property because it is formatted correctly for NpgSQL
            services.AddHangfire(hangfire =>
            {
                // processed into a connection string
                // hangfire.UsePostgreSqlStorage(DbService.ConnStr);

                hangfire.UseRedisStorage(
                    ConnectionMultiplexer.Connect(configurationOptions),
                    new RedisStorageOptions
                    {
                        InvisibilityTimeout = TimeSpan.FromHours(4),
                        ExpiryCheckInterval = TimeSpan.FromMinutes(1),
                    }
                );
                hangfire.UseConsole();
            });

            if (!HostEnvironment.IsDevelopment())
            {
                if (
                    !string.IsNullOrEmpty(Configuration["ENABLE_HANGFIRE_SERVER"])
                    && Configuration["ENABLE_HANGFIRE_SERVER"] != "false"
                )
                {
                    services.AddHangfireServer(options =>
                    {
                        options.Queues = ["default"];
                        options.ServerName = $"relistenapi:default ({Environment.MachineName})";
                    });
                }
            }

            var redis = new RedisService(configurationOptions);
            services.AddSingleton(redis);
            services.AddSingleton(Configuration);

            services
                .AddDataProtection()
                .PersistKeysToStackExchangeRedis(redis.connection, "DataProtection-Keys")
                .SetApplicationName("RelistenApi");

            services.AddRelistenCatalogServices();
            services.AddTemporalIngestionClient(Configuration);
        }

        // This method gets called by the runtime. Use this method to configure the HTTP request pipeline.
        public void Configure(IApplicationBuilder app, IWebHostEnvironment env)
        {
            if (env.IsDevelopment())
            {
                app.UseDeveloperExceptionPage();
            }

            app.UseResponseCompression();

            app.UseSerilogRequestLogging(options =>
            {
                options.EnrichDiagnosticContext = (diagnosticContext, httpContext) =>
                {
                    diagnosticContext.Set(
                        "UserAgent",
                        httpContext.Request.Headers["User-Agent"].ToString()
                    );
                    if (httpContext.Connection.RemoteIpAddress is { } remoteIpAddress)
                    {
                        diagnosticContext.Set("RemoteIP", remoteIpAddress);
                    }
                };
            });

            Relisten.Controllers.V4.V4CatalogRegistration.UseReviewSearchForwardedClient(
                app,
                Configuration
            );
            app.UseRouting();

            // Legacy global CORS handles preflight before MVC sees controller attributes.
            // Select v4's validator policy first so browsers may send If-None-Match.
            app.UseV4CatalogCors();
            app.UseMiddleware<ClientKeyMiddleware>();

            app.UseWhen(
                context => !context.Request.Path.StartsWithSegments("/api/v4"),
                legacy =>
                    legacy.UseCors(builder =>
                        builder
                            .WithMethods("GET", "POST", "OPTIONS", "HEAD")
                            .WithOrigins("*")
                            .AllowAnyMethod()
                    )
            );

            app.UseAuthentication();
            app.UseAuthorization();
            app.UseStaticFiles();

            Relisten.GraphQL.CatalogGraphRegistration.UseCatalogGraph(app);
            app.UseMvc();

            if (
                !env.IsDevelopment()
                && !string.IsNullOrEmpty(Configuration["ENABLE_HANGFIRE_SERVER"])
                && Configuration["ENABLE_HANGFIRE_SERVER"] != "false"
            )
            {
                app.ApplicationServices.GetRequiredService<IRecurringJobManager>()
                    .AddOrUpdate<Relisten.Services.Popularity.PopularityJobs>(
                        "popularity:nightly",
                        job => job.RefreshReadModel(default),
                        Cron.Daily(hour: 5),
                        new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc }
                    );
            }

            if (!env.IsDevelopment())
            {
                app.UseHangfireDashboard(
                    "/relisten-admin/hangfire",
                    new DashboardOptions { Authorization = [new MyAuthorizationFilter()] }
                );
            }

            app.UseSwagger(c =>
            {
                c.RouteTemplate = "api-docs/{documentName}/swagger.json";
            });

            app.UseSwaggerUI(ctx =>
            {
                ctx.RoutePrefix = "api-docs";
                ctx.SwaggerEndpoint("/api-docs/v4/swagger.json", "Relisten catalog v4");
                ctx.SwaggerEndpoint("/api-docs/v3/swagger.json", "Relisten API v3");
                ctx.SwaggerEndpoint("/api-docs/v2/swagger.json", "Relisten API v2");
            });

            app.UseWhen(
                context => !context.Request.Path.StartsWithSegments("/api/v4"),
                legacy =>
                    legacy.UseCors(builder =>
                        builder
                            .WithMethods("GET", "POST", "OPTIONS", "HEAD")
                            .WithOrigins("*")
                            .AllowAnyMethod()
                    )
            );
        }

        public void SetupAuthentication(IServiceCollection services)
        {
            var userStore = new EnvUserStore(Configuration);
            var roleStore = new EnvRoleStore();
            services.AddScoped<IPasswordHasher<ApplicationUser>, PlaintextHasher>();
            services.AddSingleton<IUserStore<ApplicationUser>>(userStore);
            services.AddSingleton<IUserPasswordStore<ApplicationUser>>(userStore);
            services.AddSingleton<IRoleStore<ApplicationRole>>(roleStore);
            services.AddSingleton<
                IUserClaimsPrincipalFactory<ApplicationUser>,
                EnvUserPrincipalFactory
            >();

            services.AddAuthentication();
            services.AddAuthorization();
            services
                .AddIdentity<ApplicationUser, ApplicationRole>(options =>
                {
                    options.Password.RequiredLength = 1;
                    options.Password.RequireLowercase = false;
                    options.Password.RequireUppercase = false;
                    options.Password.RequireDigit = false;
                    options.Password.RequireNonAlphanumeric = false;
                })
                .AddDefaultTokenProviders();

            services.ConfigureApplicationCookie(options =>
            {
                options.LoginPath = "/relisten-admin/login";

                options.ExpireTimeSpan = TimeSpan.FromDays(365);
            });

            services.Configure<SecurityStampValidatorOptions>(options =>
            {
                // enables immediate logout, after updating the user's stat.
                options.ValidationInterval = TimeSpan.FromDays(365);
            });
        }
    }

    public class RelistenApiJsonOptionsWrapper : IConfigureOptions<MvcNewtonsoftJsonOptions>
    {
        public static readonly JsonSerializerSettings DefaultSerializerSettings =
            ApplyDefaultSerializerSettings(new JsonSerializerSettings());

        public static readonly JsonSerializerSettings ApiV3SerializerSettings =
            new Lazy<JsonSerializerSettings>(() =>
            {
                var settings = ApplyDefaultSerializerSettings(new JsonSerializerSettings());
                settings.ContractResolver = new ApiV3ContractResolver();

                return settings;
            }).Value;

        public void Configure(MvcNewtonsoftJsonOptions jsonOptions)
        {
            ApplyDefaultSerializerSettings(jsonOptions.SerializerSettings);
        }

        private static JsonSerializerSettings ApplyDefaultSerializerSettings(
            JsonSerializerSettings settings
        )
        {
            settings.DateFormatString = "yyyy'-'MM'-'dd'T'HH':'mm':'ssK";
            settings.DateTimeZoneHandling = DateTimeZoneHandling.Utc;
            settings.Converters.Add(new NormalizationEnumConverter());
            return settings;
        }
    }
}
