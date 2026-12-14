# WUWAScope — Contributor guide

WUWAScope is a local, cross-platform desktop lab built with C# (.NET 10) and Avalonia UI.
The desktop shell and 11 scenarios already exist. Start from the working app.
Phase 3 lab tools are planned; follow the user's task when choosing what to build.

## Before editing

1. Read [README.md](README.md) and [the product spec](docs/PRODUCT_SPEC.md) in full.
   Use the README for launch flags and the roadmap, and the spec for expected behavior and acceptance checks.
2. Check `git status` and inspect the relevant code and tests. Preserve unrelated work.
   If the docs and code disagree, verify the behavior and flag the difference.
3. Before a major change, share a short plan covering files, expected behavior and tests.
   Start with one small change that works end to end. Explain any assumptions.
4. Write documentation and UI text in plain English. Explain technical terms when first used.
   Keep nullable checks enabled, address warnings and justify new dependencies.

## Where to work

Paths below are relative to `src/` unless noted.

| Task | Start here |
| --- | --- |
| Change a simulation rule | `WUWAScope.Simulation/Engine/` contains one engine per scenario. `DiscreteEventSimulationEngine.cs` runs Task Scheduling. |
| Change actions or state | `WUWAScope.Simulation/Contracts/ISimulationEngine.cs` defines the interface, actions and configuration. Shared records and enums live in `Models/` in the same project. |
| Add or rename a scenario | Match the ID in `Engine/ScenarioFactory.cs` and `ScenarioCatalog.All` in `Stubs/PrototypeStubEngine.cs` in the simulation project. The app uses this catalog even though the prototype engine is separate. Check the scenario picker, actions, inspector and launch flags. |
| Trace startup and playback | `WUWAScope.App/App.axaml.cs` starts Task Scheduling and reads launch flags. `Views/MainWindow.axaml.cs` passes frame time and input to `ViewModels/MainWindowViewModel.cs`. |
| Change the workspace | In `WUWAScope.App/`, edit `Views/MainWindow.axaml` for layout and `Controls/IsometricTopologyCanvas.cs` for drawing and pointer interaction. Keep state mapping in the ViewModel. |
| Verify behavior | `tests/WUWAScope.Simulation.Tests/` covers engines. `tests/WUWAScope.App.Tests/` covers ViewModel interactions. Both use xUnit. |

## Rules every change must preserve

- **Keep simulation independent.** No Avalonia, UI threads, rendering, wall-clock time or live I/O in the engine. Keep any future live adapters separate. Stay focused on local simulation.
- **Make runs repeatable.** The same settings, seed and ordered actions must produce the same event log and outcome. Order queued work by simulated time, then insertion sequence. Reset restores the starting state. Keep past snapshots and events intact.
- **Show cause and effect.** Use typed actions and stable IDs. Record each meaningful change with event ID, simulated time, sequence, type, source, target and cause where applicable, and structured details. Make delay, drop and retry rules explicit.
- **Keep playback honest.** Pause freezes simulated time. Step processes one event if available. Speed affects only playback. Animate packets between their simulated send and delivery times. Derive status, history and metrics from engine state; label numbers **Simulated** and explain calculations.
- **Preserve Task Scheduling guarantees.** A crashed worker cannot take new work until recovery. The coordinator detects missed heartbeats after a timeout. Requeue lost work with a higher attempt number. Accept at most one final result per task and ignore outdated replies. Keep task counts consistent with state. Retries do not guarantee exactly-once execution.
- **Preserve navigation.** Keep the top controls, Explorer, 2.5D canvas with action dock, and Story panel (Packet Flow / Node Info) in sync. `Cluster → Node → Module` and `Esc` must preserve playback and state. Use original visuals, readable contrast, visible keyboard focus, text or icons alongside color, and layouts that work at smaller sizes and high display scales.

## Theory and teaching models

Start with the [course notes index](https://github.com/johnson931128/Distributed-System/blob/main/notes/README.md).
Read the relevant section before claiming alignment. Distinguish course notes, original papers and the simplified model. Link to sources, describe what was simplified and test the rules that must always hold. Never invent citations, copy large passages or present unverified topics as verified.

## Verify and deliver

Run from the repository root with the .NET 10 SDK:

```sh
dotnet build WUWAScope.slnx
dotnet test WUWAScope.slnx
dotnet run --project src/WUWAScope.App
```

1. Add or update tests for changed behavior. Cover event order, reset/replay, timeouts, retries, late results and recovery for engine changes; cover navigation, playback, event selection and fault controls for UI changes.
2. Check both paths in the running desktop app using **Task Scheduling → Packet Flow**:
   - **Normal:** Play the initial job. Confirm the coordinator accepts A1 and the client receives the reply.
   - **Crash:** Reset, then Step until Worker 1 starts T1. Click **Crash Worker 1** and resume. Confirm timeout, requeue, Worker 2 completing A2, and the client reply.
3. Keep the README and product spec aligned with actual behavior. Report files changed, exact commands, results, warnings and any checks you could not run. Claim a phase is complete only after its acceptance criteria pass.
4. After verification, review the diff, stage only task files with `git add`, make a small descriptive `git commit`, then `git push`. Never force-push or discard unrelated edits. Report any blocker.
