# C# Dependency Lookup With CodeNav

From the trusted checkout root, replace the example with an exact `Type` or `Type.Member`:

```powershell
dotnet run --project tools/CodeNav -- refs ResourceCount.AvailableStock
```

No MCP setup is required. If `timberborn_code` is already connected to the intended checkout, use
`{"op":"refs","symbol":"ResourceCount.AvailableStock"}` directly. Use `rg` for literal text, assets and files
outside the solution.

## Choose the query

Replace everything after `--` in the command above. Qualify ambiguous types with their namespace.

| Question | Arguments |
| --- | --- |
| Where is a symbol defined or linked? | `def UiFactory` |
| Who calls this method? | `callers AutomationBehavior.AddRule` |
| Which projects and files reference this type? | `impact WaterOutput` |
| Where is the game declaration? | `game-source ResourceCount.AvailableStock` |
| Which tests reference this method? | `refs AutomationBehavior.AddRule --project Automation.Tests` |

The default scope is mod projects in `AllMods.sln`, not tests. Use `status` to check loaded projects and
`--project NAME` after the query to select one (MCP: `project`). Use `help` for other CLI operations.
For another trusted worktree, put `--root <absolute-path>` before the operation. A running MCP server cannot switch roots.

## Interpret results

- Check `root`, `scope`, `state`, warnings and `total`. Only saved files count. Retry after concurrent edits settle.
  `total` is before paging; use e.g. `--limit 25 --offset 25` for the second page. Open the reported source before editing.
- `current` does not prove compilation. For `partial` or `error`, check project membership, references and restore;
  use e.g. `diagnostics --project Automation` for compiler errors. A partial query can exit successfully.
- `refs` and `impact` show static references, not transitive runtime effects. Overloads are grouped and linked files
  may appear per project. Check reflection and event dispatch separately. Harmony `patches` and Bindito `bindings`
  are text hints, not proof of a dependency or its absence.
- `game-source` needs the target worktree's verified decompiled cache. Follow the root generated-reference rules;
  solution queries do not search callers inside decompiled game files.

See [README.md](README.md) for setup, batch queries or troubleshooting, not as a prerequisite for a routine lookup.
