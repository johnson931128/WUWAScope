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
| `src/runtimes/WUWAScope.Docker/` | Reusable Compose run lifecycle, Task Scheduling service adapter, coordinator observations, interrupted-run recovery and recording checks |
| `systems/task-scheduling/` | One .NET image with separate client, coordinator and worker processes |
| `tests/WUWAScope.App.Tests/` | ViewModel actions, navigation, filters and playback |
| `tests/WUWAScope.Simulation.Tests/` | Event traces, failure handling and scenario rules |

`App.axaml.cs` hands startup to `LabLauncher`. `MainWindow.axaml.cs` forwards input and frame timing. `MainWindowViewModel` reads `ScenarioCatalog.All`, creates Task Scheduling with the applied worker count and uses `ScenarioFactory.Create` for other scenarios. `TopologyDiagram` draws the current view. Task Scheduling's tree layout belongs to the desktop, independent of engine coordinates. A frame can advance the visual clock but cannot invent a state transition.

### Lab entry and windows

`LabLaunchPlan.Parse` chooses the first window from the command line:

- No arguments, or no recognized flags, opens `LabChooserWindow`: a compact white chooser with **Algorithm Lab** and **Docker Lab** as equal outlined cards.
- `--lab algorithm` or any existing simulation flag (`--scenario`, `--open-node`, `--autoplay`, `--tab info`) opens the simulation workspace directly with those flags applied.
- `--lab docker` opens `DockerLabWindow` directly. That path never creates `DiscreteEventSimulationEngine` or `MainWindowViewModel`.

`DockerLabWindow` configures one to six connected workers and a 200–1500 ms base task time. It validates the connection checkboxes and passes the worker numbers and duration to the existing `TeachingWindow` dialog when the user opens the preview. The deployed worker uses that duration as a fixed `Task.Delay`, without simulated jitter. Closing the preview returns to `DockerLabWindow`; closing Algorithm Lab's draft preview returns to the workspace. The **Labs** and **Back to labs** buttons return to the chooser.

The same `DockerLabWindow` has an **Interrupted runs** panel backed by `InterruptedRunsViewModel` and `RunRecovery`. It lists locally discovered interrupted run IDs, inspects the selected ID, shows that run's actual container states and requests explicit confirmation before cleaning up only that run. Selecting another run cancels an in-flight inspection and ignores its late result; selection and refresh are ignored while cleanup is active. Inspection and cleanup expose a cancel action. Closing the window cancels pending work and never starts cleanup automatically. Active runs are not listed.

`LabLauncher` keeps the Algorithm Lab `MainWindowViewModel` and its engine alive after the window closes. Returning to Algorithm Lab from the chooser opens a new `MainWindow` over the same view model, preserving the current run, draft edits, navigation and selection. `MainWindow` detaches its view-model event handlers on close so reopening does not duplicate subscriptions. The direct `--lab docker` path never creates that view model. `LabLauncher` swaps `desktop.MainWindow` to the new window, shows it, and only then closes the previous window. This keeps the application lifetime from seeing zero windows during navigation and avoids hidden or orphaned windows. The launcher does not manage run cleanup; `TeachingWindow` keeps its existing closing behavior, and `DockerLabWindow` only cancels local recovery work on close.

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

`TeachingWindow` takes a copy of the validated worker IDs and duration. `ComposeRun` owns one local Compose project: the generated Compose file, run metadata, local state lock, build and start, published port lookup, scoped container-state reads, cleanup and cancellation of Docker processes. `TeachingRun` is the Task Scheduling service adapter on top of it. It checks the local Docker context and Linux container mode, declares the client, coordinator and worker services, builds one image per run, publishes only the client on a random loopback port, reads `/state` and submits jobs through that port, and maps worker crash or restart to Compose service operations. The client forwards submissions and acknowledges accepted results. Workers send heartbeats every 350 ms and report starts. The coordinator checks for expired workers every 250 ms using a monotonic clock. Timed work uses the configured duration without simulation jitter. The late-reply experiment holds A1 at its worker while the coordinator retries after three seconds.

