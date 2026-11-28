using Microsoft.EntityFrameworkCore;
using Radar.Infrastructure;

namespace Radar.Loader;

/// <summary>
/// The read-only login of the public API. Created by the Loader after migrating, because the Loader is the
/// only component that connects as the database owner. Idempotent: safe on every load.
/// <para>
/// On RDS the role is granted <c>rds_iam</c>, so it signs in with an IAM token and has no password at all.
/// Elsewhere (local Docker, tests) that role does not exist and the grant is skipped.
/// </para>
/// </summary>
public static class DatabaseRoles
{
    public static Task EnsureAsync(RadarDbContext db, CancellationToken ct) =>
        db.Database.ExecuteSqlRawAsync($"""
            DO $$
            BEGIN
              IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = '{Database.ApiRole}') THEN
                CREATE ROLE {Database.ApiRole} LOGIN;
              END IF;
              IF EXISTS (SELECT FROM pg_roles WHERE rolname = 'rds_iam') THEN
                GRANT rds_iam TO {Database.ApiRole};
              END IF;
              EXECUTE format('GRANT CONNECT ON DATABASE %I TO {Database.ApiRole}', current_database());
            END $$;
            GRANT USAGE ON SCHEMA public TO {Database.ApiRole};
            GRANT SELECT ON ALL TABLES IN SCHEMA public TO {Database.ApiRole};
            ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT SELECT ON TABLES TO {Database.ApiRole};
            """, ct);
}
