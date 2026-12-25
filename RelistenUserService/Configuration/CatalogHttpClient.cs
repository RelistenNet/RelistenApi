namespace RelistenUserService.Configuration;

internal static class CatalogHttpClient
{
    // Only the dedicated v4 clients use this. Internal search has its own credential.
    public static IHttpClientBuilder ForCatalogV4(this IHttpClientBuilder builder) =>
        builder
            .ConfigureHttpClient(
                (services, client) =>
                {
                    var key = services.GetRequiredService<IConfiguration>()[
                        "Accounts:CatalogClientKey"
                    ];
                    if (!string.IsNullOrWhiteSpace(key))
                    {
                        client.DefaultRequestHeaders.Add("X-Relisten-Client-Key", key);
                    }
                }
            )
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() =>
                new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }
            );
}
