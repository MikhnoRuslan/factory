using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Factory.Domain.Memory;
using Factory.Domain.Profiles;

namespace Factory.Domain.Risk;

/// <summary>
/// How much a mistake in a change would cost to undo (T-041): the strictness of the route and the merge follow it.
/// Ordered: a higher value is riskier.
/// </summary>
public enum RiskLevel
{
    /// <summary>Reversible and local: texts, tests, small code changes without external contracts.</summary>
    Low,

    /// <summary>Reversible but wide: configuration, dependencies, public API, many files or lines.</summary>
    Medium,

    /// <summary>Hard to undo or dangerous: schema migrations, deleted files, CI, auth, money, installers.</summary>
    High,
}

/// <summary>The size of a change, after Cloudflare's tiers: trivial, lite, or full (larger, or any sensitive path).</summary>
public enum ChangeSize
{
    Trivial,
    Lite,
    Full,
}

public enum DiffChangeKind
{
    Added,
    Modified,
    Deleted,
    Renamed,
}

/// <summary>A file of a change: its path (the new one of a rename), what happened to it and its changed lines.</summary>
/// <param name="Generated">Its first lines carry a generated-code marker (<c>@generated</c>, <c>&lt;auto-generated&gt;</c>).</param>
/// <param name="OldPath">The path a renamed file had: moving a migration or a CI file out of its folder is as risky as changing it.</param>
public sealed record ChangedFile(string Path, DiffChangeKind Kind, int AddedLines, int DeletedLines, bool Generated = false, string? OldPath = null);

/// <summary>What made a change riskier: a code the UI and the pull request word, the path and the project's rule if any.</summary>
public sealed record RiskReason(string Code, RiskLevel Level, string? Path = null, string? Rule = null);

/// <summary>The codes of <see cref="RiskReason"/>.</summary>
public static class RiskReasons
{
    public const string Migration = "migration";
    public const string DeletedFile = "deleted_file";
    public const string Ci = "ci";
    public const string Auth = "auth";
    public const string Money = "money";
    public const string Installer = "installer";
    public const string Dependencies = "dependencies";
    public const string Config = "config";
    public const string PublicApi = "public_api";
    public const string ProjectRule = "project_rule";
    public const string ManyFiles = "many_files";
    public const string ManyLines = "many_lines";

    /// <summary>The security review left a finding to a person (<c>needs_decision</c>, T-037): a human merges.</summary>
    public const string SecurityDecision = "security_decision";

    /// <summary>
    /// An attempt of the task that a restart or a return to Planning discarded was riskier than the published change
    /// (T-038 with T-041): the level stays, the reasons of that attempt are not in the change any more.
    /// </summary>
    public const string EarlierAttempt = "earlier_attempt";
}

