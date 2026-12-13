using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace IgorZ.CodeNav;

sealed record Query(string Op, string? Symbol = null, string? Project = null, int Limit = 25, int Offset = 0);

sealed class Navigation : IDisposable {
  /// <summary>Quick CLI reference available before loading the workspace.</summary>
  public const string Help = """
      CodeNav [--root WORKTREE] OP [Type[.Member]] [--project NAME] [--limit 1..200] [--offset N]
      status | diagnostics | def | refs | impact | callers | callees | implementations | overrides | hierarchy
      game-source | patches | bindings | batch (one JSON query per line) | mcp (stdio)

      Search mod projects in AllMods.sln by default. Use status to list projects, including tests and tools.
      Qualify ambiguous types with their namespace. Omit the symbol for status and diagnostics.
      Examples
        refs ResourceCount.AvailableStock --project Automation
        callers AutomationBehavior.AddRule --project Automation.Tests
        implementations Timberborn.TickSystem.ITickableSingleton
      """;

  static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) {
      Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
  };
  readonly SolutionSession _session;
  readonly SemaphoreSlim _gate = new(1);

  /// <summary>Bind all queries to a single, trusted Git worktree containing AllMods.sln.</summary>
  public Navigation(string root) {
    using var git = Process.Start(new ProcessStartInfo("git") {
        WorkingDirectory = root,
        ArgumentList = { "rev-parse", "--show-toplevel" },
        RedirectStandardOutput = true,
        UseShellExecute = false,
    })!;
    var top = git.StandardOutput.ReadToEnd().Trim();
    git.WaitForExit();
    var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    if (git.ExitCode != 0 || !Path.GetFullPath(top).Equals(Path.TrimEndingDirectorySeparator(root), comparison)
        || !File.Exists(Path.Combine(root, "AllMods.sln"))) {
      throw new ArgumentException("Expected an exact Git worktree root with AllMods.sln.");
    }
    _session = new SolutionSession(root);
  }

  /// <summary>Serialize queries and return a bounded JSON page or an error without stale rows.</summary>
  public async Task<(bool Ok, string Json)> RunAsync(Query query, CancellationToken token = default) {
    await _gate.WaitAsync(token);
    try {
      if (query.Limit is < 1 or > 200 || query.Offset < 0) {
        throw new ArgumentException("Expected limit 1..200 and nonnegative offset.");
      }
      var timer = Stopwatch.StartNew();
      var solution = await _session.RefreshAsync(token);
      var search = new SymbolSearch(solution, query);
      var rows = (await search.ExecuteAsync(token)).Distinct().Order(StringComparer.Ordinal).ToArray();
      var game = _session.Game;
      _session.Verify();
      var warnings = _session.Warnings;
      var result = new {
          state = warnings.Length == 0 ? "current" : "partial",
          root = _session.Root, game, projects = solution.ProjectIds.Count,
          scope = query.Op == "status" ? "solution" : query.Project ?? "mods",
          refresh = _session.Action, ms = timer.ElapsedMilliseconds, total = rows.Length,
          rows = rows.Skip(query.Offset).Take(query.Limit), warnings = warnings.Take(4),
      };
      return (true, JsonSerializer.Serialize(result, Json));
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      return (false, Error(ex));
    } finally {
      _gate.Release();
    }
  }

  static string Error(Exception ex) => JsonSerializer.Serialize(new { state = "error", error = ex.Message }, Json);

  /// <summary>Process JSON lines to EOF. A failed query sets the exit code while later queries still run.</summary>
  public async Task<int> BatchAsync() {
    var failed = false;
    while (await Console.In.ReadLineAsync() is { } line) {
      try {
        var query = JsonSerializer.Deserialize<Query>(line, Json) ?? throw new JsonException("Missing query.");
        var result = await RunAsync(query);
        Console.WriteLine(result.Json);
        failed |= !result.Ok;
      } catch (JsonException ex) {
        Console.WriteLine(Error(ex));
        failed = true;
      }
    }
    return failed ? 1 : 0;
  }

  /// <summary>Expose one read-only MCP tool over standard input and output.</summary>
  public async Task ServeAsync() {
    var tool = McpServerTool.Create(AskAsync, new McpServerToolCreateOptions {
        Name = "timberborn_code",
        Description = """
            Search saved Timberborn mod C# and referenced game symbols. Set op to def, refs, impact (files), callers,
            callees, implementations, overrides, hierarchy, game-source, patches or bindings (last two are hints).
            Use symbol like ResourceCount.AvailableStock. Optional project selects one project including tests.
            Without symbol use status (check root and projects) or diagnostics (compiler errors).
            Check root, scope, state, warnings and total before inferring absence. See tools/CodeNav/AGENTS.md.
            """,
        ReadOnly = true,
        Destructive = false,
        OpenWorld = false,
    });
    var options = new McpServerOptions {
        ServerInfo = new() { Name = "CodeNav", Version = "1.0.0" },
        ToolCollection = [tool],
    };
    await using var server = McpServer.Create(new StdioServerTransport(options), options);
    await server.RunAsync();
  }

  async Task<CallToolResult> AskAsync(
      string op, string? symbol = null, string? project = null, int limit = 25, int offset = 0,
      CancellationToken token = default) {
    var result = await RunAsync(new Query(op, symbol, project, limit, offset), token);
    return new CallToolResult { Content = [new TextContentBlock { Text = result.Json }], IsError = !result.Ok };
  }

  /// <inheritdoc/>
  public void Dispose() {
    _session.Dispose();
    _gate.Dispose();
  }
}
