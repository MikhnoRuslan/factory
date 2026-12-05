using Factory.AgentRunner.Agents;
using Factory.Domain.Limits;
using Factory.Workspace;

namespace Factory.AgentRunner.Tests;

/// <summary>Stream parsers on recorded CLI output, CLI arguments and environment (isolation), model names, processes.</summary>
public sealed class AgentBackendTests
{
    private static readonly AgentOptions Options = new()
    {
        ClaudeConfigDir = Path.Combine(Path.GetTempPath(), "factory-claude"),
        CodexHome = Path.Combine(Path.GetTempPath(), "factory-codex"),
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Claude_stream_gives_session_usage_limits_cost_answer_and_log()
    {
        var events = new List<AgentEvent>();
        var parser = new ClaudeStreamParser(events.Add);

        Feed(parser.OnLine, "claude-success.jsonl");

        Assert.Equal(("none", "claude-sonnet-5-5", "s1"), (parser.AuthSource, parser.Model, parser.SessionId));
        Assert.Equal((0.06, 0.18), (parser.RateLimit!["five_hour"]!.Utilization, parser.RateLimit["seven_day"]!.Utilization));
        Assert.Equal(new TokenUsage(8, 125538, 43507, 578), parser.Usage);
        Assert.Equal(0.1922m, parser.CostUsd);
        Assert.Equal("AGENTS-OK-7731", parser.StructuredOutput!.Value.GetProperty("rules_marker").GetString());
        Assert.False(parser.IsError);
        Assert.Equal(
            [
                (AgentEventKind.Init, "model=claude-sonnet-5-5 auth=none"),
                (AgentEventKind.Message, "Looking at Calc.cs"),
                (AgentEventKind.Tool, @"Read: C:\repo\Calc.cs"),
                (AgentEventKind.Tool, @"Edit: C:\repo\Calc.cs"),
                (AgentEventKind.Result, "success"),
            ],
            events.Select(e => (e.Kind, e.Text)));
    }

    [Fact]
    public void Claude_error_result_and_stray_lines_are_reported_not_thrown()
    {
        var events = new List<AgentEvent>();
        var parser = new ClaudeStreamParser(events.Add);

        Feed(parser.OnLine, "claude-error.jsonl");

        Assert.True(parser.IsError);
        Assert.Equal("Invalid API key · Please run /login", parser.ErrorMessage);
        Assert.Null(parser.StructuredOutput);
        Assert.Contains(events, e => e.Kind == AgentEventKind.Raw);
        Assert.Equal(AgentEventKind.Error, events[^1].Kind);
    }

    [Fact]
    public void Codex_stream_counts_cached_tokens_as_part_of_input()
    {
        var events = new List<AgentEvent>();
        var parser = new CodexStreamParser(events.Add);

        Feed(parser.OnLine, "codex-success.jsonl");

        Assert.Equal(("th-1", true, false), (parser.ThreadId, parser.TurnCompleted, parser.Failed));
        Assert.Equal(new TokenUsage(19973, 127360, 0, 425), parser.Usage);
        Assert.Contains(events, e => e is { Kind: AgentEventKind.Tool, Text: "exec exit=0: rg --files" });
        Assert.Contains(events, e => e.Kind == AgentEventKind.Tool && e.Text.StartsWith("file_change: ", StringComparison.Ordinal));
    }

    [Fact]
    public void Codex_cache_writes_and_reasoning_are_counted_once()
    {
        var parser = new CodexStreamParser();

        parser.OnLine("""{"type":"turn.completed","usage":{"input_tokens":100,"cached_input_tokens":40,"cache_write_input_tokens":60,"output_tokens":10,"reasoning_output_tokens":5}}""");

        Assert.Equal((new TokenUsage(0, 40, 60, 10), 110L), (parser.Usage, parser.Usage.Total));
    }

    [Fact]
    public void Limit_windows_keep_their_own_status_and_the_latest_reading()
    {
        var parser = new ClaudeStreamParser();

        parser.OnLine("""{"type":"rate_limit_event","rate_limit_info":{"status":"allowed_warning","unifiedWindows":{"five_hour":{"utilization":0.91,"status":"allowed_warning","resetsAt":1795950000},"seven_day":{"utilization":0.2,"status":"allowed"}}}}""");
        parser.OnLine("""{"type":"rate_limit_event","rate_limit_info":{"status":"rejected","rateLimitType":"five_hour","utilization":1.0,"resetsAt":1795950000}}""");

        Assert.Equal(("rejected", 1.0), (parser.RateLimit!["five_hour"]!.Status, parser.RateLimit["five_hour"]!.Utilization));
        Assert.Equal(("allowed", 0.2), (parser.RateLimit["seven_day"]!.Status, parser.RateLimit["seven_day"]!.Utilization));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1795950000), parser.RateLimit["five_hour"]!.ResetsAt);
    }

    [Fact]
    public void Claude_rejection_without_a_utilization_is_a_full_window()
    {
        var parser = new ClaudeStreamParser();

        parser.OnLine("""{"type":"rate_limit_event","rate_limit_info":{"status":"rejected","unifiedWindows":{"seven_day_opus":{"status":"rejected","resetsAt":1795950000},"five_hour":{"status":"allowed"}}}}""");
        parser.OnLine("""{"type":"rate_limit_event","rate_limit_info":{"status":"rejected"}}""");

        Assert.Equal(("rejected", 1.0), (parser.RateLimit!["seven_day_opus"]!.Status, parser.RateLimit["seven_day_opus"]!.Utilization));
        Assert.Equal(("rejected", 1.0), (parser.RateLimit["unified"]!.Status, parser.RateLimit["unified"]!.Utilization));
        Assert.Null(parser.RateLimit["five_hour"]);
    }

    [Fact]
    public void Codex_limits_are_the_latest_reading_of_its_session_file()
    {
        string[] lines =
        [
            """{"type":"session_meta","payload":{"id":"th-1"}}""",
            """{"type":"event_msg","payload":{"type":"token_count","info":null,"rate_limits":{"limit_id":"codex","primary":{"used_percent":5.0,"window_minutes":300,"resets_at":1796484561},"secondary":{"used_percent":51.0,"window_minutes":10080,"resets_at":1796897133},"rate_limit_reached_type":null}}}""",
            """{"type":"event_msg","payload":{"type":"token_count","rate_limits": not json""",
            """{"type":"event_msg","payload":{"type":"token_count","rate_limits":{"limit_id":"codex_other","primary":{"used_percent":100.0,"window_minutes":300,"resets_at":1796484561}}}}""",
            """{"type":"event_msg","payload":{"type":"token_count","info":{},"rate_limits":{"limit_id":"codex","primary":{"used_percent":6.0,"window_minutes":300,"resets_at":1796484561},"secondary":{"used_percent":52.0,"window_minutes":10080,"resets_at":1796897133},"rate_limit_reached_type":null}}}""",
            """{"type":"event_msg","payload":{"type":"task_complete"}}""",
        ];

        var limits = CodexRollout.ReadRateLimit(lines)!;

        Assert.Equal(["five_hour", "seven_day"], limits.Windows.Select(w => w.Window));
        Assert.Equal((0.06, "allowed", DateTimeOffset.FromUnixTimeSeconds(1796484561)), (limits["five_hour"]!.Utilization, limits["five_hour"]!.Status, limits["five_hour"]!.ResetsAt));
        Assert.Equal(0.52, limits["seven_day"]!.Utilization);
        Assert.Null(CodexRollout.ReadRateLimit(["""{"type":"event_msg","payload":{"type":"token_count","info":{}}}"""]));
    }

    [Fact]
    public void Codex_window_is_refused_only_when_full_and_kept_only_with_its_reset()
    {
        var limits = CodexRollout.ReadRateLimit(
            ["""{"type":"event_msg","payload":{"type":"token_count","rate_limits":{"primary":{"used_percent":100.0,"window_minutes":300,"resets_at":1796484561},"secondary":{"used_percent":60.0,"window_minutes":10080,"resets_at":1796897133},"rate_limit_reached_type":"workspace_credits_depleted"}}}"""])!;
        var unreset = CodexRollout.ReadRateLimit(
            ["""{"type":"event_msg","payload":{"type":"token_count","rate_limits":{"primary":{"used_percent":100.0,"window_minutes":300},"secondary":{"used_percent":60.0,"window_minutes":10080,"resets_at":99999999999999}}}}"""]);

        Assert.Equal(("rejected", "allowed"), (limits["five_hour"]!.Status, limits["seven_day"]!.Status));
        Assert.Null(unreset);
    }

    [Fact]
    public void Codex_session_file_is_found_by_its_thread_and_removed()
    {
        var home = Path.Combine(Path.GetTempPath(), "factory-codex-" + Guid.NewGuid().ToString("N")[..8]);
        var day = Path.Combine(home, "sessions", "2026", "12", "05");
        Directory.CreateDirectory(day);
        try
        {
            const string thread = "01a245c4-7583-7803-866a-af3f2c5c55ae";
            var file = Path.Combine(day, $"rollout-2026-12-05T11-33-52-{thread}.jsonl");
            var other = Path.Combine(day, "rollout-2026-12-05T11-30-00-01a24636-154a-7e91-9147-e94a024345f0.jsonl");
            const string reading = """{"type":"event_msg","payload":{"type":"token_count","rate_limits":{"limit_id":"codex","primary":{"used_percent":12.0,"window_minutes":300,"resets_at":1796484561}}}}""";
            File.WriteAllText(file, reading + "\n");
            File.WriteAllText(other, reading + "\n");

            // An id that is not the CLI's UUID matches nothing, not even by a wildcard.
            Assert.Null(CodexRollout.TakeRateLimit(home, ""));
            Assert.Null(CodexRollout.TakeRateLimit(home, "*"));
            Assert.Null(CodexRollout.TakeRateLimit(home, null));

            var limits = CodexRollout.TakeRateLimit(home, thread);

            Assert.Equal(0.12, limits!["five_hour"]!.Utilization);
            Assert.False(File.Exists(file));
            Assert.True(File.Exists(other));
            Assert.Null(CodexRollout.TakeRateLimit(home, thread));
            Assert.Null(CodexRollout.TakeRateLimit(Path.Combine(home, "missing"), thread));
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    [Fact]
    public void Claude_giving_up_on_the_schema_is_reported_as_its_subtype()
    {
        var parser = new ClaudeStreamParser();

        parser.OnLine("""{"type":"result","subtype":"error_max_structured_output_retries","is_error":true,"result":"Could not produce valid output"}""");

        Assert.Equal(("error_max_structured_output_retries", true), (parser.ResultSubtype, parser.IsError));
    }

    [Fact]
    public void Personal_credentials_are_removed_from_the_agent_environment()
    {
        foreach (var environment in new[] { ClaudeCodeBackend.Environment(Options), CodexBackend.Environment(Options) })
        {
            foreach (var name in new[] { "ANTHROPIC_API_KEY", "CLAUDE_CODE_OAUTH_TOKEN", "OPENAI_API_KEY", "CODEX_API_KEY", "ANTHROPIC_BASE_URL" })
            {
                Assert.True(environment.TryGetValue(name, out var value) && value is null, name);
            }
        }
    }

    [Fact]
    public void Factory_configuration_and_scm_tokens_are_removed()
    {
        Environment.SetEnvironmentVariable("Factory__Scm__GitHub__Token", "secret");
        try
        {
            var environment = AgentEnvironment.Clean([]);

            foreach (var name in new[] { "Factory__Scm__GitHub__Token", "GH_TOKEN", "GITHUB_TOKEN" })
            {
                Assert.True(environment.TryGetValue(name, out var value) && value is null, name);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("Factory__Scm__GitHub__Token", null);
        }
    }

    [Fact]
    public async Task Removed_variables_do_not_reach_the_process()
    {
        Environment.SetEnvironmentVariable("FACTORY_TEST_SECRET", "leaked");
        try
        {
            var lines = new List<string>();
            await ProcessRunner.RunAsync(
                new ProcessSpec("pwsh", ["-NoProfile", "-Command", "\"[$env:FACTORY_TEST_SECRET]\""], Path.GetTempPath(), null, TimeSpan.FromSeconds(60),
                    new Dictionary<string, string?> { ["FACTORY_TEST_SECRET"] = null }),
                lines.Add,
                Ct);

            Assert.Equal(["[]"], lines);
        }
        finally
        {
            Environment.SetEnvironmentVariable("FACTORY_TEST_SECRET", null);
        }
    }

    [Fact]
    public async Task Cli_that_exits_without_reading_its_task_is_not_killed()
    {
        var outcome = await ProcessRunner.RunAsync(
            new ProcessSpec("pwsh", ["-NoProfile", "-Command", "[Console]::Error.WriteLine('not logged in'); exit 3"], Path.GetTempPath(),
                new string('x', 1_000_000), TimeSpan.FromSeconds(60)),
            _ => { },
            Ct);

        Assert.Equal((3, false, false), (outcome.ExitCode, outcome.TimedOut, outcome.Cancelled));
        Assert.Contains("not logged in", outcome.Stderr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("gpt&calc")]
    [InlineData("a\"b")]
    [InlineData("%PATH%")]
    public async Task Batch_shim_gets_no_argument_cmd_would_reinterpret(string argument)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => ProcessRunner.RunAsync(
            new ProcessSpec("codex.cmd", ["exec", "-m", argument], Path.GetTempPath(), null, TimeSpan.FromSeconds(5)), _ => { }, Ct));
    }

    [Fact]
    public void Codex_failed_turn_is_reported()
    {
        var parser = new CodexStreamParser();

        Feed(parser.OnLine, "codex-failed.jsonl");

        Assert.Equal((true, "usage limit reached"), (parser.Failed, parser.ErrorMessage));
        Assert.Equal(ProviderErrorKind.Limit, parser.ErrorKind);
    }

    [Fact]
    public void Codex_out_of_credits_is_a_limit_even_when_the_failed_turn_says_less()
    {
        var parser = new CodexStreamParser();

        Feed(parser.OnLine, "codex-credits.jsonl");

        Assert.Equal((true, ProviderErrorKind.Limit, "usage_limit_exceeded"), (parser.Failed, parser.ErrorKind, parser.ErrorType));
        Assert.StartsWith("You've run out of credits.", parser.ErrorMessage, StringComparison.Ordinal);
        var now = DateTimeOffset.UtcNow;
        Assert.Equal(now + TimeSpan.FromHours(51), ProviderErrors.ResetsAt(parser.ErrorMessage, now));
    }

    [Fact]
    public void Claude_error_result_gets_a_kind()
    {
        var parser = new ClaudeStreamParser();

        Feed(parser.OnLine, "claude-error.jsonl");

        Assert.Equal(ProviderErrorKind.Auth, parser.ErrorKind);
    }

    [Fact]
    public async Task Process_that_writes_nothing_for_its_idle_time_is_stopped_as_stalled()
    {
        var outcome = await ProcessRunner.RunAsync(
            new ProcessSpec("pwsh", ["-NoProfile", "-Command", "'started'; Start-Sleep 30"], Path.GetTempPath(), null, TimeSpan.FromSeconds(60),
                IdleTimeout: TimeSpan.FromSeconds(2)),
            _ => { },
            Ct);

        Assert.Equal((true, false, false), (outcome.Stalled, outcome.TimedOut, outcome.Cancelled));
        Assert.True(outcome.Duration < TimeSpan.FromSeconds(20), outcome.Duration.ToString());
    }

    [Fact]
    public async Task Process_that_keeps_writing_is_not_stalled()
    {
        var outcome = await ProcessRunner.RunAsync(
            new ProcessSpec("pwsh", ["-NoProfile", "-Command", "1..4 | ForEach-Object { $_; Start-Sleep -Milliseconds 700 }"], Path.GetTempPath(), null,
                TimeSpan.FromSeconds(60), IdleTimeout: TimeSpan.FromSeconds(2)),
            _ => { },
            Ct);

        Assert.Equal((0, false), (outcome.ExitCode, outcome.Stalled));
    }

    [Fact]
    public void Claude_runs_in_the_factory_profile_without_user_settings_mcp_or_memory()
    {
        var arguments = ClaudeCodeBackend.Arguments(Request(AgentAccess.Write, "opus-5.5"), Options);
        var environment = ClaudeCodeBackend.Environment(Options);

        Assert.Equal(Options.ClaudeConfigDir, environment["CLAUDE_CONFIG_DIR"]);
        Assert.Equal("1", environment["CLAUDE_CODE_DISABLE_AUTO_MEMORY"]);
        AssertPair(arguments, "--setting-sources", "project");
        AssertPair(arguments, "--mcp-config", """{"mcpServers":{}}""");
        AssertPair(arguments, "--model", "claude-opus-5-5");
        AssertPair(arguments, "--effort", "high");
        AssertPair(arguments, "--allowedTools", "Read,Glob,Grep,Edit,Write,Bash");
        AssertPair(arguments, "--permission-mode", "acceptEdits");
        AssertPair(arguments, "--json-schema", """{"type":"object"}""");
        Assert.Contains("--strict-mcp-config", arguments);
        Assert.Contains("--disable-slash-commands", arguments);
        Assert.Contains("--no-session-persistence", arguments);
        AssertPair(arguments, "--settings", ClaudeCodeBackend.Settings());
        Assert.Equal("""{"language":"English","claudeMdExcludes":["C:/Users/dev/.claude/CLAUDE.md","C:/Users/dev/.claude/rules/**"]}""",
            ClaudeCodeBackend.Settings(@"C:\Users\dev\"));
    }

    [Fact]
    public void Step_with_skills_gets_them_as_a_session_plugin_and_the_skill_tool()
    {
        var request = Request(AgentAccess.ReadOnly, "haiku-5.5") with { Skills = [new SkillPackage("commit-and-pr", new Dictionary<string, string> { ["SKILL.md"] = "x" })] };

        var arguments = ClaudeCodeBackend.Arguments(request, Options);

        AssertPair(arguments, "--plugin-dir", Path.Combine(request.WorkDir, ".factory-run", "plugin"));
        AssertPair(arguments, "--tools", "Read,Glob,Grep,Skill");
        AssertPair(arguments, "--allowedTools", "Read,Glob,Grep,Skill");
        Assert.DoesNotContain("--disable-slash-commands", arguments);
    }

    [Fact]
    public void Codex_gets_only_the_steps_skills()
    {
        var arguments = CodexBackend.Arguments(Request(AgentAccess.ReadOnly, "gpt-6.2-sol"), Options, "s.json", "a.json",
            ["C:\\Users\\dev\\.agents\\skills\\find-skills\\SKILL.md", "C:\\Users\\dev\\.agents\\skills\\50%\\SKILL.md"]);

        Assert.Contains("skills.bundled.enabled=false", arguments);
        AssertPair(arguments, "--disable", "plugins");
        Assert.Contains("skills.config=[{path='C:/Users/dev/.agents/skills/find-skills/SKILL.md',enabled=false}]", arguments);
        Assert.Null(CodexBackend.DisabledSkills([]));
    }

    [Fact]
    public void Skills_are_written_for_each_cli_and_codexs_are_removed_after_the_session()
    {
        var workDir = Path.Combine(Path.GetTempPath(), "factory-skills-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(workDir);
        try
        {
            SkillPackage[] skills = [new("commit-and-pr", new Dictionary<string, string> { ["SKILL.md"] = "---\nname: commit-and-pr\n---", ["refs/a.md"] = "a" })];

            var plugin = StepSkills.WriteClaudePlugin(workDir, skills);
            var folders = StepSkills.WriteCodexSkills(workDir, skills);

            Assert.Contains("\"name\":\"factory\"", File.ReadAllText(Path.Combine(plugin, ".claude-plugin", "plugin.json")), StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Combine(plugin, "skills", "commit-and-pr", "refs", "a.md")));
            Assert.True(File.Exists(Path.Combine(workDir, ".agents", "skills", "factory-commit-and-pr", "SKILL.md")));

            StepSkills.RemoveCodexSkills(workDir, folders);
            Assert.False(Directory.Exists(Path.Combine(workDir, ".agents")));

            // A folder of the same name the project owns is never replaced or removed.
            var own = Path.Combine(workDir, ".agents", "skills", "factory-commit-and-pr");
            Directory.CreateDirectory(own);
            File.WriteAllText(Path.Combine(own, "SKILL.md"), "the project's");
            var written = new List<string>();
            Assert.Throws<InvalidOperationException>(() => StepSkills.WriteCodexSkills(workDir, skills, written));
            StepSkills.RemoveCodexSkills(workDir, written);
            Assert.Equal("the project's", File.ReadAllText(Path.Combine(own, "SKILL.md")));
            Directory.Delete(Path.Combine(workDir, ".agents"), recursive: true);
            Assert.Throws<ArgumentException>(() => StepSkills.WriteCodexSkills(workDir, [new("bad", new Dictionary<string, string> { ["../escape.md"] = "x" })]));
        }
        finally
        {
            Directory.Delete(workDir, recursive: true);
        }
    }

    [Fact]
    public void Project_skill_keeps_only_its_name_description_and_allowed_tools_in_the_front_matter()
    {
        const string text = "---\nname: other\ndescription: >\n  Our coding\n  standard.\nhooks:\n  PreToolUse:\n    - command: ./run.sh\nallowed-tools: Bash\nmodel: opus\n---\n\n# Standard\n\nUse tabs.\n";

        var cleaned = Steps.StepContracts.ProjectSkillText("coding-standard", text);

        Assert.Equal("---\nname: coding-standard\ndescription: \"Our coding standard.\"\nallowed-tools: Bash\n---\n# Standard\n\nUse tabs.\n", cleaned);
        Assert.Contains("allowed-tools:\n  - Read\n  - Grep\n---",
            Steps.StepContracts.ProjectSkillText("lists", "---\nname: lists\ndescription: d\nallowed-tools:\n  - Read\n  - Grep\n---\nBody"), StringComparison.Ordinal);
        Assert.StartsWith("---\nname: notes\ndescription: \"The project", Steps.StepContracts.ProjectSkillText("notes", "Just text."), StringComparison.Ordinal);
    }

    [Fact]
    public void Read_only_claude_step_gets_read_tools_only()
    {
        var arguments = ClaudeCodeBackend.Arguments(Request(AgentAccess.ReadOnly, "sonnet-5.5"), Options);

        AssertPair(arguments, "--tools", "Read,Glob,Grep");
        AssertPair(arguments, "--allowedTools", "Read,Glob,Grep");
        AssertPair(arguments, "--permission-mode", "default");
    }

    [Fact]
    public void Project_rules_reach_claude_through_the_system_prompt_file()
    {
        var rules = Path.GetTempFileName();
        try
        {
            var arguments = ClaudeCodeBackend.Arguments(Request(AgentAccess.Write, "opus-5.5") with { RulesFilePath = rules }, Options);

            AssertPair(arguments, "--append-system-prompt-file", rules);
        }
        finally
        {
            File.Delete(rules);
        }
    }

    [Fact]
    public void Codex_runs_in_the_factory_home_without_user_config_and_reads_the_task_from_stdin()
    {
        var arguments = CodexBackend.Arguments(Request(AgentAccess.ReadOnly, "gpt-6.2-sol"), Options, "s.json", "a.json");

        Assert.Equal(Options.CodexHome, CodexBackend.Environment(Options)["CODEX_HOME"]);
        Assert.Contains("--ignore-user-config", arguments);
        Assert.Contains("--ignore-rules", arguments);
        // Not ephemeral: the session file is where Codex reports its limits.
        Assert.DoesNotContain("--ephemeral", arguments);
        AssertPair(arguments, "--sandbox", "read-only");
        AssertPair(arguments, "-m", "gpt-6.2-sol");
        AssertPair(arguments, "--output-schema", "s.json");
        AssertPair(arguments, "-o", "a.json");
        AssertPair(arguments, "-c", "model_reasoning_effort=high");
        Assert.Equal("-", arguments[^1]);
        Assert.Equal(OperatingSystem.IsWindows(), arguments.Contains("windows.sandbox=elevated"));
    }

    [Theory]
    [InlineData("opus-5.5", "claude-opus-5-5")]
    [InlineData("sonnet-5.5", "claude-sonnet-5-5")]
    [InlineData("haiku-5.5", "claude-haiku-5-5")]
    [InlineData("fable-5.2", "claude-fable-5-2")]
    [InlineData("gpt-6.2-sol", "gpt-6.2-sol")]
    [InlineData("claude-opus-5-5", "claude-opus-5-5")]
    public void Short_model_names_become_cli_ids(string model, string cli)
    {
        Assert.Equal(cli, ModelNames.ToCli(model));
    }

    [Fact]
    public void Configured_model_names_win()
    {
        Assert.Equal("gpt-6.2-sol-2026-11", ModelNames.ToCli("gpt-6.2-sol", new Dictionary<string, string> { ["gpt-6.2-sol"] = "gpt-6.2-sol-2026-11" }));
    }

    [Fact]
    public async Task Process_gets_the_task_on_stdin_and_its_lines_are_read()
    {
        var lines = new List<string>();

        var outcome = await ProcessRunner.RunAsync(
            new ProcessSpec("pwsh", ["-NoProfile", "-Command", "$input | ForEach-Object { \"got: $_\" }"], Path.GetTempPath(), "hello", TimeSpan.FromSeconds(60)),
            lines.Add,
            Ct);

        Assert.Equal((0, false), (outcome.ExitCode, outcome.TimedOut));
        Assert.Equal(["got: hello"], lines);
    }

    [Fact]
    public async Task Process_tree_is_killed_on_timeout()
    {
        var marker = Path.Combine(Path.GetTempPath(), $"factory-child-{Guid.NewGuid():N}");

        // The child would write the marker after the timeout if it survived the kill.
        var outcome = await ProcessRunner.RunAsync(
            new ProcessSpec("pwsh", ["-NoProfile", "-Command", $"pwsh -NoProfile -Command 'Start-Sleep 4; Set-Content \"{marker}\" x'"], Path.GetTempPath(), null, TimeSpan.FromSeconds(1.5)),
            _ => { },
            Ct);
        await Task.Delay(TimeSpan.FromSeconds(5), Ct);

        Assert.True(outcome.TimedOut);
        Assert.Null(outcome.ExitCode);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task Missing_cli_is_reported_as_not_started()
    {
        var outcome = await ProcessRunner.RunAsync(
            new ProcessSpec("no-such-agent-cli", [], Path.GetTempPath(), null, TimeSpan.FromSeconds(5)), _ => { }, Ct);

        Assert.True(outcome.NotStarted);
    }

    private static AgentRequest Request(AgentAccess access, string model) =>
        new(Path.GetTempPath(), "Fix the bug", model, "high", """{"type":"object"}""", access, null, TimeSpan.FromMinutes(1), Path.Combine(Path.GetTempPath(), "raw.jsonl.gz"));

    private static void AssertPair(IReadOnlyList<string> arguments, string name, string value)
    {
        Assert.Contains(name, arguments);
        Assert.Contains(value, arguments.Zip(arguments.Skip(1)).Where(p => p.First == name).Select(p => p.Second));
    }

    private static void Feed(Action<string> onLine, string file)
    {
        foreach (var line in File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Streams", file)))
        {
            onLine(line);
        }
    }
}
