
using LiveStudio.Application.Abstractions;
using LiveStudio.Infrastructure.Persistence;
using LiveStudio.Infrastructure.YouTube;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.DataProtection;
using System.IO;

namespace LiveStudio.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        // SQLite Database
        var connectionString =
            configuration.GetConnectionString("LiveStudio")
            ?? configuration.GetConnectionString("DefaultConnection")
            ?? "Data Source=livestudio.db";

        services.AddDbContext<LiveStudioDbContext>(options =>
        {
            options.UseSqlite(connectionString);
        });

        // Google OAuth HTTP Client
        services.AddHttpClient("GoogleOAuth", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        });

        // YouTube HTTP Client
        services.AddHttpClient("YouTube", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        });

        // Memory Cache
        services.AddMemoryCache();

        // Data Protection
        var keysPath = configuration["DataProtection:KeysPath"]
            ?? Path.Combine(
                AppContext.BaseDirectory,
                ".keys");

        Directory.CreateDirectory(keysPath);

        services.AddDataProtection()
            .SetApplicationName("LiveStudio")
            .PersistKeysToFileSystem(
                new DirectoryInfo(keysPath));

        // YouTube Services
        services.AddScoped<YouTubeLiveService>();

        services.AddScoped<IYouTubeLiveService>(
            sp => sp.GetRequiredService<YouTubeLiveService>());

        return services;
    }
}
