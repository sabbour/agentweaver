using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Agentweaver.Environment.Migrations
{
    /// <inheritdoc />
    public partial class GuardPlatformPolicyFreezeCommitTransition : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                CREATE FUNCTION environment.guard_platform_policy_freeze_commit_transition()
                RETURNS trigger
                LANGUAGE plpgsql
                SET search_path = pg_catalog, pg_temp
                AS $function$
                DECLARE
                    v_owner text;
                BEGIN
                    IF NEW.state = 'Committed' THEN
                        SELECT r.rolname INTO v_owner
                        FROM pg_catalog.pg_class c
                        JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                        JOIN pg_catalog.pg_roles r ON r.oid = c.relowner
                        WHERE n.nspname = TG_TABLE_SCHEMA AND c.relname = TG_TABLE_NAME;
                        IF NOT pg_catalog.pg_has_role(current_user, v_owner, 'MEMBER') THEN
                            RAISE EXCEPTION 'direct Platform Policy freeze commit transitions are forbidden'
                                USING ERRCODE = '42501';
                        END IF;
                    END IF;
                    RETURN NEW;
                END;
                $function$;

                REVOKE ALL ON FUNCTION environment.guard_platform_policy_freeze_commit_transition() FROM PUBLIC;

                CREATE TRIGGER platform_policy_freezes_guard_commit_transition
                BEFORE UPDATE ON environment.platform_policy_freezes
                FOR EACH ROW EXECUTE FUNCTION environment.guard_platform_policy_freeze_commit_transition();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                DROP TRIGGER IF EXISTS platform_policy_freezes_guard_commit_transition ON environment.platform_policy_freezes;
                DROP FUNCTION IF EXISTS environment.guard_platform_policy_freeze_commit_transition();
                """);
        }
    }
}
