namespace QMSofts.Identity;

/// <summary>
/// Idempotent SQL for schema added after the first release (Identity builds a new database from the model and has no
/// migration history). Each statement checks before it changes anything.
/// </summary>
public static class SchemaUpgrades
{
    public const string Sql = """
        CREATE TABLE IF NOT EXISTS identity."AuthorizationCodes" (
            "Id" uuid NOT NULL PRIMARY KEY,
            "CodeHash" character varying(100) NOT NULL,
            "UserId" uuid NOT NULL,
            "AppKey" character varying(50) NOT NULL,
            "RedirectUri" character varying(1000) NOT NULL,
            "CodeChallenge" character varying(100) NOT NULL,
            "SessionId" character varying(64) NULL,
            "CreatedAt" timestamp with time zone NOT NULL,
            "ExpiresAt" timestamp with time zone NOT NULL,
            "UsedAt" timestamp with time zone NULL
        );
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_AuthorizationCodes_CodeHash" ON identity."AuthorizationCodes" ("CodeHash");
        CREATE INDEX IF NOT EXISTS "IX_AuthorizationCodes_ExpiresAt" ON identity."AuthorizationCodes" ("ExpiresAt");
        ALTER TABLE identity."RefreshTokens" ADD COLUMN IF NOT EXISTS "SessionId" character varying(64) NULL;
        ALTER TABLE identity."RefreshTokens" ADD COLUMN IF NOT EXISTS "AppKey" character varying(50) NULL;
        ALTER TABLE identity."AppEntitlements" ALTER COLUMN "Role" TYPE character varying(500);
        """;
}
