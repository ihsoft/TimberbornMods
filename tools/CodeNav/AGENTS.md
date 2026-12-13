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
| What does this method call or construct? | `callees AutomationService.Tick --project Automation` |
| Which projects and files reference this type? | `impact WaterOutput` |
| Who implements or derives from a type? | `implementations ITickableSingleton` |
| Who overrides a member? | `overrides AutomationActionBase.CloneDefinition` |
| What are its bases and interfaces? | `hierarchy AdjustableWaterOutput` |
| Where is the game declaration? | `game-source ResourceCount.AvailableStock` |
| Which tests reference this method? | `refs AutomationBehavior.AddRule --project Automation.Tests` |
| Where might Harmony patch this type? | `patches TransmitterSelector --project Automation` |
| Where might Bindito register this service? | `bindings AutomationService` |

The default scope is mod projects in `AllMods.sln`, not tests. Use `status` to check loaded projects and
`--project NAME` after the query to select one (MCP: `project`). Use `help` for other CLI operations.
For another trusted worktree, put `--root <absolute-path>` before the operation. A running MCP server cannot switch roots.

## Interpret results

- Check `root`, `scope`, `state`, warnings and `total`. Only saved files count. Retry after concurrent edits settle.
  `total` counts unique rows before paging. Use `--limit 25 --offset 25` for page two (default 25, maximum 200).
  Open the reported source before editing.
- `current` does not prove compilation. For `partial` or `error`, check project membership, references and restore;
  use e.g. `diagnostics --project Automation` for compiler errors. A partial query can exit successfully.
- `refs` and `impact` show static references, not transitive runtime effects. Overloads are grouped and linked files
  may appear per project. `callees` includes explicit calls and object creation inside nested bodies. Check reflection
  and event dispatch separately. Harmony `patches` and Bindito `bindings` match text by the last name segment;
  inspect the actual target. Neither hints nor partial results establish absence.
- `game-source` needs the target worktree's verified decompiled cache. Follow the root generated-reference rules;
  solution queries do not search callers inside decompiled game files.

## Reuse the solution for multiple queries

After a default Debug build, send one JSON object per line in PowerShell:

```powershell
@'
{"op":"def","symbol":"AutomationBehavior"}
{"op":"callers","symbol":"AutomationBehavior.AddRule","limit":5}
{"op":"refs","symbol":"AutomationBehavior.AddRule","project":"Automation.Tests"}
'@ | dotnet tools/CodeNav/bin/Debug/net10.0/CodeNav.dll batch
```

Batch returns one result per line and continues after errors. MCP uses the same query fields: `op`, `symbol`
(omit for `status` and `diagnostics`), optional `project`, `limit` and `offset`. CLI exit codes: 0 completed
(possibly partial), 1 failed query, 2 argument or startup failure.

## Setup and troubleshooting

- Use a trusted Git worktree with Git, the .NET 10 SDK, `Dependencies/GameRoot` and restored solution dependencies.
  MSBuild evaluates project files, can write build intermediates and needs local build-host pipes. For a fresh
  checkout run `dotnet restore AllMods.sln`, then `dotnet build tools/CodeNav`. No Unity launch or mod install is needed.
- If the build host starts but cannot connect to its pipe in a sandbox, check whether the host allows local pipes.
  Retry the same query in an approved environment before changing project files or dependencies.
- CLI and MCP default to the worktree containing the built tool. For an unknown symbol, check `status`, spelling,
  namespace and project scope. Diagnostics are design-time checks, not a replacement for the required build or tests.
- In batch and MCP, `refresh` reports `reuse`, `updated N` for changed sources across linked projects, or `reload`
  for membership or configuration changes. Restart after SDK, environment or external MSBuild import changes.
  No manual index rebuild is needed.
- For optional MCP setup, use a checkout-specific stdio server: `dotnet` with the absolute path returned by
  `(Resolve-Path tools/CodeNav/bin/Debug/net10.0/CodeNav.dll).Path` and `mcp` as separate arguments. To target another
  trusted worktree, insert `--root <absolute-path>` before `mcp`. Confirm the root with `{"op":"status"}`.
- After tool changes, rebuild and restart the server. Run `pwsh -NoProfile -File tools/CodeNav/test.ps1`
  (PowerShell 7.4+) to check MCP and refresh behavior in a temporary two-project Git fixture.
