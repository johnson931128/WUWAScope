# WUWAScope — Contributor guide

WUWAScope is a visual platform for distributed systems experiments and verification.
The local .NET 10 / Avalonia app runs 11 simulations. Its first editor is limited
to Task Scheduling workers, links, positions and timing. The Teaching Docker preview records
Task Scheduling events and checks single acceptance. Free-form wiring and native Docker are planned.
Keep those distinctions visible in documentation, UI labels and progress reports.

## Before editing

1. Read [README.md](README.md) and [the product spec](docs/PRODUCT_SPEC.md) in full.
   Use [Architecture](docs/ARCHITECTURE.md) for current dependencies and proposed integration points.
2. Check `git status` and inspect the relevant code and tests. Preserve unrelated work.
   If the docs and code disagree, verify the behavior and flag the difference.
3. Before a major change, share a short plan covering files, expected behavior and tests.
   Start with one small change that works end to end. Explain any assumptions.
4. Write documentation and UI text in plain English. Explain technical terms when first used.
   Keep nullable checks enabled, address warnings and justify new dependencies.

## Where to work

Simulation paths below start at `src/runtimes/WUWAScope.Simulation/`.
Desktop paths start at `src/desktop/WUWAScope.App/`. Test paths start at the repository root.

| Task | Start here |
| --- | --- |
| Change a simulation rule | `Engine/` contains one engine per scenario. `DiscreteEventSimulationEngine.cs` runs Task Scheduling. |
| Change actions or state | `Contracts/ISimulationEngine.cs` defines the interface, actions and configuration. Shared records and enums live in `Models/`. |
| Add or rename a scenario | Match the ID in `Engine/ScenarioFactory.cs` and `Engine/ScenarioCatalog.cs`. Check the scenario picker, actions, inspector and launch flags. |
| Trace startup and playback | `App.axaml.cs` starts Task Scheduling and reads launch flags. `Views/MainWindow.axaml.cs` passes frame time and input to `ViewModels/MainWindowViewModel.cs`. |
| Change the workspace | Edit `Views/MainWindow.axaml` for layout and `Controls/TopologyDiagram.cs` for drawing and pointer interaction. Keep state mapping in the ViewModel. |
| Change the editor | See `Workspace/TaskSchedulingDesign.cs` and the preset schema in the architecture guide. Draft edits and file loading must never mutate an active run. |
| Verify behavior | `tests/WUWAScope.Simulation.Tests/` covers engines. `tests/WUWAScope.App.Tests/` covers ViewModel interactions. Both use xUnit. |

## Platform design rules

- Build the first editable experiment around Task Scheduling. Follow the user's scope; add a new directory or project only with working code or assets.
- Keep one workspace with multiple views. A template defines legal components and connections. A saved design records intent. A run records what happened. Moving a node must never change cluster membership.
- Keep instance identity, component type, observed role and health separate. A Raft node can become leader; a user does not deploy a permanent leader.
- Put system-specific actions, constraints and evidence mapping in the template or adapter. Offer only supported operations. Keep Docker management outside the UI and the simulation engine. Scope cleanup to the selected run.
- Label simulation, live teaching services, native software and replay distinctly. Pausing observation does not pause live services. Replay must never send commands. Do not present inferred paths, missing metrics or collector arrival order as measured facts.
- Check the evidence for one run. Report **Passed**, **Failed** or **Inconclusive** with the reason and event references. Missing evidence cannot establish a pass. A successful experiment is not a proof.

## Simulation and UI guarantees

- **Keep simulation independent.** No Avalonia, UI threads, rendering, wall-clock time or live I/O in the engine.
- **Make runs repeatable.** The same settings, seed and ordered actions must produce the same event log and outcome. Order queued work by simulated time, then insertion sequence. Reset restores the starting state. Keep past snapshots and events intact.
- **Show cause and effect.** Use typed actions and stable IDs. Record each meaningful change with event ID, simulated time, sequence, type, source, target and cause where applicable, and structured details. Make delay, drop and retry rules explicit.
- **Keep playback honest.** Pause freezes simulated time. Step processes one event if available. Speed affects only playback. Animate packets between their simulated send and delivery times. Derive status, history and metrics from engine state; label numbers **Simulated** and explain calculations.
- **Preserve Task Scheduling guarantees.** A crashed worker cannot take new work until recovery. The coordinator detects missed heartbeats after a timeout. Requeue lost work with a higher attempt number. Accept at most one final result per task and ignore outdated replies. Keep task counts consistent with state. Retries do not guarantee exactly-once execution.
- **Preserve navigation.** Keep the top controls, Explorer, flat topology diagram and Story panel in sync. Use simple outlined boxes on white with controls outside the drawing. `Cluster → Node → Module` and `Esc` must preserve playback and state. Use readable contrast, visible keyboard focus, text alongside color, and layouts that work at smaller sizes and high display scales.

## Theory and teaching models

Start with the [course notes index](https://github.com/johnson931128/Distributed-System/blob/main/notes/README.md).
Read the relevant section before claiming alignment. Distinguish course notes, original papers and the simplified model. Link to sources, describe what was simplified and test the rules that must always hold. Never invent citations, copy large passages or present unverified topics as verified.

## Verify and deliver

Run from the repository root with the .NET 10 SDK:

```sh
dotnet build WUWAScope.slnx
dotnet test WUWAScope.slnx
dotnet run --project src/desktop/WUWAScope.App
```

1. Keep testing proportional. Prefer existing coverage and a small number of meaningful workflow checks. Avoid exhaustive input matrices and repeated runs unless a failure or change requires them.
2. For changes affecting Task Scheduling, use the relevant desktop walkthrough in **Task Scheduling → Packet Flow**:
   - **Normal:** Play the initial job. Confirm the coordinator accepts A1 and the client receives the reply.
   - **Crash:** Reset, then Step until Worker 1 starts T1. Click **Crash Worker 1** and resume. Confirm timeout, requeue, Worker 2 completing A2, and the client reply.
3. For live work, check startup, readiness, faults, evidence gaps and run-scoped cleanup against the product spec. Report a missing Docker environment as a blocker to live checks, not as a simulation failure.
4. Keep the README, architecture guide and product spec aligned with actual behavior. Report files changed, exact commands, results, warnings and any checks you could not run. Claim a milestone only after its acceptance criteria pass.
5. After verification, review the diff, stage only task files with `git add`, make a small descriptive `git commit`, then `git push`. Never force-push or discard unrelated edits. Report any blocker.
