using System.Text;

using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

using Npgsql;

using WayCargo.Identity.Contracts.V1;
using WayCargo.Identity.Domain;

namespace WayCargo.Identity.Infrastructure;

public sealed class IdentityStoreContext(DbContextOptions<IdentityStoreContext> options)
    : IdentityDbContext<UserAccount, IdentityRole<Guid>, Guid>(options)
{
    public const string Schema = "identity";

    // Stable IDs so that every environment seeds the same business roles.
    public static readonly IReadOnlyDictionary<BusinessRole, Guid> RoleIds = new Dictionary<BusinessRole, Guid>
    {
        [BusinessRole.Shipper] = Guid.Parse("0193a000-0000-7000-8000-000000000001"),
        [BusinessRole.Driver] = Guid.Parse("0193a000-0000-7000-8000-000000000002"),
        [BusinessRole.Administrator] = Guid.Parse("0193a000-0000-7000-8000-000000000003")
    };

    internal DbSet<RefreshSession> RefreshSessions => Set<RefreshSession>();

    public static void Configure(DbContextOptionsBuilder options, NpgsqlDataSource dataSource) =>
        options.UseNpgsql(dataSource, provider => provider.MigrationsHistoryTable("__ef_migrations", Schema));

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.HasDefaultSchema(Schema);

        builder.Entity<UserAccount>(user =>
        {
            user.ToTable("users", table =>
            {
                table.HasCheckConstraint("ck_users_version", "version > 0");
                table.HasCheckConstraint("ck_users_status", "status IN ('Active', 'Suspended')");
                table.HasCheckConstraint("ck_users_display_name", "length(btrim(display_name)) BETWEEN 1 AND 100");
                table.HasCheckConstraint("ck_users_suspension",
                    "(status = 'Suspended') = (suspended_at IS NOT NULL AND suspension_reason IS NOT NULL)");
            });
            user.Property(value => value.Email).IsRequired();
            user.Property(value => value.NormalizedEmail).IsRequired();
            user.Property(value => value.DisplayName).HasMaxLength(UserAccount.MaxDisplayNameLength).IsRequired();
            user.Property(value => value.PhoneNumber).HasMaxLength(UserAccount.MaxPhoneLength);
            user.Property(value => value.Status).HasConversion<string>().HasMaxLength(16);
            user.Property(value => value.Version).IsConcurrencyToken();
            user.Property(value => value.SuspensionReason).HasMaxLength(UserAccount.MaxReasonLength);
            user.HasIndex(value => value.NormalizedEmail).IsUnique();
        });

        builder.Entity<IdentityRole<Guid>>().ToTable("roles").HasData(RoleIds.Select(role => new IdentityRole<Guid>
        {
            Id = role.Value,
            Name = role.Key.ToString(),
            NormalizedName = role.Key.ToString().ToUpperInvariant(),
            ConcurrencyStamp = role.Value.ToString("D")
        }));
        builder.Entity<IdentityUserRole<Guid>>().ToTable("user_roles");
        builder.Entity<IdentityUserClaim<Guid>>().ToTable("user_claims");
        builder.Entity<IdentityUserLogin<Guid>>().ToTable("user_logins");
        builder.Entity<IdentityUserToken<Guid>>().ToTable("user_tokens");
        builder.Entity<IdentityRoleClaim<Guid>>().ToTable("role_claims");

        builder.Entity<RefreshSession>(session =>
        {
            session.ToTable("refresh_sessions", table =>
            {
                table.HasCheckConstraint("ck_refresh_sessions_expiry", "expires_at > created_at");
                table.HasCheckConstraint("ck_refresh_sessions_rotation", "(rotated_at IS NULL) = (replaced_by IS NULL)");
            });
            session.HasKey(value => value.Id);
            session.Property(value => value.Id).ValueGeneratedNever();
            session.Property(value => value.TokenHash).HasMaxLength(64).IsRequired();
            session.Property(value => value.RevokedReason).HasMaxLength(32);
            session.HasIndex(value => value.TokenHash).IsUnique();
            session.HasIndex(value => value.FamilyId);
            session.HasIndex(value => new { value.UserId, value.ExpiresAt });
            session.HasOne<UserAccount>().WithMany().HasForeignKey(value => value.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        ApplySnakeCase(builder);
    }

    private static void ApplySnakeCase(ModelBuilder builder)
    {
        foreach (var entity in builder.Model.GetEntityTypes())
        {
            string table = entity.GetTableName()!;
            foreach (var property in entity.GetProperties())
            {
                property.SetColumnName(Snake(property.Name));
            }

            foreach (var key in entity.GetKeys())
            {
                key.SetName(key.IsPrimaryKey() ? $"pk_{table}" : $"ak_{table}_{Columns(key.Properties)}");
            }

            foreach (var foreignKey in entity.GetForeignKeys())
            {
                foreignKey.SetConstraintName($"fk_{table}_{Columns(foreignKey.Properties)}");
            }

            foreach (var index in entity.GetIndexes())
            {
                index.SetDatabaseName($"{(index.IsUnique ? "ux" : "ix")}_{table}_{Columns(index.Properties)}");
            }
        }
    }

    private static string Columns(IEnumerable<Microsoft.EntityFrameworkCore.Metadata.IReadOnlyProperty> properties) =>
        string.Join('_', properties.Select(property => Snake(property.Name)));

    internal static string Snake(string name)
    {
        var builder = new StringBuilder(name.Length + 8);
        for (int index = 0; index < name.Length; index++)
        {
            char character = name[index];
            if (char.IsUpper(character) && index > 0 &&
                (char.IsLower(name[index - 1]) || (index + 1 < name.Length && char.IsLower(name[index + 1]))))
            {
                builder.Append('_');
            }

            builder.Append(char.ToLowerInvariant(character));
        }

        return builder.ToString();
    }
}

// Used only by `dotnet ef migrations add`; it never connects.
internal sealed class IdentityStoreContextFactory : IDesignTimeDbContextFactory<IdentityStoreContext>
{
    public IdentityStoreContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<IdentityStoreContext>()
            .UseNpgsql("Host=localhost;Database=waycargo_design",
                provider => provider.MigrationsHistoryTable("__ef_migrations", IdentityStoreContext.Schema));
        return new IdentityStoreContext(options.Options);
    }
}
