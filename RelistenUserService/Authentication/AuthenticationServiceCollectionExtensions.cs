using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;
using OpenIddict.Client;
using OpenIddict.Client.AspNetCore;
using OpenIddict.Validation.AspNetCore;
using RelistenUserService.Authentication.Authorization;
using RelistenUserService.Authentication.Browser;
using RelistenUserService.Authentication.Development;
using RelistenUserService.Authentication.OpenIdConnect;
using RelistenUserService.Authentication.Sessions;
using RelistenUserService.Configuration;
using RelistenUserService.History;
using RelistenUserService.Identity;
using RelistenUserService.Identity.Entities;
using RelistenUserService.Identity.Usernames;
using RelistenUserService.Library;
using RelistenUserService.Persistence;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace RelistenUserService.Authentication;

public static class AuthenticationServiceCollectionExtensions
{
    public static IServiceCollection AddRelistenAccounts(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment,
        AccountsRuntimeConfiguration runtime
    )
    {
        services.AddSingleton(runtime);
        services.AddSingleton(runtime.Options);
        services.AddSingleton<PreviewOriginReload>();
        services.AddSingleton<PreviewOriginFileLoader>();
        services.AddHostedService(provider =>
            provider.GetRequiredService<PreviewOriginFileLoader>()
        );
        services.AddSingleton<ReloadableClientOptionsCache>();
        services.AddSingleton<IOptionsMonitorCache<OpenIddictClientOptions>>(provider =>
            provider.GetRequiredService<ReloadableClientOptionsCache>()
        );
        services.Configure<OpenIddictClientOptions>(options =>
        {
            foreach (var preview in runtime.BrowserOrigins.ConfiguredRegistrations.Previews)
            {
                options.Registrations.Add(
                    WebClientRegistration(runtime, preview.RegistrationId, preview.Callback)
                );
            }
        });
        services.TryAddSingleton(TimeProvider.System);
        // Validate the direct-primary exception during startup, not on the first refresh.
        _ = DatabaseConnectionString.ResolveRefreshTokenLocks(configuration, environment);
        services.AddSingleton<RefreshTokenLockProvider>();
        services.AddScoped<RefreshRetry>();
        services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders =
                ForwardedHeaders.XForwardedHost
                | ForwardedHeaders.XForwardedProto
                | (runtime.Mcp is null ? ForwardedHeaders.None : ForwardedHeaders.XForwardedFor);
            options.ForwardLimit = 1;
            options.AllowedHosts.Add(new HostString(runtime.Options.AuthHost).Host);
            options.AllowedHosts.Add(new HostString(runtime.Options.AccountsHost).Host);
            if (runtime.Mcp is { } mcp)
            {
                options.AllowedHosts.Add(mcp.Resource.Host);
            }
            foreach (var origin in runtime.WebOrigins.Select(value => new Uri(value)))
            {
                options.AllowedHosts.Add(origin.Host);
            }
            foreach (var network in runtime.TrustedProxyNetworks)
            {
                options.KnownIPNetworks.Add(network);
            }
        });

        services.AddDbContext<AccountsDbContext>(options =>
            options
                .UseNpgsql(
                    DatabaseConnectionString.Resolve(configuration),
                    postgres => postgres.MigrationsHistoryTable("__EFMigrationsHistory", "identity")
                )
                .UseOpenIddict<Guid>()
        );

        var dataProtection = services
            .AddDataProtection()
            .SetApplicationName("Relisten.UserService")
            .PersistKeysToDbContext<AccountsDbContext>();
        if (!environment.IsDevelopment())
        {
            var certificates = LoadCertificateSet(
                runtime.Options.DataProtectionCertificatePath,
                runtime.Options.DataProtectionCertificatePassword,
                runtime.Options.PreviousDataProtectionCertificatePath,
                runtime.Options.PreviousDataProtectionCertificatePassword,
                "Data Protection wrapping"
            );
            dataProtection
                .ProtectKeysWithCertificate(certificates[0])
                .UnprotectKeysWithAnyCertificate(certificates);
        }

        var openIddict = services.AddOpenIddict();
        openIddict
            .AddCore(options =>
                options
                    .UseEntityFrameworkCore()
                    .UseDbContext<AccountsDbContext>()
                    .ReplaceDefaultEntities<Guid>()
            )
            .AddServer(options =>
            {
                ConfigureServer(options, environment, runtime);
                OAuthIssuance.Configure(options);
                McpOAuth.Configure(options, runtime.Mcp);
            })
            .AddValidation(options =>
            {
                options.UseLocalServer();
                options.UseAspNetCore();
            });

        openIddict.AddClient(options => ConfigureClients(options, environment, runtime));

        services
            .AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme =
                    OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme =
                    OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme;
            })
            .AddScheme<AuthenticationSchemeOptions, AuthSsoAuthenticationHandler>(
                AuthenticationConstants.AuthSsoScheme,
                _ => { }
            )
            .AddScheme<AuthenticationSchemeOptions, WebSessionAuthenticationHandler>(
                AuthenticationConstants.WebSessionScheme,
                _ => { }
            )
            .AddScheme<AuthenticationSchemeOptions, RejectedAccountCredentialAuthenticationHandler>(
                AuthenticationConstants.RejectedAccountCredentialScheme,
                _ => { }
            )
            .AddPolicyScheme(
                AuthenticationConstants.AccountCredentialScheme,
                displayName: null,
                options => options.ForwardDefaultSelector = AccountCredentialSelector.SelectScheme
            );

        if (runtime.IsLocalDevelopment)
        {
            services.AddSingleton<DevelopmentDatabaseInitializer>();
        }

        services.AddAntiforgery(options =>
        {
            options.Cookie.Name = AuthenticationConstants.CsrfCookie;
            options.Cookie.HttpOnly = true;
            options.Cookie.Path = "/";
            options.Cookie.SameSite = SameSiteMode.Lax;
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.HeaderName = AuthenticationConstants.CsrfHeader;
        });

        services.AddAuthorization(options =>
        {
            AddReviewedAccountPolicy(
                options,
                AuthenticationConstants.UserReadPolicy,
                RelistenScopes.UserRead,
                IdentitySessionCapabilities.AccountProfileRead
            );
            AddReviewedAccountPolicy(
                options,
                AuthenticationConstants.LibraryAccessPolicy,
                new ReviewedAccountAccessRule(
                    RelistenScopes.LibraryRead,
                    IdentitySessionCapabilities.LibraryRead
                ),
                new ReviewedAccountAccessRule(
                    RelistenScopes.LibraryWrite,
                    IdentitySessionCapabilities.FavoriteMutation
                )
            );
            AddPolicy(
                options,
                AuthenticationConstants.AccountManagePolicy,
                RelistenScopes.AccountManage
            );
            // Native clients keep account.manage; a web session gets only these two
            // account-management capabilities, never connected clients or Sonos.
            AddReviewedAccountPolicy(
                options,
                AuthenticationConstants.UsernameChangePolicy,
                RelistenScopes.AccountManage,
                IdentitySessionCapabilities.UsernameChange
            );
            AddReviewedAccountPolicy(
                options,
                AuthenticationConstants.AccountDeletionPolicy,
                RelistenScopes.AccountManage,
                IdentitySessionCapabilities.AccountDeletion
            );
            AddWebPolicy(
                options,
                AuthenticationConstants.BrowserProfileReadPolicy,
                IdentitySessionCapabilities.AccountProfileRead
            );
        });

        services.AddScoped<CurrentAccountContext>();
        services.AddSingleton<SessionCredentialCodec>();
        services.AddScoped<IdentitySessionLifecycle>();
        services.AddSingleton<SessionCookieManager>();
        services.AddScoped<AuthSsoSignInService>();
        services.AddSingleton<
            IAntiforgeryAdditionalDataProvider,
            WebSessionAntiforgeryAdditionalDataProvider
        >();
        services.AddScoped<NativeSessionAuthenticator>();
        services.AddScoped<IAuthorizationHandler, NativeSessionAuthorizationHandler>();
        services.AddScoped<IAuthorizationHandler, ReviewedAccountAccessAuthorizationHandler>();
        services.AddScoped<IAuthorizationHandler, WebCapabilityAuthorizationHandler>();
        services.AddSingleton<IAuthorizationHandler, ScopeAuthorizationHandler>();
        services.AddSingleton<
            IAuthorizationMiddlewareResultHandler,
            NativeSessionAuthorizationResultHandler
        >();
        services.AddScoped<AdvisoryLockService>();
        services.AddScoped<UsernamePolicy>();
        services.AddScoped<UsernameReservationService>();
        services.AddScoped<UsernameCommandService>();
        services.AddScoped<ExternalIdentityCompletionService>();
        services.AddScoped<NativePrincipalFactory>();
        services.AddScoped<McpConsent>();
        services.AddScoped<McpAccountAuthorization>();
        services.AddSingleton<WebBootstrapPrincipalFactory>();
        services.AddScoped<FavoriteMutationService>();
        services
            .AddHttpClient<RelistenUserService.Playlists.PlaylistTrackResolver>(client =>
                client.BaseAddress = new Uri(runtime.Options.CatalogBaseUrl.TrimEnd('/') + "/")
            )
            .ForCatalogV4();
        services.AddScoped<RelistenUserService.Playlists.PlaylistWriteService>();
        services.AddScoped<RelistenUserService.Playlists.PlaylistSharingService>();
        services.AddScoped<RelistenUserService.Playlists.PlaylistReadService>();
        services.AddScoped<RelistenUserService.Playlists.PublicPlaylistDirectory>();
        services.AddScoped<RelistenUserService.Playlists.PlaylistHttpFilter>();
        services.AddHostedService<RelistenUserService.Playlists.PlaylistCatalogIndexSweep>();
        services.AddScoped<PlayHistoryUploads>();
        services.AddScoped<PlayHistoryReads>();
        services.AddSingleton<PlayHistoryCursorProtector>();
        services.AddScoped<LibraryStateStore>();
        services.AddScoped<LibraryReadService>();
        services.AddSingleton<LibraryCursorProtector>();
        services.AddSingleton<AccountsDatabaseMigrator>();
        services.AddSingleton<WebClientApplicationInitializer>();
        return services;
    }

    private static OpenIddictClientRegistration WebClientRegistration(
        AccountsRuntimeConfiguration runtime,
        string registrationId,
        Uri callback
    ) =>
        new()
        {
            RegistrationId = registrationId,
            Issuer = runtime.Issuer,
            ClientId = AuthenticationConstants.WebClientId,
            ClientSecret = runtime.Options.WebClientSecret,
            ClientType = ClientTypes.Confidential,
            RedirectUri = callback,
            Scopes = { Scopes.OpenId, Scopes.Profile },
            CodeChallengeMethods = { CodeChallengeMethods.Sha256 },
            ResponseModes = { ResponseModes.Query },
        };

    private static void ConfigureClients(
        OpenIddictClientBuilder options,
        IHostEnvironment environment,
        AccountsRuntimeConfiguration runtime
    )
    {
        options.AllowAuthorizationCodeFlow().SetStateTokenLifetime(TimeSpan.FromMinutes(15));
        options.AddEventHandler<OpenIddictClientEvents.ProcessAuthenticationContext>(handler =>
            handler
                .AddFilter<OpenIddictClientHandlerFilters.RequireStateTokenPrincipal>()
                .AddFilter<OpenIddictClientHandlerFilters.RequireStateTokenValidated>()
                .SetOrder(
                    OpenIddictClientHandlers
                        .ResolveClientRegistrationFromStateToken
                        .Descriptor
                        .Order - 500
                )
                .UseInlineHandler(context =>
                {
                    var registrationId = context.StateTokenPrincipal!.GetClaim(
                        Claims.Private.RegistrationId
                    );
                    // Retired registrations are intentionally absent. Reject their validated
                    // state before OpenIddict's missing-registration lookup throws.
                    if (
                        registrationId?.StartsWith(
                            "relisten-web-preview-pr-",
                            StringComparison.Ordinal
                        ) == true
                        && !runtime.BrowserOrigins.Current.Previews.Any(preview =>
                            preview.RegistrationId == registrationId
                        )
                    )
                    {
                        context.Reject(
                            Errors.InvalidRequest,
                            "This preview login has retired. Start a new login."
                        );
                    }
                    return ValueTask.CompletedTask;
                })
        );
        if (environment.IsDevelopment() && OperatingSystem.IsMacOS())
        {
            // Preview/tunnel authentication must remain safe to run on macOS. Reuse the
            // checkout-local raw keys instead of importing PKCS#12 into the login Keychain.
            options
                .AddSigningKey(DevelopmentOpenIddictRsaKeyStore.LoadSigningKey(environment))
                .AddEncryptionKey(DevelopmentOpenIddictRsaKeyStore.LoadEncryptionKey(environment));
        }
        else if (environment.IsDevelopment())
        {
            options
                .AddSigningCertificate(
                    DevelopmentOpenIddictCertificateStore.LoadSigningCertificate(environment)
                )
                .AddEncryptionCertificate(
                    DevelopmentOpenIddictCertificateStore.LoadEncryptionCertificate(environment)
                );
        }
        else
        {
            options
                .AddSigningCertificates(
                    LoadCertificateSet(
                        runtime.Options.SigningCertificatePath,
                        runtime.Options.SigningCertificatePassword,
                        runtime.Options.PreviousSigningCertificatePath,
                        runtime.Options.PreviousSigningCertificatePassword,
                        "signing"
                    )
                )
                .AddEncryptionCertificates(
                    LoadCertificateSet(
                        runtime.Options.EncryptionCertificatePath,
                        runtime.Options.EncryptionCertificatePassword,
                        runtime.Options.PreviousEncryptionCertificatePath,
                        runtime.Options.PreviousEncryptionCertificatePassword,
                        "encryption"
                    )
                );
        }

        options.AddRegistration(
            WebClientRegistration(
                runtime,
                AuthenticationConstants.CanonicalWebRegistration,
                new Uri(AuthenticationConstants.CanonicalWebCallback)
            )
        );
        options.AddRegistration(
            WebClientRegistration(
                runtime,
                AuthenticationConstants.LocalWebRegistration,
                new Uri(AuthenticationConstants.LocalWebCallback)
            )
        );
        // Like the local client, always registered: RegistrationId only resolves it
        // while Accounts:WebOrigins includes the staging origin.
        options.AddRegistration(
            WebClientRegistration(
                runtime,
                AuthenticationConstants.StagingWebRegistration,
                new Uri(AuthenticationConstants.StagingWebCallback)
            )
        );

        options.UseAspNetCore().EnableRedirectionEndpointPassthrough();
        var systemNetHttp = options.UseSystemNetHttp();
        if (
            environment.IsDevelopment()
            && !string.IsNullOrWhiteSpace(runtime.Options.DevelopmentCertificateAuthorityPath)
        )
        {
            var trust = new DevelopmentBackchannelCertificateTrust(
                runtime.Issuer,
                runtime.Options.DevelopmentCertificateAuthorityPath
            );
            systemNetHttp.ConfigureHttpClientHandler(
                (registration, handler) =>
                {
                    if (registration.ClientId == AuthenticationConstants.WebClientId)
                    {
                        handler.ServerCertificateCustomValidationCallback = trust.Validate;
                    }
                }
            );
        }

        if (runtime.Options.EnableExternalProviders)
        {
            var providers = options.UseWebProviders();
            if (runtime.Options.Google.Enabled)
            {
                providers.AddGoogle(google =>
                    google
                        .SetClientId(runtime.Options.Google.ClientId)
                        .SetClientSecret(runtime.Options.Google.ClientSecret)
                        .SetRegistrationId(AuthenticationConstants.GoogleProvider)
                        .SetRedirectUri(AuthenticationConstants.GoogleCallbackPath)
                        .AddScopes(Scopes.Email, Scopes.Profile)
                );
            }

            if (runtime.Options.Apple.Enabled)
            {
                providers.AddApple(apple =>
                    apple
                        .SetClientId(runtime.Options.Apple.ClientId)
                        .SetTeamId(runtime.Options.Apple.TeamId)
                        .SetSigningKey(AppleSigningKey.Load(runtime.Options.Apple))
                        .SetRegistrationId(AuthenticationConstants.AppleProvider)
                        .SetRedirectUri(AuthenticationConstants.AppleCallbackPath)
                        .AddScopes(Scopes.Email)
                );
            }
        }
    }

    private static void ConfigureServer(
        OpenIddictServerBuilder options,
        IHostEnvironment environment,
        AccountsRuntimeConfiguration runtime
    )
    {
        options
            .SetIssuer(runtime.Issuer)
            .SetAuthorizationEndpointUris("/connect/authorize")
            // OpenIddict accepts every registered URI, while discovery advertises the first.
            // Register the common trailing-slash spelling so replay protection can treat both
            // spellings as the same security boundary.
            .SetTokenEndpointUris("/connect/token", "/connect/token/")
            .AllowAuthorizationCodeFlow()
            .AllowRefreshTokenFlow()
            .RequireProofKeyForCodeExchange()
            .UseReferenceRefreshTokens()
            .SetAccessTokenLifetime(TimeSpan.FromMinutes(10))
            .SetRefreshTokenLifetime(AuthenticationConstants.NativeSessionInactivityLimit)
            // Allow a duplicate to pass protocol validation. Only the original response
            // may be returned, and only within the shorter application retry window.
            .SetRefreshTokenReuseLeeway(RefreshRetry.Window + TimeSpan.FromSeconds(10))
            .RegisterScopes(
                Scopes.OpenId,
                Scopes.Profile,
                Scopes.OfflineAccess,
                RelistenScopes.UserRead,
                RelistenScopes.LibraryRead,
                RelistenScopes.LibraryWrite,
                RelistenScopes.AccountManage
            );
        options.Configure(server =>
        {
            server.CodeChallengeMethods.Clear();
            server.CodeChallengeMethods.Add(CodeChallengeMethods.Sha256);
        });

        if (environment.IsDevelopment())
        {
            if (OperatingSystem.IsMacOS())
            {
                // .NET does not support EphemeralKeySet for PKCS#12 on macOS.
                // Raw checkout-local RSA keys avoid certificate and Keychain APIs entirely.
                options
                    .AddSigningKey(DevelopmentOpenIddictRsaKeyStore.LoadSigningKey(environment))
                    .AddEncryptionKey(
                        DevelopmentOpenIddictRsaKeyStore.LoadEncryptionKey(environment)
                    );
            }
            else
            {
                options
                    .AddSigningCertificate(
                        DevelopmentOpenIddictCertificateStore.LoadSigningCertificate(environment)
                    )
                    .AddEncryptionCertificate(
                        DevelopmentOpenIddictCertificateStore.LoadEncryptionCertificate(environment)
                    );
            }
        }
        else
        {
            options
                .AddSigningCertificates(
                    LoadCertificateSet(
                        runtime.Options.SigningCertificatePath,
                        runtime.Options.SigningCertificatePassword,
                        runtime.Options.PreviousSigningCertificatePath,
                        runtime.Options.PreviousSigningCertificatePassword,
                        "signing"
                    )
                )
                .AddEncryptionCertificates(
                    LoadCertificateSet(
                        runtime.Options.EncryptionCertificatePath,
                        runtime.Options.EncryptionCertificatePassword,
                        runtime.Options.PreviousEncryptionCertificatePath,
                        runtime.Options.PreviousEncryptionCertificatePassword,
                        "encryption"
                    )
                );
        }

        options
            .UseAspNetCore()
            .EnableAuthorizationEndpointPassthrough()
            .EnableTokenEndpointPassthrough();
    }

    private static X509Certificate2 LoadCertificate(string? path, string? password, string purpose)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException($"A production {purpose} certificate is required.");
        }

        return X509CertificateLoader.LoadPkcs12FromFile(path, password);
    }

    private static X509Certificate2[] LoadCertificateSet(
        string? currentPath,
        string? currentPassword,
        string? previousPath,
        string? previousPassword,
        string purpose
    )
    {
        var current = LoadCertificate(currentPath, currentPassword, purpose);
        if (string.IsNullOrWhiteSpace(previousPath))
        {
            if (!string.IsNullOrEmpty(previousPassword))
            {
                throw new InvalidOperationException(
                    $"The previous {purpose} certificate password requires a certificate path."
                );
            }

            return [current];
        }

        // Keep the current certificate first so Data Protection wraps new keys with it. For
        // OpenIddict, the current certificate must also expire after the previous certificate:
        // OpenIddict selects the valid X.509 credential with the furthest expiration date.
        // Both private keys stay loaded during overlap so old keys and tokens remain usable.
        return [current, LoadCertificate(previousPath, previousPassword, $"previous {purpose}")];
    }

    private static void AddPolicy(AuthorizationOptions options, string name, string? scope = null)
    {
        options.AddPolicy(
            name,
            policy =>
            {
                policy.AuthenticationSchemes.Add(
                    OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme
                );
                policy.RequireAuthenticatedUser();
                policy.AddRequirements(new NativeSessionRequirement());
                if (scope is not null)
                {
                    policy.AddRequirements(new ScopeRequirement(scope));
                }
            }
        );
    }

    private static void AddWebPolicy(
        AuthorizationOptions options,
        string name,
        IdentitySessionCapabilities capability
    )
    {
        options.AddPolicy(
            name,
            policy =>
            {
                policy.AuthenticationSchemes.Add(AuthenticationConstants.WebSessionScheme);
                policy.RequireAuthenticatedUser();
                policy.AddRequirements(new WebCapabilityRequirement(capability));
            }
        );
    }

    private static void AddReviewedAccountPolicy(
        AuthorizationOptions options,
        string name,
        string nativeScope,
        IdentitySessionCapabilities webCapability
    )
    {
        AddReviewedAccountPolicy(
            options,
            name,
            new ReviewedAccountAccessRule(nativeScope, webCapability)
        );
    }

    private static void AddReviewedAccountPolicy(
        AuthorizationOptions options,
        string name,
        ReviewedAccountAccessRule defaultRule,
        ReviewedAccountAccessRule? mutationRule = null
    )
    {
        options.AddPolicy(
            name,
            policy =>
            {
                policy.AuthenticationSchemes.Add(AuthenticationConstants.AccountCredentialScheme);
                policy.RequireAuthenticatedUser();
                policy.AddRequirements(
                    new ReviewedAccountAccessRequirement(defaultRule, mutationRule)
                );
            }
        );
    }
}
