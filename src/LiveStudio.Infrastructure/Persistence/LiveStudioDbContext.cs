using LiveStudio.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace LiveStudio.Infrastructure.Persistence;

public sealed class LiveStudioDbContext(DbContextOptions<LiveStudioDbContext> options) : DbContext(options)
{
    public DbSet<YouTubeChannel> Channels => Set<YouTubeChannel>();
    public DbSet<LiveBroadcast> Broadcasts => Set<LiveBroadcast>();
    public DbSet<GoogleOAuthCredential> GoogleCredentials => Set<GoogleOAuthCredential>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<YouTubeChannel>(b =>
        {
            b.HasKey(x => x.Id);
            b.HasIndex(x => x.ChannelId).IsUnique();
            b.Property(x => x.ChannelId).HasMaxLength(128).IsRequired();
            b.Property(x => x.Title).HasMaxLength(256).IsRequired();
            b.Property(x => x.GoogleSubject).HasMaxLength(256).IsRequired();
        });
        modelBuilder.Entity<LiveBroadcast>(b =>
        {
            b.HasKey(x => x.Id);
            b.HasIndex(x => x.YouTubeBroadcastId);
            b.Property(x => x.Title).HasMaxLength(256).IsRequired();
            b.Property(x => x.Description).HasMaxLength(5000);
        });
        modelBuilder.Entity<GoogleOAuthCredential>(b =>
        {
            b.HasKey(x => x.Key);
            b.Property(x => x.Key).HasMaxLength(64);
            b.Property(x => x.ProtectedTokenPayload).IsRequired();
        });
    }
}