`TeachingTopologyDiagram` draws the live white topology with thin dark outlines and a shared coordinator-to-worker branch. Links show configured connections only; the control does not animate messages or infer traffic. Nodes can be selected by pointer or arrow keys, and status text uses color as a secondary cue.

`LiveTeachingViewModel` keeps two observations separate: the coordinator snapshot read through the client's `/state` endpoint, and the Docker container states returned by `TeachingRun.ReadContainerStatesAsync`. The container map is keyed by `client`, `coordinator` and `worker-N`; a missing key is displayed as **unknown**. Each observation carries its receipt time and is labelled fresh, stale or unknown with its source. The window marks coordinator state stale after 3 seconds without a successful report and container state stale after 4 seconds, and also marks a source stale after a failed refresh. A stale report keeps its last value visible instead of claiming that a worker is offline. The window polls coordinator state on its 350 ms timer and Docker states about once per second; only one observation or action runs at a time. Manual **Crash selected worker** and **Restart selected worker** act on the selected worker through `ChangeWorkerAsync`, while **Submit & crash worker** and **Late reply** remain available when their starting conditions hold. A restart waits for a new coordinator registration event before clearing the stopped state.

`RunJournal` merges the coordinator's latest 300 events by sequence and records desktop actions separately. A missing sequence or failed coordinator observation makes positive checks inconclusive; a failed Docker container-state read marks that observation stale without changing the coordinator acceptance check. It saves JSON under the local application data directory. Review reads the file without starting services, hides live controls and shows recorded instances only, with container and coordinator observations marked **not recorded**. Abrupt desktop termination can leave a project behind; the generated Compose file is under `WUWAScope/runs/<run-id>/compose.json`.

### Interrupted run recovery

`RunRecovery` is the recovery entry point for interrupted local runs. `ListInterrupted()` enumerates valid run directory IDs that have `run.json` present and an available local state lock; it does not validate the metadata. Metadata validation happens in `InspectAsync(id, token)` and `CleanupAsync(id, token)` after validating the run ID and taking the lock. `InspectAsync` reads actual container states for that run only, scoped by its Compose project identity and saved services; missing expected services appear as **unknown**. `CleanupAsync` removes only that run's containers, network and recorded owned images, then deletes the run state folder, and never touches another run or the recordings under `WUWAScope/recordings`. Recovery is for inspection and cleanup only: it does not resume a run, read coordinator state or send service commands. Both operations take a cancellation token. If cleanup is cancelled or fails, resources may remain and the run remains available for inspection or a later retry. `DockerLabWindow` calls these operations only on explicit user actions; listing, selecting, refreshing and closing the window are not destructive.

## Proposed platform boundaries

The desktop now offers two entry points through the lab chooser. Algorithm Lab drives a simulation clock. Docker Lab starts from the Task Scheduling setup without creating a simulation and sends commands to a run controller; the Teaching Docker preview now has a live per-node diagram and inspector. Docker Lab also uses `RunRecovery` to list, inspect and explicitly clean up one interrupted run, without listing active runs or cleaning anything automatically. Both labs can reuse the diagram and inspector pattern, but Docker Lab must derive node state from service and container observations. Keep container lifecycle, service readiness and a peer's view of health separate. A change of view must never send a command to the running system.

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

Use Docker Compose to describe a group of services and their private network. Scope resources to a unique run. Record command requests, outcomes and independent readiness observations. Discover surviving resources by run identity after a desktop restart. Cleanup must be repeatable and leave unrelated containers and saved data alone. `ComposeRun` now provides this lifecycle for the Task Scheduling preview, and `RunRecovery` discovers interrupted runs and cleans up only the selected run; recordings remain separate.

The teaching services exchange work directly. A collector observes their events; it does not deliver jobs or decide when a worker has failed.

### Integrating software written in other languages

