using System.Net;
using System.Text.Json.Nodes;
using Dapper;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Migrations;
using Npgsql;
using Relisten;
using Relisten.Api.Models;
using Relisten.Controllers;
using Relisten.Ingestion;

namespace RelistenApiTests.Controllers;

public abstract class LegacyCatalogHttp
{
    private MigrationTestDatabase? database;
    private RedisService? redis;
    private WebApplication? app;
    private HttpClient? http;
    private string? previousPrimary;
    private string? previousReplica;

    protected NpgsqlConnection Database => database!.Connection;
    protected RedisService Redis => redis!;

    [OneTimeSetUp]
    public async Task Start()
    {
        MigratedTestDatabase.RequireLocalDatabase();
        database = await MigrationTestDatabase.CreateBeforeAsync<ArtistListing>();
        database.ApplyMigration();

        previousPrimary = DbService.ConnStr;
        previousReplica = DbService.ReadOnlyConnStr;
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = Environments.Production }
        );
        var databaseUrl = new UriBuilder(LocalTestDatabase.DatabaseUrl)
        {
            Path = Database.Database,
        }.Uri.ToString();
        builder.Services.AddSingleton(
            new DbService(
                databaseUrl,
                null,
                null,
                builder.Environment,
                NullLogger<DbService>.Instance
            )
        );
        var redisOptions = RedisService.BuildConfiguration("redis://127.0.0.1:16379");
        // Isolate the legacy fixtures from the development and other test caches.
        redisOptions.DefaultDatabase = 14;
        redis = new RedisService(redisOptions);
        builder.Services.AddSingleton(redis);
        builder.Services.AddSingleton<IBackgroundJobClient>(new IgnoreBackgroundJobs());
        builder.Services.AddRelistenCatalogServices();
        builder.Services.AddTransient<
            IConfigureOptions<MvcNewtonsoftJsonOptions>,
            RelistenApiJsonOptionsWrapper
        >();
        builder
            .Services.AddControllers()
            .AddApplicationPart(typeof(ArtistsController).Assembly)
            .AddNewtonsoftJson();
        SqlMapper.AddTypeHandler(new PersistentIdentifierHandler());
        SqlMapper.AddTypeHandler(new DateTimeHandler());
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));

        app = builder.Build();
        app.UseDeveloperExceptionPage();
        app.MapControllers();
        await app.StartAsync();
        var address = app
            .Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses.Single();
        http = new HttpClient { BaseAddress = new Uri(address) };
    }

    [OneTimeTearDown]
    public async Task Stop()
    {
        http?.Dispose();
        if (app is not null)
        {
            await app.DisposeAsync();
        }
        redis?.connection.Dispose();
        if (database is not null)
        {
            await database.DisposeAsync();
        }
        DbService.ConnStr = previousPrimary!;
        DbService.ReadOnlyConnStr = previousReplica!;
    }

    protected async Task<JsonNode> GetJson(string path)
    {
        using var response = await http!.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);
        return JsonNode.Parse(body)!;
    }

    private sealed class IgnoreBackgroundJobs : IBackgroundJobClient
    {
        public string Create(Job job, IState state) => "legacy-http-test";

        public bool ChangeState(string jobId, IState state, string expectedState) =>
            throw new NotSupportedException();
    }
}
