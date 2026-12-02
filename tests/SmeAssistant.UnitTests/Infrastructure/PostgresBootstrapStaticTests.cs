using System.Text.RegularExpressions;

namespace SmeAssistant.UnitTests.Infrastructure;

public sealed class PostgresBootstrapStaticTests
{
    private static string GetBootstrapScriptPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "backend", "SmeAssistant.sln")))
            {
                return Path.Combine(dir.FullName, "database", "scripts", "01_extensions_and_roles.sql");
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root.");
    }

    [Fact]
    public void Script_ContainsAllRequiredExtensionsIdempotently()
    {
        var scriptPath = GetBootstrapScriptPath();
        Assert.True(File.Exists(scriptPath), $"Missing script at {scriptPath}");

        var sql = File.ReadAllText(scriptPath);
        Assert.Matches(new Regex(@"CREATE\s+EXTENSION\s+IF\s+NOT\s+EXISTS\s+vector\s*;", RegexOptions.IgnoreCase), sql);
        Assert.Matches(new Regex(@"CREATE\s+EXTENSION\s+IF\s+NOT\s+EXISTS\s+pg_trgm\s*;", RegexOptions.IgnoreCase), sql);
        Assert.Matches(new Regex(@"CREATE\s+EXTENSION\s+IF\s+NOT\s+EXISTS\s+unaccent\s*;", RegexOptions.IgnoreCase), sql);
    }

    [Theory]
    [InlineData("app_rw_role")]
    [InlineData("analytics_view_owner")]
    [InlineData("ai_connector")]
    [InlineData("ai_ro_owner")]
    [InlineData("ai_ro_accountant")]
    [InlineData("ai_ro_warehouse")]
    [InlineData("ai_ro_sales")]
    public void Script_CreatesRoleIdempotentlyWithNonSuperuserAndNoBypassRls(string roleName)
    {
        var sql = File.ReadAllText(GetBootstrapScriptPath());

        Assert.Matches(new Regex($@"pg_roles\s+WHERE\s+rolname\s*=\s*'{roleName}'", RegexOptions.IgnoreCase), sql);
        Assert.Matches(new Regex($@"CREATE\s+ROLE\s+{roleName}\b[^\n;]*NOSUPERUSER[^\n;]*NOBYPASSRLS", RegexOptions.IgnoreCase), sql);
        Assert.Matches(new Regex($@"ALTER\s+ROLE\s+{roleName}\b[^\n;]*NOSUPERUSER[^\n;]*NOBYPASSRLS", RegexOptions.IgnoreCase), sql);
    }

    [Theory]
    [InlineData("ai_ro_owner")]
    [InlineData("ai_ro_accountant")]
    [InlineData("ai_ro_warehouse")]
    [InlineData("ai_ro_sales")]
    public void Script_GrantsReadOnlyRolesToAiConnectorAndDisablesLogin(string roRole)
    {
        var sql = File.ReadAllText(GetBootstrapScriptPath());

        Assert.Matches(new Regex($@"CREATE\s+ROLE\s+{roRole}\b[^\n;]*NOLOGIN", RegexOptions.IgnoreCase), sql);
        Assert.Matches(new Regex($@"GRANT\s+{roRole}\s+TO\s+ai_connector\s*;", RegexOptions.IgnoreCase), sql);
        Assert.Matches(new Regex($@"REVOKE\s+ALL\s+ON\s+ALL\s+TABLES\s+IN\s+SCHEMA\s+public\s+FROM[^\n;]*{roRole}", RegexOptions.IgnoreCase), sql);
    }

    [Fact]
    public void InitPasswordScript_UsesPsqlVariablesInsteadOfShellStringInterpolation()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "src", "backend", "SmeAssistant.sln")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        var scriptPath = Path.Combine(dir!.FullName, "infra", "postgres-init", "02_set_role_passwords.sh");
        Assert.True(File.Exists(scriptPath), $"Missing script at {scriptPath}");

        var script = File.ReadAllText(scriptPath);
        Assert.Contains("-v app_rw_pass=", script, StringComparison.Ordinal);
        Assert.Contains("-v ai_conn_pass=", script, StringComparison.Ordinal);
        Assert.Contains(":'app_rw_pass'", script, StringComparison.Ordinal);
        Assert.Contains(":'ai_conn_pass'", script, StringComparison.Ordinal);
        Assert.DoesNotContain("'${APP_RW_PASS}'", script, StringComparison.Ordinal);
        Assert.DoesNotContain("'${AI_CONN_PASS}'", script, StringComparison.Ordinal);
    }
}