/// <summary>
/// A finding the security review left to a person (<c>needs_decision</c>, T-037): it does not block, the task becomes
/// high risk and a person decides on the pull request, which names it (T-041).
/// </summary>
public sealed record DecisionFinding(string Severity, string Category, string Text, string? File, int? Line)
{
    /// <summary>The findings left to a person in a security review's result (<c>findings[]</c> with <c>needs_decision</c>).</summary>
    public static IReadOnlyList<DecisionFinding> Of(JsonObject? result) =>
        [.. (result?["findings"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(f => f["needs_decision"] is JsonValue decision && decision.TryGetValue<bool>(out var undecided) && undecided)
            .Select(f => new DecisionFinding(
                Str(f["severity"]) ?? "medium", Str(f["category"]) ?? "other", Str(f["text"]) ?? "", Str(f["file"]),
                f["line"] is JsonValue line && line.TryGetValue<int>(out var number) ? number : null))
            .Distinct()];

    /// <summary>The risk reasons the findings give: each makes the change high risk.</summary>
    public static IReadOnlyList<RiskReason> Reasons(IEnumerable<DecisionFinding> findings) =>
        [.. findings.Select(f => new RiskReason(RiskReasons.SecurityDecision, RiskLevel.High, f.File, f.Category)).Distinct()];

    private static string? Str(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text : null;
}

/// <summary>
/// The risk of a task's change (T-041): the level, the size and the reasons. Assessed by code from the diff after each
/// step that writes code, never by a model (the only input a model could turn); the task keeps the highest level any
/// assessment gave.
/// </summary>
/// <param name="Lines">Changed lines (added and deleted) of the latest assessment, lock, minified and generated files left out.</param>
/// <param name="Files">Changed files of the latest assessment, the same ones left out.</param>
public sealed record RiskAssessment(RiskLevel Level, ChangeSize Size, int Lines, int Files, IReadOnlyList<RiskReason> Reasons)
{
    /// <summary>Reasons kept at most: a change that deletes a folder names a few of its files, not all of them.</summary>
    public const int MaxReasons = 40;

    /// <summary>
    /// The task's assessment after a new one: the highest level and size so far, the latest counts, and every reason
    /// seen (a reason of an earlier round stays: the level never goes down within a task).
    /// </summary>
    public static RiskAssessment Combine(RiskAssessment? earlier, RiskAssessment latest)
    {
        if (earlier is null)
        {
            return latest;
        }

        var reasons = earlier.Reasons.Concat(latest.Reasons)
            .GroupBy(r => (r.Code, r.Path, r.Rule))
            .Select(g => g.MaxBy(r => r.Level)!)
            .ToList();
        return new RiskAssessment(
            Max(earlier.Level, latest.Level), (ChangeSize)Math.Max((int)earlier.Size, (int)latest.Size), latest.Lines, latest.Files, Ordered(reasons));
    }

    /// <summary>The assessment with more reasons that do not come from the diff (a finding left to a person).</summary>
    public static RiskAssessment WithReasons(RiskAssessment? earlier, IEnumerable<RiskReason> reasons)
    {
        var added = reasons.ToList();
        var level = added.Select(r => r.Level).Prepend(earlier?.Level ?? RiskLevel.Low).Max();
        return Combine(earlier, new RiskAssessment(level, earlier?.Size ?? ChangeSize.Trivial, earlier?.Lines ?? 0, earlier?.Files ?? 0, added));
    }

    internal static IReadOnlyList<RiskReason> Ordered(IEnumerable<RiskReason> reasons) =>
        [.. reasons.OrderByDescending(r => r.Level).ThenBy(r => r.Code, StringComparer.Ordinal).ThenBy(r => r.Path, StringComparer.Ordinal).Take(MaxReasons)];

    public static RiskLevel Max(RiskLevel a, RiskLevel b) => a >= b ? a : b;

    /// <summary>
    /// What a pull request says about its risk: the published change's own size and reasons, at the task's level when an
    /// earlier, discarded attempt raised it higher (named by <see cref="RiskReasons.EarlierAttempt"/>).
    /// </summary>
    public static RiskAssessment Published(RiskAssessment? task, RiskAssessment published)
    {
        if (task is null || task.Level <= published.Level)
        {
            return published;
        }

        return published with
        {
            Level = task.Level,
            Reasons = Ordered(published.Reasons.Append(new RiskReason(RiskReasons.EarlierAttempt, task.Level))),
        };
    }

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public static RiskAssessment? FromJson(string? json) =>
        string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<RiskAssessment>(json, JsonOptions);

    public static string ToKey(RiskLevel level) => JsonNamingPolicy.SnakeCaseLower.ConvertName(level.ToString());

    public static string ToKey(ChangeSize size) => JsonNamingPolicy.SnakeCaseLower.ConvertName(size.ToString());

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false) },
    };
}

/// <summary>The thresholds of the size tiers and the project's own rules (profile: <c>acceptance.change_size</c>, <c>acceptance.security.policies.risk</c>).</summary>
public sealed record RiskSettings
{
    public int TrivialLines { get; init; } = 10;
    public int LiteLines { get; init; } = 100;
    public int LiteFiles { get; init; } = 20;

    /// <summary>The project's rules, glob to level, in profile order; they add to the factory's rules and only raise the level.</summary>
    public IReadOnlyDictionary<string, RiskLevel> Rules { get; init; } = new Dictionary<string, RiskLevel>();

    public static RiskSettings Of(FactoryProfile profile) => new()
    {
        TrivialLines = profile.Acceptance.ChangeSize.TrivialLines,
        LiteLines = profile.Acceptance.ChangeSize.LiteLines,
        LiteFiles = profile.Acceptance.ChangeSize.LiteFiles,
        Rules = profile.Acceptance.Security.Policies.Risk,
    };
}

