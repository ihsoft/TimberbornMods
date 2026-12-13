using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace IgorZ.CodeNav;

static class GameSource {
  /// <summary>Find declarations by name after checking the decompiler manifest against the installed DLL.</summary>
  public static IEnumerable<string> Locate(string root, ISymbol symbol) {
    var assembly = symbol.ContainingAssembly.Name;
    if (!assembly.StartsWith("Timberborn.")) {
      throw new ArgumentException("Use def for solution symbols. Expected a Timberborn assembly.");
    }
    var cache = Path.Combine(root, "_DecompiledGame");
    var gameRoot = Path.Combine(root, "Dependencies/GameRoot");
    var game = Path.Combine(gameRoot, "Timberborn_Data/StreamingAssets");
    var version = File.ReadAllText(Path.Combine(game, "Version.txt")).Trim();
    using var numbers = JsonDocument.Parse(File.ReadAllText(Path.Combine(game, "VersionNumbers.json")));
    using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(cache, "generation-provenance.json")));
    var data = manifest.RootElement;
    var identity = data.GetProperty("Game");
    var dll = $"Timberborn_Data/Managed/{assembly}.dll";
    var current = numbers.RootElement.GetProperty("CurrentVersion").GetString();
    using var stream = File.OpenRead(Path.Combine(gameRoot, dll));
    var hash = Convert.ToHexStringLower(SHA256.HashData(stream));
    var covered = data.GetProperty("Inputs").EnumerateArray().Any(i =>
        i.GetProperty("Path").GetString() == dll && i.GetProperty("Sha256").GetString() == hash);
    if (data.GetProperty("ResourceKind").GetString() != "DecompiledGameAssemblies"
        || data.GetProperty("SchemaVersion").GetInt32() != 1 || !covered
        || identity.GetProperty("VersionText").GetString() != version
        || identity.GetProperty("CurrentVersion").GetString() != current) {
      throw new IOException($"Unverified {assembly} for {version}. Refresh with tools/decompile-game.ps1.");
    }
    var type = symbol as INamedTypeSymbol ?? symbol.ContainingType;
    var found = false;
    foreach (var file in Directory.EnumerateFiles(Path.Combine(cache, assembly), "*.cs", SearchOption.AllDirectories)) {
      var source = File.ReadAllText(file);
      if (!source.Contains(type.Name)) {
        continue;
      }
      var tree = CSharpSyntaxTree.ParseText(source);
      foreach (var declaration in tree.GetRoot().DescendantNodes().OfType<BaseTypeDeclarationSyntax>()) {
        if (declaration.Identifier.ValueText != type.Name) {
          continue;
        }
        var ns = declaration.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault()?.Name.ToString();
        if (ns != type.ContainingNamespace.ToDisplayString()) {
          continue;
        }
        var nodes = symbol is INamedTypeSymbol
            ? new SyntaxNode[] { declaration }
            : declaration.ChildNodes().Where(n => MemberName(n, symbol.Name)).ToArray();
        foreach (var node in nodes) {
          var line = node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
          found = true;
          var label = symbol is INamedTypeSymbol ? type.ToString() : $"{type}.{symbol.Name}";
          yield return $"{Path.GetRelativePath(root, file).Replace('\\', '/')}:{line} {label}";
        }
      }
    }
    if (!found) {
      throw new IOException("No matching declaration in verified assembly. Check decompiled source manually.");
    }
  }

  static bool MemberName(SyntaxNode node, string name) => node switch {
      MethodDeclarationSyntax method => method.Identifier.ValueText == name,
      PropertyDeclarationSyntax property => property.Identifier.ValueText == name,
      BaseFieldDeclarationSyntax field => field.Declaration.Variables.Any(v => v.Identifier.ValueText == name),
      EventDeclarationSyntax ev => ev.Identifier.ValueText == name,
      EnumMemberDeclarationSyntax member => member.Identifier.ValueText == name,
      _ => false,
  };
}
