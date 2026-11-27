<p align="center">
  <a href="./README.md"><img src="./docs/assets/language-en-active.svg" width="112" height="28" alt="English (current language)"></a>
  <a href="./README.ru.md"><img src="./docs/assets/language-ru.svg" width="112" height="28" alt="Русский"></a>
</p>

<p align="center"><img src="./Tools/vscode-salamander/icons/salamander-128.png" width="88" height="88" alt=""></p>

<h1 align="center">Salamander</h1>

<p align="center"><strong>A scripting language for game logic and mods</strong></p>

Salamander is a statically typed language inspired by Warcraft III triggers and Arma mission scripts. Use it to script encounters, quests, and abilities, or to define game content such as items and spells. The C# compiler and bytecode VM run independently of Unity. A Unity adapter handles events, ticks, and module loading.

## Quick start

Run the console demo from the repository root with the .NET 8 SDK.

```sh
dotnet run --project Examples/DemoHost -- Examples/mymod
```

The demo compiles the [sample module](./Examples/mymod), then simulates an ambush and a boss fight. The [C# demo host](./Examples/DemoHost/Program.cs) shows how to register an API, compile scripts, and raise events without Unity.

## A Salamander script

This trigger spawns a goblin scout two seconds after the battle starts. The [Unity RPG example](./Examples/UnityRpg) registers `OnBattleStarted`, `BattleApi`, and `Team`. While the trigger waits, the game and other handlers can keep running.

```sal
trigger ScoutReinforcements
{
    event OnBattleStarted()
    {
        wait 2.0;
        BattleApi.SpawnUnit("Goblin Scout", Team.Monsters, 45.0, 6.0);
    }
}
```

A module contains a `module.json` manifest and the `.sal` files listed in it, in source order. Save the trigger to `src/reinforcements.sal` and the manifest below to `module.json` at the root of the module directory.

```json
{
  "name": "reinforcements",
  "version": "1.0.0",
  "apiVersion": 1,
  "execution": "cooperative",
  "sources": ["src/reinforcements.sal"]
}
```

## Unity integration

1. Copy [Dsl.Core](./Dsl.Core) and [Dsl.Unity](./Dsl.Unity) into your project's `Assets/Salamander/`. The runtime requires no external Unity packages.
2. Derive a component from `ScriptHostBootstrap` and register your game's events, types, and functions in `ConfigureHost` with `HostBuilder`. See [RpgSimulation.cs](./Examples/UnityRpg/RpgSimulation.cs) for a complete example.
3. On desktop, place modules under `Assets/StreamingAssets/Scripts/` for file loading and hot reload. For WebGL or Android builds, embed modules in the scene as `TextAsset` files or supply them through `SourceProvider`.
4. Use **Export API manifest** on the bootstrap component to generate `salamander-api.json`. The checker and editor integrations use it to validate scripts and complete names from your game API.

To try the RPG example after step 1, copy its [host component](./Examples/UnityRpg/RpgSimulation.cs) and [StreamingAssets folder](./Examples/UnityRpg/StreamingAssets) into `Assets/`. Add `RpgSimulation` to a GameObject and enter Play mode to see the battle in the Unity Console.

## Features

- **Events and content.** Global triggers, entity-bound listeners, and host-defined archetypes for content such as spells, items, and configuration.
- **Execution modes.** Cooperative fibers support `wait`, `wait until`, and `spawn`. In synchronous modules, handlers run to completion. Synchronous modules can also opt out of script state.
- **Mod dependencies and overrides.** Modules declare their load dependencies and can layer changes with `before`, `after`, and `replace`. Quarantine can exclude broken modules or individual source files.
- **Hot reload and save states.** Compatible function-body edits can preserve running state. Binary snapshots can capture script state, including suspended fibers.
- **Diagnostics and editor support.** English and Russian diagnostics with stable codes, an LSP server, and an optional UI Toolkit editor that can run inside a Unity build.

## Tools and documentation

Check the bundled mod against its API manifest and run the .NET test suite from the repository root.

```sh
dotnet run --project Tools/DslCheck -- modkit/mods --language en
dotnet test Tools/DslTests
```

| Resource | What it covers |
| --- | --- |
| [Unity integration guide](./INTEGRATION.md) | Module loading, embedding scripts in scenes, save states, and the in-game editor (in Russian) |
| [Language and runtime reference](./docs/reference.ru.md) | Syntax, host bindings, module overrides, and runtime behavior (in Russian) |
| [Execution budgets and statistics](./STATS.md) | Instruction limits, metrics, and profiling (in Russian) |
| [Mod kit](./modkit) | Sample mod, API manifest, and a workspace for mod authors |
| [LSP server](./Tools/DslLsp) | Editor setup for [VS Code](./Tools/vscode-salamander), [Rider](./Tools/rider/README-Rider.md), and [Sublime Text](./Tools/sublime-salamander) |