/// <summary>
/// Assesses the risk of a change from its files alone (T-041): the factory's rules by path and kind of change, the
/// project's rules, and the size. Deterministic, no model involved.
/// </summary>
public static partial class RiskClassifier
{
    public static RiskAssessment Assess(IEnumerable<ChangedFile> files, RiskSettings settings)
    {
        var all = files.ToList();
        var reasons = new List<RiskReason>();
        foreach (var file in all)
        {
            reasons.AddRange(Reasons(file, settings));
            if (file.OldPath is { Length: > 0 } old && old != file.Path)
            {
                // A rename is judged by both paths: a migration moved out of its folder still changes the schema history.
                reasons.AddRange(Reasons(file with { Path = old, OldPath = null }, settings));
            }
        }

        // Lock, minified and generated files are left out of the size: they are big and say nothing of the change.
        var counted = all.Where(f => DiffNoise.Of(f) is null).ToList();
        var lines = counted.Sum(f => f.AddedLines + f.DeletedLines);
        var count = counted.Count;
        if (count > settings.LiteFiles)
        {
            reasons.Add(new RiskReason(RiskReasons.ManyFiles, RiskLevel.Medium));
        }

        if (lines > settings.LiteLines)
        {
            reasons.Add(new RiskReason(RiskReasons.ManyLines, RiskLevel.Medium));
        }

        var level = reasons.Select(r => r.Level).DefaultIfEmpty(RiskLevel.Low).Max();
        var sensitive = reasons.Any(r => r.Code is not (RiskReasons.ManyFiles or RiskReasons.ManyLines));
        var size = sensitive || lines > settings.LiteLines || count > settings.LiteFiles ? ChangeSize.Full
            : lines <= settings.TrivialLines ? ChangeSize.Trivial
            : ChangeSize.Lite;
        return new RiskAssessment(level, size, lines, count, RiskAssessment.Ordered(reasons.Distinct()));
    }

    /// <summary>The reasons one file gives: the factory's rules first, then the project's.</summary>
    public static IEnumerable<RiskReason> Reasons(ChangedFile file, RiskSettings settings)
    {
        var path = ScopeGlob.Normalize(file.Path);
        var name = path[(path.LastIndexOf('/') + 1)..];
        var lower = path.ToLowerInvariant();
        var lowerName = name.ToLowerInvariant();
        var folders = lower.Split('/')[..^1];
        var words = Words(path);
        var test = IsTest(lower, name);

        if (IsMigration(folders, lowerName))
        {
            yield return new RiskReason(RiskReasons.Migration, RiskLevel.High, path);
        }

        if (file.Kind == DiffChangeKind.Deleted)
        {
            yield return new RiskReason(RiskReasons.DeletedFile, RiskLevel.High, path);
        }

        if (IsCi(lower, lowerName))
        {
            yield return new RiskReason(RiskReasons.Ci, RiskLevel.High, path);
        }

        // A test of a sensitive area is still a test: the rules of meaning skip tests and documents.
        if (!test && !IsDocument(lowerName))
        {
            if (words.Overlaps(AuthWords))
            {
                yield return new RiskReason(RiskReasons.Auth, RiskLevel.High, path);
            }

            if (words.Overlaps(MoneyWords))
            {
                yield return new RiskReason(RiskReasons.Money, RiskLevel.High, path);
            }

            if (words.Overlaps(InstallerWords) || InstallerExtensions.Contains(Path.GetExtension(lowerName)))
            {
                yield return new RiskReason(RiskReasons.Installer, RiskLevel.High, path);
            }

            if (IsPublicApi(folders, name, lowerName))
            {
                yield return new RiskReason(RiskReasons.PublicApi, RiskLevel.Medium, path);
            }

            if (IsConfig(folders, lowerName))
            {
                yield return new RiskReason(RiskReasons.Config, RiskLevel.Medium, path);
            }
        }

        if (IsDependencies(lowerName))
        {
            yield return new RiskReason(RiskReasons.Dependencies, RiskLevel.Medium, path);
        }

        foreach (var (glob, level) in settings.Rules)
        {
            if (ScopeGlob.Matches(glob, path))
            {
                yield return new RiskReason(RiskReasons.ProjectRule, level, path, glob);
            }
        }
    }

    /// <summary>Schema migrations and data scripts; never left out of a diff (<see cref="DiffNoise"/>).</summary>
    public static bool IsMigration(string path)
    {
        var lower = ScopeGlob.Normalize(path).ToLowerInvariant();
        return IsMigration(lower.Split('/')[..^1], lower[(lower.LastIndexOf('/') + 1)..]);
    }

    private static bool IsMigration(string[] folders, string name) =>
        name.EndsWith(".sql", StringComparison.Ordinal)
        || folders.Any(f => f is "migrations" or "migration" or "migrate" or "alembic" or "flyway" or "liquibase" or "changelogs");

