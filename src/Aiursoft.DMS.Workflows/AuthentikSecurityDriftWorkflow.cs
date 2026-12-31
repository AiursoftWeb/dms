using System.Globalization;
using System.Text;
using Aiursoft.DMS.Contracts;
using Aiursoft.DMS.Workflows.Operations;

namespace Aiursoft.DMS.Workflows;

internal sealed class AuthentikAuditSecurityDriftWorkflow(
    AgentEnvironment agent,
    Func<DateTimeOffset>? utcNow = null)
    : MachineWorkflow<EmptyInput, AuthentikSecurityDriftSnapshot>(MachineWorkflows.AuthentikAuditSecurityDrift, new EmptyInput())
{
    private const string PostgresReadOnlyBootstrap = """
        set -eu
        command -v psql >/dev/null 2>&1 || { echo "psql client not found in container" >&2; exit 127; }
        u="${POSTGRES_USER:-postgres}"
        p=""
        if [ -n "${POSTGRES_PASSWORD_FILE:-}" ] && [ -r "$POSTGRES_PASSWORD_FILE" ]; then
            p=$(tr -d '\r\n' < "$POSTGRES_PASSWORD_FILE")
        elif [ -n "${POSTGRES_PASSWORD:-}" ]; then
            p="$POSTGRES_PASSWORD"
        fi
        db="${1:-${POSTGRES_DB:-$u}}"
        export PGPASSWORD="$p"
        export PGCONNECT_TIMEOUT=10
        export PGAPPNAME="Aiursoft DMS Authentik Drift Audit"
        exec psql --no-psqlrc --no-password --quiet --csv --set=ON_ERROR_STOP=1 --set=VERBOSITY=sqlstate --username="$u" --dbname="$db" --file=-
        """;

    internal const string DriftAuditSql = """
        BEGIN TRANSACTION READ ONLY;
        SET LOCAL statement_timeout = '10000';
        SELECT 'SUPERUSER_GROUP' AS kind, name AS col1, is_superuser::text AS col2, '' AS col3, '' AS col4
        FROM authentik_core_group
        WHERE is_superuser = true
        UNION ALL
        SELECT 'PRIV_GROUP_MEMBER', g.name, u.username, u.is_active::text, ''
        FROM authentik_core_group g
        JOIN authentik_core_user_groups ug ON ug.group_id = g.group_uuid
        JOIN authentik_core_user u ON u.id = ug.user_id
        WHERE g.is_superuser = true OR g.name IN ('root', 'authentik Admins', 'leadership')
        UNION ALL
        SELECT 'AKADMIN', username, is_active::text, '', ''
        FROM authentik_core_user
        WHERE username = 'akadmin'
        UNION ALL
        SELECT 'DIRECT_ROLE_USER', r.name, u.username, u.is_active::text, ''
        FROM authentik_rbac_role r
        JOIN authentik_core_user_roles ur ON ur.role_id = r.uuid
        JOIN authentik_core_user u ON u.id = ur.user_id
        WHERE r.name NOT LIKE 'ak-%'
        UNION ALL
        SELECT 'RO_WEBHOOK_PERM', r.name, COUNT(rmp.id)::text, '', ''
        FROM authentik_rbac_role r
        LEFT JOIN guardian_rolemodelpermission rmp ON rmp.role_id = r.uuid
          AND rmp.permission_id IN (SELECT id FROM auth_permission WHERE codename = 'view_notificationwebhookmapping')
        WHERE r.name = 'authentik Read-only'
        GROUP BY r.name
        UNION ALL
        SELECT 'ALERT_RULE', r.name, r.severity, pbm.policy_engine_mode, ''
        FROM authentik_events_notificationrule r
        JOIN authentik_policies_policybindingmodel pbm ON pbm.pbm_uuid = r.policybindingmodel_ptr_id
        WHERE r.name LIKE 'aiursoft-security-%'
        UNION ALL
        SELECT 'ALERT_TRANSPORT', r.name, COALESCE(t.webhook_url, ''), t.mode, ''
        FROM authentik_events_notificationrule r
        JOIN authentik_events_notificationrule_transports rt ON rt.notificationrule_id = r.policybindingmodel_ptr_id
        JOIN authentik_events_notificationtransport t ON t.uuid = rt.notificationtransport_id
        WHERE r.name LIKE 'aiursoft-security-%'
        UNION ALL
        SELECT 'ALERT_BINDING', r.name, COALESCE(p.name, '(unnamed)'), pb.enabled::text, pb.negate::text
        FROM authentik_events_notificationrule r
        JOIN authentik_policies_policybinding pb ON pb.target_id = r.policybindingmodel_ptr_id
        LEFT JOIN authentik_policies_policy p ON p.policy_uuid = pb.policy_id
        WHERE r.name LIKE 'aiursoft-security-%'
        UNION ALL
        SELECT 'APP_GUARD', a.slug, a.name, COUNT(pb.policy_binding_uuid)::text, ''
        FROM authentik_core_application a
        LEFT JOIN authentik_policies_policybinding pb ON pb.target_id = a.policybindingmodel_ptr_id AND pb.enabled = true
        GROUP BY a.slug, a.name
        ORDER BY kind, col1, col2, col3;
        COMMIT;
        """;

    public override async Task<AuthentikSecurityDriftSnapshot> ExecuteAsync(MachineWorkflowContext context, EmptyInput value, CancellationToken token)
    {
        var now = (utcNow ?? (() => DateTimeOffset.UtcNow))();
        var host = OperationOutput.Host(agent);

        var ps = await host.RunAsync(new NativeCommand(
            "docker",
            DockerOperations.Arguments("ps", "--no-trunc", "--filter", "status=running", "--format", "{{.ID}}\t{{.Names}}\t{{.Image}}"),
            20), token);
        if (ps.ExitCode != 0)
        {
            await context.TraceAsync("Docker daemon is unavailable on this machine; skipping Authentik security drift audit.");
            return EmptySnapshot(now);
        }

        var containerId = FindAuthentikPostgresContainerId(ps.Output);
        if (containerId == null)
        {
            await context.TraceAsync("No running Authentik PostgreSQL container found on this machine; skipping Authentik security drift audit.");
            return EmptySnapshot(now);
        }

        var stdin = "SELECT pg_catalog.convert_from(pg_catalog.decode('"
            + Convert.ToHexString(Encoding.UTF8.GetBytes(DriftAuditSql))
            + "','hex'),'UTF8') \\gexec\n";
        var query = await host.RunAsync(new NativeCommand(
            "docker",
            DockerOperations.Arguments("exec", "--interactive", containerId, "sh", "-c", PostgresReadOnlyBootstrap, "dms-ak-drift", "authentik"),
            30,
            stdin), token);

        if (query.ExitCode != 0)
            throw new IOException($"Authentik security drift SQL query failed with exit code {query.ExitCode}; server text withheld.");

        var snapshot = ParseSnapshot(query.Output, now);
        await context.TraceAsync(
            $"Audited Authentik security posture: {snapshot.SuperuserGroups.Count} superuser groups, "
            + $"{snapshot.PrivilegedGroupMembers.Count} privileged group memberships, "
            + $"{snapshot.DirectRoleUsers.Count} direct role assignments, "
            + $"{snapshot.AlertRules.Count} security alert rules, "
            + $"{snapshot.Applications.Count} applications.");
        return snapshot;
    }

    internal static string? FindAuthentikPostgresContainerId(string dockerPsOutput)
    {
        foreach (var rawLine in dockerPsOutput.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = rawLine.Split('\t');
            if (parts.Length < 3) continue;
            var id = parts[0].Trim();
            var name = parts[1].Trim();
            var image = parts[2].Trim();
            if (name.Contains("authentik_postgresql", StringComparison.OrdinalIgnoreCase) &&
                image.Contains("postgres", StringComparison.OrdinalIgnoreCase) &&
                id.Length >= 12)
            {
                return id;
            }
        }
        return null;
    }

    internal static AuthentikSecurityDriftSnapshot ParseSnapshot(string csvOutput, DateTimeOffset observedAtUtc)
    {
        var rows = ParseCsvRows(csvOutput);
        var superuserGroups = new List<string>();
        var privMembers = new List<AuthentikGroupMemberEntry>();
        bool? akadminActive = null;
        var directRoles = new List<AuthentikDirectRoleUserEntry>();
        var roWebhookPermCount = 0;
        var ruleMeta = new Dictionary<string, (string Severity, string Mode)>(StringComparer.Ordinal);
        var ruleTransports = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var ruleBindings = new Dictionary<string, List<AuthentikAlertBindingEntry>>(StringComparer.Ordinal);
        var apps = new List<AuthentikApplicationGuardEntry>();

        foreach (var cols in rows)
        {
            if (cols.Length < 5) continue;
            var kind = cols[0];
            if (string.Equals(kind, "kind", StringComparison.OrdinalIgnoreCase)) continue;

            var c1 = cols[1];
            var c2 = cols[2];
            var c3 = cols[3];
            var c4 = cols[4];

            switch (kind)
            {
                case "SUPERUSER_GROUP":
                    superuserGroups.Add(c1);
                    break;
                case "PRIV_GROUP_MEMBER":
                    privMembers.Add(new AuthentikGroupMemberEntry(c1, c2, ParsePgBool(c3)));
                    break;
                case "AKADMIN":
                    akadminActive = ParsePgBool(c2);
                    break;
                case "DIRECT_ROLE_USER":
                    directRoles.Add(new AuthentikDirectRoleUserEntry(c1, c2, ParsePgBool(c3)));
                    break;
                case "RO_WEBHOOK_PERM":
                    roWebhookPermCount = int.TryParse(c2, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cnt) ? cnt : 0;
                    break;
                case "ALERT_RULE":
                    ruleMeta[c1] = (c2, c3);
                    break;
                case "ALERT_TRANSPORT":
                    if (!ruleTransports.TryGetValue(c1, out var urls))
                    {
                        urls = [];
                        ruleTransports[c1] = urls;
                    }
                    if (!string.IsNullOrWhiteSpace(c2) && !urls.Contains(c2, StringComparer.Ordinal))
                        urls.Add(c2);
                    break;
                case "ALERT_BINDING":
                    if (!ruleBindings.TryGetValue(c1, out var bindings))
                    {
                        bindings = [];
                        ruleBindings[c1] = bindings;
                    }
                    bindings.Add(new AuthentikAlertBindingEntry(c2, ParsePgBool(c3), ParsePgBool(c4)));
                    break;
                case "APP_GUARD":
                    var bindingCount = int.TryParse(c3, NumberStyles.Integer, CultureInfo.InvariantCulture, out var appCnt) ? appCnt : 0;
                    apps.Add(new AuthentikApplicationGuardEntry(c1, c2, bindingCount));
                    break;
            }
        }

        var alertRules = ruleMeta
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new AuthentikAlertRuleEntry(
                kv.Key,
                kv.Value.Severity,
                kv.Value.Mode,
                ruleTransports.TryGetValue(kv.Key, out var u) ? u : [],
                ruleBindings.TryGetValue(kv.Key, out var b) ? b : []))
            .ToArray();

        return new AuthentikSecurityDriftSnapshot(
            HasAuthentikDatabase: true,
            ObservedAtUtc: observedAtUtc,
            SuperuserGroups: superuserGroups,
            PrivilegedGroupMembers: privMembers,
            AkadminActive: akadminActive,
            DirectRoleUsers: directRoles,
            ReadOnlyWebhookPermCount: roWebhookPermCount,
            AlertRules: alertRules,
            Applications: apps);
    }

    private static bool ParsePgBool(string value) =>
        value.Equals("t", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("true", StringComparison.OrdinalIgnoreCase);

    internal static List<string[]> ParseCsvRows(string csv)
    {
        var normalized = csv.Replace("\r\n", "\n");
        var rows = new List<string[]>();
        var fields = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < normalized.Length; i++)
        {
            var ch = normalized[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < normalized.Length && normalized[i + 1] == '"')
                    {
                        current.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    current.Append(ch);
                }
            }
            else if (ch == '"')
            {
                inQuotes = true;
            }
            else if (ch == ',')
            {
                fields.Add(current.ToString());
                current.Clear();
            }
            else if (ch == '\n')
            {
                if (fields.Count > 0 || current.Length > 0)
                {
                    fields.Add(current.ToString());
                    rows.Add(fields.ToArray());
                    fields.Clear();
                    current.Clear();
                }
            }
            else
            {
                current.Append(ch);
            }
        }

        if (inQuotes)
            throw new InvalidDataException("Authentik drift SQL returned an incomplete CSV record.");
        if (fields.Count > 0 || current.Length > 0)
        {
            fields.Add(current.ToString());
            rows.Add(fields.ToArray());
        }

        return rows;
    }

    private static AuthentikSecurityDriftSnapshot EmptySnapshot(DateTimeOffset now) =>
        new(false, now, [], [], null, [], 0, [], []);
}
