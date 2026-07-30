using Azure.Storage.Blobs;
using ImageManager.Application;
using ImageManager.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace ImageManager.Infrastructure;

// Composition root for the Infrastructure layer: binds options and registers the concrete
// adapters behind their Application-layer ports. This is the only Infrastructure type the Web
// project needs to reference.
public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<GoogleDriveOptions>(configuration.GetSection(GoogleDriveOptions.Section));
        services.Configure<AzureStorageOptions>(configuration.GetSection(AzureStorageOptions.Section));
        services.Configure<AzureSearchOptions>(configuration.GetSection(AzureSearchOptions.Section));
        services.Configure<GitHubOptions>(configuration.GetSection(GitHubOptions.Section));

        services.AddSingleton(sp =>
        {
            var connectionString = sp.GetRequiredService<IOptions<AzureStorageOptions>>().Value.ConnectionString;
            if (string.IsNullOrWhiteSpace(connectionString))
                throw new InvalidOperationException(
                    "AzureStorage:ConnectionString is not set. Add it via User Secrets.");
            return new BlobServiceClient(connectionString);
        });

        services.AddHttpClient();
        services.AddSingleton<IDriveScanner, GoogleDriveScanner>();
        services.AddSingleton<IBlobSyncService, AzureBlobSyncService>();
        services.AddSingleton<IMetadataStore, JsonBlobMetadataStore>();
        services.AddSingleton<IDriveUploader, DriveUploader>();
        services.AddSingleton<IGoogleUserTokens, GoogleUserTokenStore>();
        services.AddSingleton<IDocxTextExtractor, OpenXmlDocxTextExtractor>();
        services.AddSingleton<IDocxMarkdownConverter, OpenXmlDocxMarkdownConverter>();
        services.AddSingleton<IGitPublisher, GitHubApiPublisher>();
        services.AddSingleton<ISearchIndex, AzureSearchIndex>();
        services.AddSingleton<ISearchQuery, AzureSearchQuery>();
        services.AddSingleton<INoteStore, BlobNoteStore>();
        services.AddSingleton<INoteSearchIndex, AzureNoteSearchIndex>();
        services.AddSingleton<INoteSearchQuery, AzureNoteSearchQuery>();

        // Todos live in SQL via EF Core. Only wire the real repository when a connection string is
        // present, so the app still boots locally (and the MCP) without SQL configured.
        var todoConnection = configuration["Todos:SqlConnectionString"];
        if (!string.IsNullOrWhiteSpace(todoConnection))
        {
            services.AddDbContext<BooksDbContext>(options => options.UseSqlServer(todoConnection));
            services.AddScoped<ITodoRepository, EfTodoRepository>();
        }
        else
        {
            services.AddScoped<ITodoRepository, UnconfiguredTodoRepository>();
        }

        return services;
    }
}