    private static bool IsCi(string path, string name) =>
        path.StartsWith(".github/workflows/", StringComparison.Ordinal) || path.StartsWith(".github/actions/", StringComparison.Ordinal)
        || path.StartsWith(".circleci/", StringComparison.Ordinal) || path.StartsWith(".azure-pipelines/", StringComparison.Ordinal)
        || path.StartsWith(".gitlab/", StringComparison.Ordinal) || path.StartsWith(".buildkite/", StringComparison.Ordinal)
        || name is ".gitlab-ci.yml" or "jenkinsfile" or "bitbucket-pipelines.yml" or ".travis.yml" or ".drone.yml" or "appveyor.yml"
        || (name.StartsWith("azure-pipelines", StringComparison.Ordinal) && name.EndsWith(".yml", StringComparison.Ordinal));

    private static bool IsTest(string path, string name) =>
        path.Split('/')[..^1].Any(f => f is "test" or "tests" or "spec" or "specs" or "__tests__" or "e2e" || f.EndsWith(".tests", StringComparison.Ordinal))
        || TestName().IsMatch(name);

    private static bool IsDocument(string name) => Path.GetExtension(name) is ".md" or ".txt" or ".rst" or ".adoc";

    private static bool IsPublicApi(string[] folders, string name, string lowerName) =>
        folders.Any(f => f is "controllers" or "contracts" or "endpoints")
        || name.EndsWith("Controller.cs", StringComparison.Ordinal) || name.EndsWith("Endpoints.cs", StringComparison.Ordinal)
        || Path.GetExtension(lowerName) is ".proto" or ".graphql" or ".graphqls"
        || lowerName.StartsWith("openapi", StringComparison.Ordinal) || lowerName.StartsWith("swagger", StringComparison.Ordinal);

    private static bool IsConfig(string[] folders, string name) =>
        name.StartsWith("appsettings", StringComparison.Ordinal) && name.EndsWith(".json", StringComparison.Ordinal)
        || name is "web.config" or "app.config" or "nuget.config" or ".npmrc" or ".editorconfig"
        || name.StartsWith(".env", StringComparison.Ordinal)
        || name.StartsWith("dockerfile", StringComparison.Ordinal) || name.EndsWith(".dockerfile", StringComparison.Ordinal)
        || ((name.StartsWith("docker-compose", StringComparison.Ordinal) || name.StartsWith("compose", StringComparison.Ordinal))
            && Path.GetExtension(name) is ".yml" or ".yaml")
        || (folders.Any(f => f is "config" or "configs" or "configuration" or "settings" or "deploy" or "k8s" or "helm" or "charts")
            && Path.GetExtension(name) is ".json" or ".yml" or ".yaml" or ".toml" or ".ini" or ".config" or ".xml");

    private static bool IsDependencies(string name) =>
        DependencyFiles.Contains(name) || DiffNoise.LockFiles.Contains(name)
        || Path.GetExtension(name) is ".csproj" or ".fsproj" or ".vbproj"
        || (name.StartsWith("requirements", StringComparison.Ordinal) && name.EndsWith(".txt", StringComparison.Ordinal))
        || name.StartsWith("build.gradle", StringComparison.Ordinal);

    /// <summary>
    /// The words of a path, lower case: split at folders, punctuation and camel case (<c>SignInManager</c> gives
    /// <c>sign</c>, <c>in</c>, <c>manager</c>), plus each two neighbours joined (<c>signin</c>), so a word written
    /// either way is found and <c>author</c> is not <c>auth</c>.
    /// </summary>
    public static HashSet<string> Words(string path)
    {
        var parts = new List<string>();
        foreach (Match match in WordPattern().Matches(path))
        {
            parts.Add(match.Value.ToLowerInvariant());
        }

        var words = new HashSet<string>(parts, StringComparer.Ordinal);
        for (var i = 0; i + 1 < parts.Count; i++)
        {
            words.Add(parts[i] + parts[i + 1]);
        }

        return words;
    }

    private static readonly HashSet<string> AuthWords = new(StringComparer.Ordinal)
    {
        "auth", "authn", "authz", "authentication", "authorization", "authorize", "authorizer", "oauth", "oidc", "openid", "jwt",
        "login", "logout", "logon", "signin", "signout", "signon", "sso", "saml", "identity", "password", "passwords", "credential",
        "credentials", "permission", "permissions", "rbac", "acl", "mfa", "totp",
    };

    private static readonly HashSet<string> MoneyWords = new(StringComparer.Ordinal)
    {
        "payment", "payments", "billing", "invoice", "invoices", "invoicing", "checkout", "refund", "refunds", "wallet", "ledger",
        "money", "payout", "payouts", "stripe", "paypal", "tax", "taxes", "vat",
    };

