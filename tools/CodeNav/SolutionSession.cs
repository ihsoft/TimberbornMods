using System.Security.Cryptography;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;

namespace IgorZ.CodeNav;

sealed class SolutionSession(string root) : IDisposable {
  static readonly StringComparer Paths = OperatingSystem.IsWindows()
      ? StringComparer.OrdinalIgnoreCase
      : StringComparer.Ordinal;

  MSBuildWorkspace? _workspace;
  Solution? _solution;
  Dictionary<string, string> _inputs = new(Paths);

  /// <summary>Absolute root used for all relative result paths.</summary>
  public string Root => root;

  /// <summary>Installed game identity for the selected worktree.</summary>
  public string Game => File.ReadAllText(
      Path.Combine(root, "Dependencies/GameRoot/Timberborn_Data/StreamingAssets/Version.txt")).Trim();
  /// <summary>How the most recent query synchronized with disk.</summary>
  public string Action { get; private set; } = "";

  /// <summary>Workspace load issues that can invalidate negative results.</summary>
  public string[] Warnings => _workspace!.Diagnostics.Select(d => d.Message).Distinct().ToArray();

  /// <summary>Refresh linked documents together or reopen the solution when project inputs change.</summary>
  public async Task<Solution> RefreshAsync(CancellationToken token) {
    var current = Capture(_solution);
    var changed = current.Keys.Where(p => !_inputs.TryGetValue(p, out var hash) || current[p] != hash).ToList();
    if (_solution == null || current.Count != _inputs.Count || changed.Any(NeedsReload)) {
      await ReloadAsync(_solution == null ? current : Capture(null), token);
    } else {
      var next = _solution;
      foreach (var path in changed) {
        using var stream = File.OpenRead(path);
        var text = SourceText.From(stream);
        // Each linked source has one DocumentId per consuming project.
        next = next.WithDocumentText(next.GetDocumentIdsWithFilePath(path), text);
      }
      _solution = next;
      _inputs = current;
      Action = changed.Count == 0 ? "reuse" : $"updated {changed.Count}";
    }
    return _solution!;
  }

  bool NeedsReload(string path) {
    return !_inputs.ContainsKey(path) || !File.Exists(path) || !path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
        || _solution!.GetDocumentIdsWithFilePath(path).IsEmpty;
  }

  async Task ReloadAsync(Dictionary<string, string> before, CancellationToken token) {
    Dispose();
    var workspace = MSBuildWorkspace.Create();
    _workspace = workspace;
    try {
      var solution = await workspace.OpenSolutionAsync(Path.Combine(root, "AllMods.sln"), cancellationToken: token);
      if (solution.ProjectIds.Count == 0) {
        throw new InvalidOperationException("AllMods.sln loaded no projects.");
      }
      _solution = solution;
      // Compare both sides of the project globs. Loading can generate additional files in obj/.
      _inputs = Capture(solution, before);
      Action = "reload";
    } catch {
      Dispose();
      throw;
    }
  }

  /// <summary>Reject the result and discard the workspace if the query raced a change.</summary>
  public void Verify() {
    var after = Capture(_solution);
    if (after.Count != _inputs.Count || after.Any(p => _inputs.GetValueOrDefault(p.Key) != p.Value)) {
      Dispose();
      throw new IOException("Inputs changed during the query. Retry on a stable snapshot.");
    }
  }

  static bool IsSourceInput(string path) {
    return path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".csproj")
        || path.EndsWith(".sln") || path.EndsWith(".props") || path.EndsWith(".targets");
  }

  Dictionary<string, string> Capture(Solution? solution, Dictionary<string, string>? before = null) {
    var inputs = new Dictionary<string, string>(Paths);
    void Add(string path, bool metadata = false) {
      if (inputs.ContainsKey(path)) {
        return;
      }
      var info = new FileInfo(path);
      if (!info.Exists) {
        inputs[path] = "missing";
      } else if (metadata) {
        inputs[path] = $"{info.Length}/{info.LastWriteTimeUtc.Ticks}";
      } else {
        using var stream = File.OpenRead(path);
        inputs[path] = Convert.ToHexString(SHA256.HashData(stream));
      }
    }

    foreach (var path in Directory.EnumerateFiles(root)) {
      if (IsSourceInput(path) || Path.GetFileName(path) is "global.json" or ".editorconfig") {
        Add(path);
      }
    }
    foreach (var directory in Directory.EnumerateDirectories(root)) {
      var name = Path.GetFileName(directory);
      if (name.StartsWith('.') || name.StartsWith('_') || name is "Dependencies" or "ModsUnityProject"
          || File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)) {
        continue;
      }
      if (name is not ("tools" or "TimberDev" or "UnityDevLite" or "TestSupport")
          && !Directory.EnumerateFiles(directory, "*.csproj").Any()) {
        continue;
      }
      foreach (var file in SourceFiles(directory)) {
        Add(file);
      }
    }
    var game = Path.Combine(root, "Dependencies/GameRoot/Timberborn_Data");
    Add(Path.Combine(game, "StreamingAssets/Version.txt"));
    Add(Path.Combine(game, "StreamingAssets/VersionNumbers.json"));
    foreach (var dll in Directory.EnumerateFiles(Path.Combine(game, "Managed"), "*.dll")) {
      Add(dll);
    }
    if (before != null
        && (inputs.Count != before.Count || inputs.Any(p => before.GetValueOrDefault(p.Key) != p.Value))) {
      throw new IOException("Inputs changed while loading the solution. Retry.");
    }
    if (solution != null) {
      foreach (var project in solution.Projects) {
        Add(project.FilePath!);
        Add(Path.Combine(Path.GetDirectoryName(project.FilePath!)!, "obj/project.assets.json"));
        foreach (var doc in project.Documents.Cast<TextDocument>().Concat(project.AdditionalDocuments)
                     .Concat(project.AnalyzerConfigDocuments)) {
          if (doc.FilePath != null) {
            Add(doc.FilePath);
          }
        }
        foreach (var reference in project.MetadataReferences.OfType<PortableExecutableReference>()) {
          if (reference.FilePath != null) {
            // Game DLLs were already hashed above. Stamp SDK, package and publicizer outputs.
            Add(reference.FilePath, metadata: true);
          }
        }
      }
    }
    return inputs;
  }

  static IEnumerable<string> SourceFiles(string directory) {
    foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos()) {
      if (entry is DirectoryInfo child) {
        if (child.Name is "bin" or "obj" or "graphify-out" || child.Attributes.HasFlag(FileAttributes.ReparsePoint)) {
          continue;
        }
        foreach (var file in SourceFiles(child.FullName)) {
          yield return file;
        }
      } else if (IsSourceInput(entry.FullName) || entry.Name == ".editorconfig") {
        yield return entry.FullName;
      }
    }
  }

  /// <inheritdoc/>
  public void Dispose() {
    _solution = null;
    _workspace?.Dispose();
    _workspace = null;
  }
}
