using Microsoft.Build.Locator;

namespace IgorZ.CodeNav;

static class Program {
  static async Task<int> Main(string[] args) {
    try {
      if (args is [] or ["help"] or ["-h"] or ["--help"]) {
        Console.WriteLine(Navigation.Help);
        return 0;
      }
      var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
      if (args is ["--root", var path, .. var rest]) {
        root = Path.GetFullPath(path);
        args = rest;
      }
      using var app = new Navigation(root);
      if (args is ["server"]) {
        MSBuildLocator.RegisterDefaults();
        await app.RunServerAsync();
        return 0;
      }
      if (args is ["server-info"] or ["server-stop"]) {
        Console.WriteLine(await app.ControlAsync(args[0] == "server-stop"));
        return 0;
      }
      if (args is ["mcp"]) {
        await app.ServeAsync();
        return 0;
      }
      if (args is ["batch"]) {
        return await app.BatchAsync();
      }
      var query = Parse(args);
      var reply = await app.RunAsync(query);
      Console.WriteLine(reply.Json);
      return reply.Ok ? 0 : 1;
    } catch (Exception ex) {
      Console.Error.WriteLine(ex.Message);
      return 2;
    }
  }

  static Query Parse(string[] args) {
    if (args.Length == 0) {
      throw new ArgumentException(Navigation.Help);
    }
    string? symbol = null;
    string? project = null;
    var limit = 25;
    var offset = 0;
    for (var i = 1; i < args.Length; i++) {
      switch (args[i]) {
        case "--project" when i + 1 < args.Length:
          project = args[++i];
          break;
        case "--limit" when i + 1 < args.Length:
          limit = int.Parse(args[++i]);
          break;
        case "--offset" when i + 1 < args.Length:
          offset = int.Parse(args[++i]);
          break;
        default:
          if (symbol != null || args[i].StartsWith('-')) {
            throw new ArgumentException($"Unexpected argument {args[i]}. Run help.");
          }
          symbol = args[i];
          break;
      }
    }
    return new Query(args[0], symbol, project, limit, offset);
  }
}
