using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;

namespace IgorZ.CodeNav;

sealed class SymbolSearch(Solution solution, Query query) {
  readonly string _root = Path.GetDirectoryName(solution.FilePath!)!;
  readonly List<string> _rows = [];
  readonly List<Project> _projects = solution.Projects.Where(p => query.Project == null
      ? !p.Name.EndsWith(".Tests") && !p.FilePath!.Replace('\\', '/').Contains("/tools/")
      : p.Name.Equals(query.Project, StringComparison.OrdinalIgnoreCase)).ToList();

  /// <summary>Resolve a query inside the selected projects, returning unpaged rows with project context.</summary>
  public async Task<List<string>> ExecuteAsync(CancellationToken token) {
    if (_projects.Count == 0) {
      throw new ArgumentException($"No matching project '{query.Project}'. Use status.");
    }
    if (query.Op == "status") {
      return solution.Projects.Select(p => $"{p.Name} {p.DocumentIds.Count} docs {Relative(p.FilePath!)}").ToList();
    }
    if (query.Op == "diagnostics") {
      foreach (var project in _projects) {
        var compilation = await project.GetCompilationAsync(token);
        foreach (var d in compilation!.GetDiagnostics(token).Where(d => d.Severity == DiagnosticSeverity.Error)) {
          _rows.Add($"{project.Name} {Position(d.Location)} {d.Id} {d.GetMessage()}");
        }
      }
      return _rows;
    }
    if (string.IsNullOrWhiteSpace(query.Symbol)) {
      throw new ArgumentException("Supply Type or Type.Member. Run help for examples.");
    }
    if (query.Op is "patches" or "bindings") {
      return await CandidatesAsync(query.Symbol, token);
    }
    var targets = await ResolveAsync(query.Symbol, token);
    foreach (var symbol in targets) {
      switch (query.Op) {
        case "def":
          Describe(symbol);
          break;
        case "game-source":
          _rows.AddRange(GameSource.Locate(_root, symbol));
          break;
        case "refs":
        case "impact":
          await ReferencesAsync(symbol, token);
          break;
        case "callers":
          foreach (var caller in await SymbolFinder.FindCallersAsync(symbol, solution, token)) {
            foreach (var location in caller.Locations) {
              AddLocation(location, caller.CallingSymbol.ToDisplayString());
            }
          }
          break;
        case "callees":
          await CalleesAsync(symbol, token);
          break;
        case "implementations":
          var implementations = symbol is INamedTypeSymbol { TypeKind: TypeKind.Class } type
              ? await SymbolFinder.FindDerivedClassesAsync(type, solution, cancellationToken: token)
              : await SymbolFinder.FindImplementationsAsync(symbol, solution, cancellationToken: token);
          foreach (var item in implementations) {
            DescribeSource(item);
          }
          break;
        case "overrides":
          foreach (var item in await SymbolFinder.FindOverridesAsync(symbol, solution, cancellationToken: token)) {
            DescribeSource(item);
          }
          break;
        case "hierarchy":
          var current = symbol as INamedTypeSymbol ?? symbol.ContainingType;
          for (var parent = current.BaseType; parent != null; parent = parent.BaseType) {
            _rows.Add($"{current} : {parent}");
            current = parent;
          }
          foreach (var contract in (symbol as INamedTypeSymbol ?? symbol.ContainingType).AllInterfaces) {
            _rows.Add($"interface {contract}");
          }
          break;
        default:
          throw new ArgumentException($"Unknown operation '{query.Op}'. Run help.");
      }
    }
    return _rows;
  }

  async Task<List<ISymbol>> ResolveAsync(string name, CancellationToken token) {
    var types = new List<INamedTypeSymbol>();
    var dot = name.LastIndexOf('.');
    var prefix = dot < 0 ? name : name[..dot];
    var keys = new HashSet<string> { name.Split('.').Last(), prefix.Split('.').Last() };
    var scanned = new HashSet<string>();
    var scope = _projects.AsEnumerable();
    if (query.Project != null && query.Op is "refs" or "impact" or "callers" or "implementations" or "overrides") {
      var graph = solution.GetProjectDependencyGraph();
      var dependencies = graph.GetProjectsThatThisProjectTransitivelyDependsOn(_projects[0].Id);
      scope = scope.Concat(dependencies.Select(id => solution.GetProject(id)!));
    }
    foreach (var project in scope) {
      var c = await project.GetCompilationAsync(token) ?? throw new InvalidOperationException(project.Name);
      types.AddRange(c.GetSymbolsWithName(keys.Contains, SymbolFilter.Type, token).OfType<INamedTypeSymbol>());
      foreach (var assembly in c.SourceModule.ReferencedAssemblySymbols) {
        if (!assembly.Name.StartsWith("Timberborn.") || !scanned.Add(assembly.Identity.ToString())
            || !assembly.TypeNames.Any(keys.Contains)) {
          continue;
        }
        types.AddRange(FindTypes(assembly.GlobalNamespace, keys));
      }
    }
    bool Matches(INamedTypeSymbol t, string key) => t.Name == key || $"{t.ContainingNamespace}.{t.Name}" == key
        || t.ToDisplayString() == key;
    var exact = types.Where(t => Matches(t, name)).ToList();
    var candidates = exact.Count > 0 ? exact : types.Where(t => Matches(t, prefix)).ToList();
    var names = candidates.Select(t => t.ToDisplayString()).Distinct().ToArray();
    if (names.Length > 1) {
      throw new ArgumentException("Qualify the type or select --project: " + string.Join(", ", names.Take(10)));
    }
    var result = exact.Count > 0
        ? exact.Cast<ISymbol>().ToList()
        : candidates.SelectMany(t => t.GetMembers(name[(dot + 1)..])).ToList();
    if (result.Count == 0) {
      throw new ArgumentException($"No symbol '{name}' in scope. Check status, qualification and project.");
    }
    return result;
  }

