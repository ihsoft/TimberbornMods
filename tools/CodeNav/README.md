# CodeNav

CodeNav uses Roslyn to trace C# dependencies across Timberborn mods in `AllMods.sln`. It shows where a symbol
is defined, which methods call it and which projects reference it. For example, before changing a shared helper,
you can see which mods compile the same file and where they use it.

Searches cover saved code in the solution. CodeNav can also locate a game declaration in verified decompiled
sources. Calls inside the game and dependencies created at runtime can fall outside the results. Harmony and
Bindito matches are leads to inspect in the source.

Run this from the repository root to see available commands and examples.

```powershell
dotnet run --project tools/CodeNav -- help
```
