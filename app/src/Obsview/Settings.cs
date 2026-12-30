using System.Globalization;

namespace Obsview;

/// <summary>Every name is the one <c>make deploy</c> sets. The passcode, the keys, the MCP token and the object IDs must never reach a log line.</summary>
public sealed record Settings
{
    /// <summary>Goes into KQL, so it is held to a plain slug rather than escaped at every use.</summary>
    public string Environment { get; init; } = "dev";

    /// <summary>The workspace's customer ID, not its resource ID. Empty means demo data.</summary>
    public string WorkspaceId { get; init; } = "";

    /// <summary>Empty locally, which falls back to DefaultAzureCredential.</summary>
    public string AzureClientId { get; init; } = "";

    public bool Demo { get; init; }

    /// <summary>Monthly, in the billing currency. Kept equal to azure-landingzone's monthly_budget.</summary>
    public double Budget { get; init; } = 10.0;

    /// <summary>The tables are written daily and on deploy, so five minutes stale costs nothing.</summary>
    public int CacheTtlSeconds { get; init; } = 300;

    public string VendorDir { get; init; } = "vendor";

    /// <summary>The gate defaults on, so forgetting to configure it fails closed.</summary>
    public bool RequirePasscode { get; init; } = true;

    /// <summary>Unset means it is derived from the passcode, so a new replica does not log anyone out.</summary>
    public string CookieSecret { get; init; } = "";

    public int CookieMaxAgeSeconds { get; init; } = 60 * 60 * 24 * 30;

    public string Passcode { get; init; } = "";

    /// <summary>The bearer token /mcp takes. Empty means /mcp is off.</summary>
    public string McpToken { get; init; } = "";

    /// <summary>Empty means no Microsoft sign-in. <see cref="Web.MicrosoftConfig"/> checks this and the rest, so a bad one can't stop the app.</summary>
    public string MicrosoftClientId { get; init; } = "";

    public string MicrosoftTenantId { get; init; } = "";

    /// <summary>Who may sign in with Microsoft: Entra object IDs, comma-separated.</summary>
    public string MicrosoftAllowedObjectIds { get; init; } = "";

    /// <summary>Where people open the app, which Microsoft sends them back to.</summary>
    public string PublicUrl { get; init; } = "";

    /// <summary>Random, and helps sign Microsoft sessions. Not <see cref="CookieSecret"/>, which would sign everyone out.</summary>
    public string SessionKey { get; init; } = "";

    public bool UseDemo => Demo || string.IsNullOrEmpty(WorkspaceId);

    /// <summary>A malformed value fails at start-up rather than reading as a default.</summary>
    public static Settings From(IConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var defaults = new Settings();
        var environment = Text(config, "ENVIRONMENT", defaults.Environment);
        if (environment.Length == 0 || !environment.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
        {
            throw new InvalidOperationException("ENVIRONMENT must be letters, digits and hyphens");
        }

        return new Settings
        {
            Environment = environment,
            WorkspaceId = Text(config, "WORKSPACE_ID", ""),
            AzureClientId = Text(config, "AZURE_CLIENT_ID", ""),
            Demo = Flag(config, "DEMO", defaults.Demo),
            Budget = Number(config, "BUDGET", defaults.Budget),
            CacheTtlSeconds = (int)Number(config, "CACHE_TTL_SECONDS", defaults.CacheTtlSeconds),
            VendorDir = Text(config, "VENDOR_DIR", defaults.VendorDir),
            RequirePasscode = Flag(config, "REQUIRE_PASSCODE", defaults.RequirePasscode),
            CookieSecret = Text(config, "COOKIE_SECRET", ""),
            CookieMaxAgeSeconds = (int)Number(config, "COOKIE_MAX_AGE_SECONDS", defaults.CookieMaxAgeSeconds),
            Passcode = Text(config, "APP_PASSCODE", ""),
            McpToken = Text(config, "MCP_TOKEN", ""),
            MicrosoftClientId = Text(config, "MICROSOFT_CLIENT_ID", ""),
            MicrosoftTenantId = Text(config, "MICROSOFT_TENANT_ID", ""),
            MicrosoftAllowedObjectIds = Text(config, "MICROSOFT_ALLOWED_OBJECT_IDS", ""),
            PublicUrl = Text(config, "PUBLIC_URL", ""),
            SessionKey = Text(config, "SESSION_KEY", ""),
        };
    }

    private static string Text(IConfiguration config, string key, string fallback) =>
        config[key] is { } value ? value.Trim() : fallback;

    private static bool Flag(IConfiguration config, string key, bool fallback)
    {
        var value = config[key]?.Trim().ToLowerInvariant();
        return value switch
        {
            null or "" => fallback,
            "1" or "true" or "yes" or "on" => true,
            "0" or "false" or "no" or "off" => false,
            _ => throw new InvalidOperationException($"{key} must be true or false, not '{value}'"),
        };
    }

    private static double Number(IConfiguration config, string key, double fallback)
    {
        var value = config[key]?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            return fallback;
        }

        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            ? number
            : throw new InvalidOperationException($"{key} must be a number, not '{value}'");
    }
}

/// <summary>A real environment variable always wins over <c>.env</c>.</summary>
public static class DotEnv
{
    public static Dictionary<string, string?> Read(string path)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path))
        {
            return values;
        }

        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            if (line.StartsWith("export ", StringComparison.Ordinal))
            {
                line = line["export ".Length..].TrimStart();
            }

            var equals = line.IndexOf('=', StringComparison.Ordinal);
            if (equals <= 0)
            {
                continue;
            }

            var key = line[..equals].Trim();
            var value = line[(equals + 1)..].Trim();
            if (value.Length >= 2 && (value[0] == '"' || value[0] == '\'') && value[^1] == value[0])
            {
                value = value[1..^1];
            }

            values[key] = value;
        }

        return values;
    }
}