  static IEnumerable<INamedTypeSymbol> FindTypes(INamespaceSymbol ns, HashSet<string> names) {
    foreach (var name in names) {
      foreach (var type in ns.GetTypeMembers(name)) {
        yield return type;
      }
    }
    foreach (var child in ns.GetNamespaceMembers()) {
      foreach (var type in FindTypes(child, names)) {
        yield return type;
      }
    }
  }

  async Task ReferencesAsync(ISymbol symbol, CancellationToken token) {
    var refs = await SymbolFinder.FindReferencesAsync(symbol, solution, token);
    foreach (var reference in refs.SelectMany(r => r.Locations)) {
      if (!_projects.Contains(reference.Document.Project)) {
        continue;
      }
      if (query.Op == "impact") {
        _rows.Add($"{reference.Document.Project.Name} {Relative(reference.Document.FilePath!)}");
      } else {
        AddLocation(reference.Location, symbol.ToDisplayString());
      }
    }
  }

  async Task CalleesAsync(ISymbol symbol, CancellationToken token) {
    if (symbol.DeclaringSyntaxReferences.Length == 0) {
      throw new ArgumentException("No source body in solution. Use game-source for game DLLs.");
    }
    foreach (var reference in symbol.DeclaringSyntaxReferences) {
      var node = await reference.GetSyntaxAsync(token);
      var model = await solution.GetDocument(node.SyntaxTree)!.GetSemanticModelAsync(token);
      foreach (var call in node.DescendantNodes().Where(n => n is InvocationExpressionSyntax
                   or BaseObjectCreationExpressionSyntax)) {
        var target = model!.GetSymbolInfo(call, token).Symbol;
        AddLocation(call.GetLocation(), target?.ToDisplayString() ?? $"unresolved {call}");
      }
    }
  }

  async Task<List<string>> CandidatesAsync(string name, CancellationToken token) {
    var key = name.Split('.').Last();
    var pattern = new Regex($@"\b{Regex.Escape(key)}\b");
    var patch = query.Op == "patches";
    foreach (var document in _projects.SelectMany(p => p.Documents)) {
      var text = await document.GetTextAsync(token);
      var source = text.ToString();
      if (!source.Contains(key, StringComparison.Ordinal)) {
        continue;
      }
      if (patch && !source.Contains("Harmony") && !source.Contains("AccessTools")) {
        continue;
      }
      foreach (var line in text.Lines) {
        var value = line.ToString().Trim();
        if (!pattern.IsMatch(value) || value.StartsWith("//")) {
          continue;
        }
        if (patch ? !value.Contains("Patch") && !value.Contains("AccessTools") && !value.Contains("nameof")
            : !value.Contains("Bind")) {
          continue;
        }
        _rows.Add($"candidate {document.Project.Name} {Relative(document.FilePath!)}:{line.LineNumber + 1} {value}");
      }
    }
    return _rows;
  }

  void Describe(ISymbol symbol) {
    if (symbol.Locations.Any(l => l.IsInSource)) {
      DescribeSource(symbol);
    } else {
      _rows.Add($"metadata {symbol.ContainingAssembly.Name} {symbol.ToDisplayString()}");
    }
  }

  void DescribeSource(ISymbol symbol) {
    foreach (var location in symbol.Locations.Where(l => l.IsInSource)) {
      AddLocation(location, symbol.ToDisplayString());
    }
  }

  void AddLocation(Location location, string text) {
    if (location.SourceTree != null && solution.GetDocument(location.SourceTree) is { } doc
        && _projects.Contains(doc.Project)) {
      _rows.Add($"{doc.Project.Name} {Position(location)} {text}");
    }
  }

  string Position(Location location) {
    var span = location.GetLineSpan();
    var start = span.StartLinePosition;
    return span.IsValid ? $"{Relative(span.Path)}:{start.Line + 1}:{start.Character + 1}" : "-";
  }

  string Relative(string path) => Path.GetRelativePath(_root, path).Replace('\\', '/');
}
