# WUWAScope architecture

The [product spec](PRODUCT_SPEC.md) defines the experience. This guide separates today's code from the proposed integration points for live experiments.

## Running code

```text
Avalonia window and topology diagram
          ↓ commands and elapsed frame time       ↑ view data
MainWindowViewModel
          ↓ typed actions, Step, Reset            ↑ snapshots and events
ISimulationEngine → selected scenario engine
```

`WUWAScope.slnx` builds four production projects and two xUnit projects:

| Path | Responsibility |
| --- | --- |
| `src/desktop/WUWAScope.App/` | Avalonia startup, commands, presentation and drawing |
| `src/runtimes/WUWAScope.Simulation/` | Pure C# models, scenario catalog, factory and engines |
| `src/runtimes/WUWAScope.Docker/` | Local Compose project, service commands, coordinator observations and recording checks |
| `systems/task-scheduling/` | One .NET image with separate client, coordinator and worker processes |
| `tests/WUWAScope.App.Tests/` | ViewModel actions, navigation, filters and playback |
| `tests/WUWAScope.Simulation.Tests/` | Event traces, failure handling and scenario rules |

`App.axaml.cs` starts Task Scheduling. `MainWindow.axaml.cs` forwards input and frame timing. `MainWindowViewModel` reads `ScenarioCatalog.All`, creates Task Scheduling with the applied worker count and uses `ScenarioFactory.Create` for other scenarios. `TopologyDiagram` draws the current view. Task Scheduling's tree layout belongs to the desktop, independent of engine coordinates. A frame can advance the visual clock but cannot invent a state transition.

### Task Scheduling design v2

`Workspace/TaskSchedulingDesign.cs` describes the input to a new simulation. A worker's number identifies it independently of its position or order. The template has one coordinator, so each worker needs only one connection flag. Manual positions use canvas coordinates, independent of pan and zoom.

```json
{
  "schemaVersion": 2,
  "templateId": "task-scheduling",
  "runtime": "simulation",
  "workers": [
    {"number": 1, "connected": true},
    {"number": 3, "connected": true}
  ],
  "positions": {"worker-3": {"x": 180, "y": 160}},
  "workDurationMs": 650
}
```

The editor accepts one to six workers. The v1 reader turns `workerCount` into sequential connected workers. Validate the file before replacing the draft. A disconnected worker can be saved but blocks execution. Apply passes ordered `WorkerNumbers` and `TaskExecutionDurationMs` to the engine. The engine copies the numbers so later edits cannot change a reset run.

### Live Task Scheduling preview

`TeachingWindow` takes a copy of the validated worker IDs and duration. `TeachingRun` builds one image per run and publishes only the client on a random loopback port. The client forwards submissions and acknowledges accepted results. Workers send heartbeats every 350 ms and report starts. The coordinator checks for expired workers every 250 ms using a monotonic clock. Timed work uses the configured duration without simulation jitter. The late-reply experiment holds A1 at its worker while the coordinator retries after three seconds.

`RunJournal` merges the coordinator's latest 300 events by sequence and records desktop actions separately. A missing sequence or failed observation makes positive checks inconclusive. It saves JSON under the local application data directory. Review reads the file without starting services. Abrupt desktop termination can leave a project behind; the generated Compose file is under `WUWAScope/runs/<run-id>/compose.json`.

## Proposed platform boundaries

The desktop should offer two entry points. Algorithm Lab drives a simulation clock. Docker Lab starts directly from a deployable template and sends commands to a run controller. Both can reuse the diagram and inspector, but Docker Lab must derive node state from service and container observations. Keep container lifecycle, service readiness and a peer's view of health separate. A change of view must never send a command to the running system.

These are responsibilities, not a list of existing projects. Introduce them as the first experiment needs them.

```text
Desktop workspace ── edit ──→ versioned design + system template
        │                               │
        │ run action                    ↓ validate and plan
        └───────────────────→ run controller
                                 ├── simulation adapter → existing engines
                                 └── local Docker host
                                      ├── teaching services
                                      └── native software + system adapter

Runtime observations → run record → views, verification and replay
```

### Design and templates

Keep the requested design separate from the observed state of a run. A template describes supported runtimes, component types, connection rules, default topology, settings, actions, evidence sources and checks. A design references a template version and assigns stable IDs to its instances. A deployment plan resolves that design into concrete services. Canvas coordinates never determine network connectivity.

For example, a Task Scheduling template owns the worker-count rule. The Docker host knows how to start services but does not decide whether a second worker can retry a task. The template and its adapter supply that meaning.

### Run control

Expose supported actions for the selected system and runtime. Keep `ISimulationEngine` specific to simulation: a live broker has no deterministic `Step()` operation. The workspace can share selection, status and event views without requiring identical clocks or controls.

Use Docker Compose to describe a group of services and their private network. Scope resources to a unique run. Record command requests, outcomes and independent readiness observations. Discover surviving resources by run identity after a desktop restart. Cleanup must be repeatable and leave unrelated containers and saved data alone.

The first teaching services should exchange work directly. A collector observes their events; it does not deliver jobs or decide when a worker has failed. Native adapters translate documented management APIs, logs or metrics into the observations each product actually exposes.

### Evidence and replay

| Record | Minimum meaning |
| --- | --- |
| Run header | Run ID, runtime, template version, resolved settings, software versions and seed when applicable |
| Action | Request ID, target, requested operation, outcome and time |
| Observation | Run and event IDs, source instance, event kind, source time if known, collection time, payload and provenance |
| Correlation | Job, task, attempt, message, cause and source sequence IDs when available |
| Coverage | Recording boundaries, unavailable sources, gaps and reconnects |
| Check result | Rule version, scope, verdict, explanation and supporting event IDs |

Use the engine's order for simulation. For live runs preserve source order and explicit links between messages. Two machines' timestamps alone cannot establish which event caused another. Collection order is a display order, not proof of causality. Distinguish observed facts from inferred relationships and animated paths. Show unavailable metrics as unavailable rather than zero.

Replay reads a saved record without calling a live adapter. A fresh execution of a saved design gets a new run ID. Verification consumes the same record as the views so a user can inspect the evidence behind a verdict.

## When to add directories

Keep desktop code under `src/desktop/` and runtime implementations under `src/runtimes/` in the platform layout. Add shared design and recording types when there is a second consumer. Introduce `systems/<id>/` with the first working template and its deployment assets, and `experiments/` with runnable checks. Keep generated run data outside source control. Avoid empty projects, speculative plugin loaders and per-system branches in the main window.