The proposed deployment path is **C# → Docker Compose → distributed services**. Docker starts the processes. Once they are running, the desktop needs two different ways to interact with them:

```text
C# desktop → run controller
              ├─ Docker runtime → Compose → containers, networks and storage
              └─ system adapter → service endpoints → client and administration operations

Docker observations + service observations → run record → live diagram and inspector
```

For example, stopping an etcd container is a Docker operation. Writing a key and asking which member is the leader are etcd operations. Docker can report that a process exited, but it cannot establish who won an election.

| Responsibility | What belongs here |
| --- | --- |
| C# desktop | Select a run and instance, present supported actions, display results and identify stale or missing data. |
| Run controller | Resolve each instance to a container and service endpoint for this run. Track requests, deadlines, cancellation and outcomes. |
| Docker runtime | Start a named Compose project, inspect containers, collect available resource measurements, stop or restart a container and clean up the selected project. |
| System template | Specify compatible software versions, node types, configuration, startup order, networking, storage and valid designs. |
| System adapter | Translate typed operations into product calls, check service readiness and map responses, logs and metrics to observations with source IDs. |

**Keep the existing preview as the first adapter.** `ComposeRun` owns reusable Docker Compose lifecycle operations, and `TeachingRun` is the Task Scheduling service adapter: it defines the teaching services, maps `worker-3` to its run and Compose service, reads coordinator `/state`, submits work, and maps crash and restart to service operations. The live canvas consumes the coordinator snapshot and container-state map through `LiveTeachingViewModel`. Further systems should keep Docker lifecycle in `ComposeRun`, put system-specific startup, commands and readiness in a system adapter, and assemble observations from both. A restarted process can have a new session while the design ID stays the same. Reuse `RunJournal` where its evidence is sufficient.

**Choose integration by protocol, not implementation language.** Prefer a documented service API with a compatible .NET client. If a product requires its own command-line tool, use a version-matched tool with structured output. If only a language-specific library exposes the operation, consider a small helper container that runs that library and exposes a narrow interface. Keep the helper's failures separate from the service's health.

| Candidate (not implemented) | Interface to evaluate | First useful observation |
| --- | --- | --- |
| etcd (Go) | v3 API or `etcdctl` JSON output | Member ID, reported leader, Raft term and result of a key read |
| Redis (C) | Redis command protocol and `INFO` | Replication role and connection to the primary |
| ZooKeeper (Java) | Client API and AdminServer | Session events and server state |
| Kafka (JVM) | Admin API and Java management metrics | Partition leader and replicas in sync |
| HDFS (Java) | WebHDFS and NameNode management metrics | File operation result and reported data nodes |

Before adopting an image, pin a version and verify the required interfaces against it. For the [proposed etcd experiment](PRODUCT_SPEC.md#first-native-candidate-three-member-etcd), start with the official [container guide](https://etcd.io/docs/v3.6/op-guide/container/), [cluster status guide](https://etcd.io/docs/v3.6/tasks/operator/how-to-check-cluster-status/) and [v3 API reference](https://etcd.io/docs/v3.6/dev-guide/api_reference_v3/). These are design references, not a tested compatibility claim.

### What the live diagram can show

| Source | Display | Limit |
| --- | --- | --- |
| Docker | Container lifecycle and sampled CPU, memory or network counters when available | Network byte totals do not identify a peer, message type or packet count. |
| Service API | Reported role, membership, work or application health | Keep the reporting member and sample time. Peers may disagree during a transition. |
| Events and traces | Observed sends, receives and related operations | Animate a specific transfer only when the endpoints and timing are supported by evidence. Otherwise show the event or configured connection. |

For example, if Docker reports a worker stopped but the coordinator still lists it as registered, show both facts. If the coordinator cannot be reached, mark its last report stale. Never fill missing live data from a simulation. The Teaching Docker preview implements this split in `LiveTeachingViewModel`: each selected node lists the Docker observation and coordinator observation with their own source, UTC time and age, and stale or missing data is labelled rather than replaced.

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
