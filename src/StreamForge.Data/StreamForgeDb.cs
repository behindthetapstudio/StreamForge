using Azure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace StreamForge.Data;

// Episode 7: one DbContext, two homes. SQLite on your laptop, Cosmos DB (free tier) in Azure.
public class StreamForgeDb(DbContextOptions<StreamForgeDb> options) : DbContext(options)
{
    public DbSet<Video> Videos => Set<Video>();
    public DbSet<Comment> Comments => Set<Comment>();
    public DbSet<LiveChannel> LiveChannels => Set<LiveChannel>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        if (Database.IsCosmos())
        {
            // Each type gets its own container, partitioned by the value we always look things up by.
            b.Entity<Video>().ToContainer("videos").HasPartitionKey(v => v.Id).HasNoDiscriminator();
            b.Entity<Comment>().ToContainer("comments").HasPartitionKey(c => c.VideoId).HasNoDiscriminator();
            b.Entity<LiveChannel>().ToContainer("live").HasPartitionKey(l => l.Id).HasNoDiscriminator();
        }
        else
        {
            b.Entity<Comment>().HasIndex(c => c.VideoId);
            // SQLite can't ORDER BY DateTimeOffset; store it as ticks locally.
            b.Entity<Video>().Property(v => v.CreatedAt).HasConversion(v => v.UtcTicks, t => new DateTimeOffset(t, TimeSpan.Zero));
            b.Entity<Comment>().Property(c => c.CreatedAt).HasConversion(v => v.UtcTicks, t => new DateTimeOffset(t, TimeSpan.Zero));
        }
    }
}

public static class DataSetup
{
    /// <summary>Cosmos:Endpoint set → Cosmos DB with managed identity. Otherwise SQLite (ConnectionStrings:Videos).</summary>
    public static IServiceCollection AddStreamForgeData(this IServiceCollection services, IConfiguration config)
    {
        var endpoint = config["Cosmos:Endpoint"];
        if (!string.IsNullOrEmpty(endpoint))
        {
            // One credential for the app's lifetime. A new one per DbContext makes EF build a new internal
            // service provider every request; after 20 it throws ManyServiceProvidersCreatedWarning.
            var credential = new DefaultAzureCredential();
            services.AddDbContext<StreamForgeDb>(o => o.UseCosmos(endpoint, credential, config["Cosmos:Database"] ?? "streamforge"));
        }
        else
            services.AddDbContext<StreamForgeDb>(o => o.UseSqlite(config.GetConnectionString("Videos") ?? "Data Source=streamforge.db"));
        return services;
    }

    /// <summary>Creates the local SQLite database on first start. In Azure, Bicep creates the Cosmos containers:
    /// a managed identity may read and write data, but not create databases (that's a control-plane job).</summary>
    public static async Task EnsureStreamForgeDbAsync(this IServiceProvider sp)
    {
        using var scope = sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StreamForgeDb>();
        if (!db.Database.IsCosmos()) await db.Database.EnsureCreatedAsync();
    }
}