    private static readonly HashSet<string> InstallerWords = new(StringComparer.Ordinal)
    {
        "installer", "installers", "install", "uninstall", "uninstaller", "updater", "autoupdate", "autoupdater", "selfupdate",
    };

    private static readonly HashSet<string> InstallerExtensions = new(StringComparer.Ordinal) { ".iss", ".wxs", ".wxi", ".wixproj", ".nsi", ".msi", ".pkg" };

    private static readonly HashSet<string> DependencyFiles = new(StringComparer.Ordinal)
    {
        "directory.packages.props", "directory.build.props", "directory.build.targets", "packages.config", "package.json", "global.json",
        "pyproject.toml", "setup.py", "setup.cfg", "pipfile", "go.mod", "cargo.toml", "pom.xml", "gemfile", "composer.json", "pubspec.yaml",
    };

    // Runs of capitals before a capitalized word (JWTToken: JWT, Token), capitalized words, lower-case words, numbers.
    [GeneratedRegex(@"[A-Z]+(?=[A-Z][a-z])|[A-Z]?[a-z]+|[A-Z]+|[0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex WordPattern();

    [GeneratedRegex(@"(Tests?|Spec|Specs)\.[A-Za-z]+$|\.(test|spec)\.[A-Za-z]+$|^test_|_test\.[A-Za-z]+$", RegexOptions.CultureInvariant)]
    private static partial Regex TestName();
}

/// <summary>
/// Files the critic and the judge do not read in a diff (T-041): lock files, minified files and source maps, and
/// generated files (a marker in their first lines). Migrations are never left out, generated or not.
/// </summary>
public static class DiffNoise
{
    public const string Lock = "lock";
    public const string Minified = "minified";
    public const string SourceMap = "source_map";
    public const string GeneratedCode = "generated";

    /// <summary>How many first lines of a file are searched for a generated-code marker.</summary>
    public const int MarkerLines = 5;

    internal static readonly HashSet<string> LockFiles = new(StringComparer.Ordinal)
    {
        "package-lock.json", "npm-shrinkwrap.json", "yarn.lock", "pnpm-lock.yaml", "bun.lockb", "packages.lock.json", "cargo.lock",
        "poetry.lock", "pipfile.lock", "uv.lock", "gemfile.lock", "composer.lock", "go.sum", "gradle.lockfile", "flake.lock", "podfile.lock",
        "mix.lock", "pubspec.lock",
    };

    /// <summary>Why the file is left out of the diff for the critic and the judge, or null when it is read.</summary>
    public static string? Of(ChangedFile file)
    {
        if (RiskClassifier.IsMigration(file.Path) || (file.OldPath is { } old && RiskClassifier.IsMigration(old)))
        {
            return null;
        }

        var name = Path.GetFileName(ScopeGlob.Normalize(file.Path)).ToLowerInvariant();
        return LockFiles.Contains(name) ? Lock
            : name.Contains(".min.", StringComparison.Ordinal) ? Minified
            : name.EndsWith(".map", StringComparison.Ordinal) ? SourceMap
            : file.Generated ? GeneratedCode
            : null;
    }

    /// <summary>Whether the first lines of a file mark it as generated: <c>@generated</c> or <c>&lt;auto-generated</c>.</summary>
    public static bool IsGenerated(IEnumerable<string> firstLines) =>
        firstLines.Take(MarkerLines).Any(l => l.Contains("@generated", StringComparison.Ordinal)
            || l.Contains("<auto-generated", StringComparison.OrdinalIgnoreCase));

    /// <summary>The note that tells the reader which files the diff leaves out and why; empty when none.</summary>
    public static string Note(IEnumerable<(string Path, string Reason)> excluded)
    {
        var list = excluded.ToList();
        if (list.Count == 0)
        {
            return "";
        }

        var text = new System.Text.StringBuilder("# Left out of this diff (lock, minified, source map or generated files; their change is not reviewed here):\n");
        foreach (var (path, reason) in list)
        {
            text.Append("#   ").Append(path).Append(" (").Append(reason).Append(")\n");
        }

        return text.ToString();
    }

    /// <summary>A JSON list of left-out files for logs and the step result.</summary>
    public static JsonArray ToJson(IEnumerable<(string Path, string Reason)> excluded) =>
        [.. excluded.Select(e => (JsonNode)new JsonObject { ["path"] = e.Path, ["reason"] = e.Reason })];
}
