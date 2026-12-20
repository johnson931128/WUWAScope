# WUWAScope architecture

The [product spec](PRODUCT_SPEC.md) defines the experience. This guide separates today's code from the proposed integration points for live experiments.

## Running code

![WUWAScope current architecture across desktop app, simulation core, Docker adapters, and xUnit tests](assets/architecture.png)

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
| `src/runtimes/WUWAScope.Docker/` | Reusable Compose run lifecycle, Task Scheduling and native etcd, Redis, ZooKeeper, Kafka and HDFS adapters, observations, interrupted-run recovery and evidence |
| `systems/task-scheduling/` | One .NET image with separate client, coordinator and worker processes |
| `tests/WUWAScope.App.Tests/` | ViewModel actions, navigation, filters and playback |
| `tests/WUWAScope.Simulation.Tests/` | Event traces, failure handling and scenario rules |

`App.axaml.cs` hands startup to `LabLauncher`. `MainWindow.axaml.cs` forwards input and frame timing. `MainWindowViewModel` reads `ScenarioCatalog.All`, creates Task Scheduling with the applied worker count and uses `ScenarioFactory.Create` for other scenarios. `TopologyDiagram` draws the current view. Task Scheduling's tree layout belongs to the desktop, independent of engine coordinates. A frame can advance the visual clock but cannot invent a state transition.

### Simulation topology and playback

The desktop presents the current simulation-step narrative independently of Story's event filters. Raft uses a pentagon topology; tapered message trails follow each route and fade according to simulated time. To see the election moment, launch `--scenario raft-leader-election`, press **Step** three times to reach Node 5's timeout at 537 ms with 12 vote requests in flight, then briefly play and pause to inspect the fading tails' direction. The README links the [Raft election diagram](assets/scenario-raft-election.png).

### Lab entry and windows

`LabLaunchPlan.Parse` chooses the first window from the command line:

- No arguments, or no recognized flags, opens `LabChooserWindow`: a compact white chooser with **Algorithm Lab** and **Docker Lab** as equal outlined cards.
- `--lab algorithm` or any existing simulation flag (`--scenario`, `--open-node`, `--autoplay`, `--tab info`) opens the simulation workspace directly with those flags applied.
- `--lab docker` opens `DockerLabWindow` directly. That path never creates `DiscreteEventSimulationEngine` or `MainWindowViewModel`.

`DockerLabWindow` offers six templates through a compact wrapping selector. Teaching Task Scheduling configures workers and task time; etcd opens `EtcdWindow`; Redis, ZooKeeper, Kafka and HDFS open the adapter-driven `ClusterLabWindow` with their `IClusterLab` implementations. `ClusterLabPresentation` supplies template-specific labels, evidence folder, instructions, topology mode and timeouts. The shared cluster window provides selectable outlined nodes, independent Docker/service-state display, observation refresh, action logging, evidence saving and cleanup. Redis checks replica reads; ZooKeeper uses equal peers and quorum-aware writes; Kafka separates ISR readiness from cluster reads; HDFS separates NameNode registration and file-replica readiness from an HDFS client read through the selected container. Manual reads are labeled separately from recovery checks.

The same `DockerLabWindow` has an **Interrupted runs** panel backed by `InterruptedRunsViewModel` and `RunRecovery`. It lists interrupted ComposeRun deployments from all six templates, inspects the selected ID, shows that run's actual container states and requests explicit confirmation before cleaning up only that run. Cleanup removes its containers, network and run-scoped volumes; only a private Teaching Task Scheduling image is removed, while shared system images and evidence are retained. Selecting another run cancels an in-flight inspection and ignores its late result; selection and refresh are ignored while cleanup is active. Inspection and cleanup expose a cancel action. Closing the window cancels pending work and never starts cleanup automatically. Active runs are not listed.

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

`RunJournal` merges the coordinator's latest 300 events by sequence and records desktop actions separately. A missing sequence or failed coordinator observation makes positive checks inconclusive; a failed Docker container-state read marks that observation stale without changing the coordinator acceptance check. It automatically saves JSON under the local application data directory. Review reads the file without starting services, hides live controls and shows recorded instances only, with container and coordinator observations marked **not recorded**. Abrupt desktop termination can leave a project behind; the generated Compose file is under `WUWAScope/runs/<run-id>/compose.json`.

### Native etcd window

`EtcdRun` is the first native system adapter. It sits on `ComposeRun` like `TeachingRun` and owns the system-specific operations; `ComposeRun` still owns the Compose project lifecycle. `EtcdRun` starts three voting members (`etcd-1`, `etcd-2`, `etcd-3`) from `quay.io/coreos/etcd:v3.6.18` with a per-run cluster token and data in each container's writable layer, publishes each member's client port on loopback, and writes the per-run key `/wuwascope/<run-id>/baseline`. Its `EtcdNode` observation returns the etcd-reported role evidence (cluster ID, member ID, leader ID, revision and voting flag), any status-request error, and a separate `Container` Docker state (`running`, `exited` or `unknown`). `Container` is a state string, not a container name. A stopped member returns `exited` with null member fields and an error explaining that no etcd request was sent. `ObserveAsync` reads Docker states and sends status/member-list requests to the running members. `PutAsync` verifies the readback value and revision before returning; `ReadAsync` reads the run key. `StopLeaderAsync` rechecks live unanimity, voting status, container running state and deployed identities before stopping only the selected container, and permits one stop per service. `RestartAsync` starts the same container so its data and member ID survive, and looks up its new ephemeral host port. `CleanupAsync` removes only that run's Compose resources.

`EtcdWindow` is a white, spacious, thin-outlined live window with three selectable member cards, an inspector, client read/write controls, seven guided steps, three checks and an evidence log. Its code-behind orchestrates `EtcdRun` calls, a one-second observation timer, per-operation cancellation and timeouts, opening/closing cleanup, and display; the pure state and evidence model is split into `EtcdExperimentViewModel` partial files under `ViewModels/` (`EtcdExperimentViewModel.cs`, `.Checks.cs`, `.Display.cs`) with no Docker dependency. It is tested by `EtcdExperimentViewModelTests`. Each observation is marked stale after 4 seconds or after a failed observation; etcd report values then show **stale**, while the separate Docker container field retains the actual last observed state. Only one observation or operation runs at a time; actions also time out and expose **Cancel operation**.

The guided model requires a deployment where three voting members report one cluster ID, three distinct member IDs and a unanimous leader, then a passed baseline write/read before enabling the stop. The stop target requires a fresh unanimous leader report and the selected member; the adapter repeats the check before stopping. After `StopLeaderAsync` completes, the leadership window waits up to the declared 30 seconds for the two surviving voting members to report the same new leader; the stopped member's `exited`/error record is ignored as a survivor gap. A global observation failure or a missing/error/incomplete report from either survivor records a gap; if survivors later agree, a leadership check with a gap is **Inconclusive**, and if they never agree by the exact deadline, continuous observation yields **Failed** while a gap yields **Inconclusive**. A changed stop target detected by the adapter's recheck or by a fresh observation after a failed stop, a failed stop or a cancellation marks affected checks **Inconclusive**; the model permits one stop attempt per run.

The client check becomes available when a new leader is observed. It reads the baseline key, writes a second value different from the baseline and reads it back, recording each result in the log; mismatches or failed requests are **Failed**, cancellations/timeouts are **Inconclusive**. The rejoin check becomes available after a terminal client check and restarts the stopped member. The catch-up target is the highest revision observed in the run before the restart. Rejoin **Passed** requires the restarted member to report its original member ID, the expected cluster ID and a revision at least that target within 30 seconds; a different ID or cluster ID, or no catch-up by the deadline under continuous observation, is **Failed**, while a failed/cancelled restart or a global observation gap is **Inconclusive**. Each check stores its reason and event references. `MarkRunEnded` turns unfinished checks **Inconclusive** when cleanup starts or the window is left without cleanup, and marks the live observation stale.

Evidence is saved automatically as JSON to `%LOCALAPPDATA%\WUWAScope\etcd-evidence\<run-id>.json`, separate from teaching recordings under `%LOCALAPPDATA%\WUWAScope\recordings`. `Persist` writes the document atomically when an action has started and on demand from **Save evidence**; it includes the run header, baseline/second values and revisions, catch-up target, last observation, events and check results. Toolbar/closing cleanup uses `EtcdRun.CleanupAsync` with cancellation and a timeout; a failed or cancelled cleanup stays open with **Leave resources** and a retry path, leaving the run visible to `RunRecovery`. Closing cancels an in-flight operation first, waits for an observation, then attempts cleanup. Design/editor integration and replay for etcd are not implemented.

### Native Redis cluster window

`RedisLab` implements `IClusterLab` on `ComposeRun` with `redis-primary`, `redis-replica-1` and `redis-replica-2`, using `redis:8.6.10-alpine`. Redis `INFO replication` supplies `master`/`slave` role and replica-link details; Docker inspection independently supplies container state. `ClusterLabWindow` is shared UI backed by the pure C# `ClusterLabSession` state model (`ViewModels/ClusterLabSession.cs`, tested by `ClusterLabSessionTests`): it does not assume Redis-specific service names or role values, uses the adapter's `CanStop` to constrain the stop action, labels missing/failed/old reports unknown or stale, records timestamped action and observation lines with references, and writes JSON evidence atomically when the user chooses **Save evidence** (under `%LOCALAPPDATA%\WUWAScope\redis-evidence\`). Cleanup calls the adapter's cancellable `CleanupAsync`; window closing requests cleanup as well.

The experiment compares the exact most recent successful primary write made while the selected replica is stopped with a read from that same replica after restart. A match is Passed for that observation; a mismatch is Failed. Missing prerequisites or a failed read are logged without a positive verdict. Redis replication is asynchronous and the template does not configure automatic promotion, Sentinel or Redis Cluster. A matching value is not a durability guarantee.

### Native ZooKeeper cluster window

`ZooKeeperLab` implements `IClusterLab` on `ComposeRun` for three equal peers (`zk-1`, `zk-2`, `zk-3`) using `zookeeper:3.9.7`. `ClusterLabPresentation.ZooKeeper` selects a peer-card topology with no drawn communication links, ZooKeeper labels and the separate `zookeeper-evidence` folder. The adapter owns protocol-specific rules: it waits for quorum before writing a run-specific znode through a surviving peer, reads directly from the selected peer, permits stopping any one peer and waits for the restarted service to be ready. The shared recovery check records a write while one peer is stopped, restarts that peer and compares the value from a direct read against the stopped-period write. Docker container state and ZooKeeper-reported state remain separate fields in each `LabNode`. Polling waits two seconds after an operation completes, so slow observations do not queue polls or cause controls to flicker. The user must choose **Save evidence** to write the JSON record.

The JSON record is an action and sampled-observation history, not a protocol trace. It cannot establish every proposal or acknowledgment, exact transition timing, durability or general correctness. The official [ZooKeeper programmer's guide](https://zookeeper.apache.org/doc/r3.9.7/zookeeperProgrammers.html), [administrator's guide](https://zookeeper.apache.org/doc/r3.9.7/zookeeperAdmin.html) and [Docker image](https://hub.docker.com/_/zookeeper/) are references for the pinned release, not a substitute for live compatibility and failure-path acceptance.

### Native Kafka cluster window

`KafkaLab` implements `IClusterLab` on `ComposeRun` for `kafka-1` through `kafka-3`, using `apache/kafka:4.3.2`. A run creates a distinct KRaft cluster ID and starts each service as both broker and controller; ZooKeeper is not used. The adapter creates one topic partition with replication factor three and `min.insync.replicas=2`. Kafka topic descriptions supply the partition leader, replicas and in-sync replica set (ISR); cards call the node's role only partition leader or replica. Docker container state remains an independent observation.

Writes use the official console producer with `acks=all`, through a surviving broker. The adapter waits for the two survivors to report ISR after a stop. Restart waits until all three brokers report a common leader and full ISR. For verification, the adapter gets the partition end offset and consumes the latest written offset using the selected recovered broker as `bootstrap-server`. Kafka serves the partition read through the cluster; this operation does not inspect that broker's local log. ISR readiness is recorded separately from the client read and verdict. Operations and image pull/start have longer presentation timeouts than the default shared-lab timeout; the window serializes polls with actions so a slow observation cannot queue concurrent polling work.

The user must choose **Save evidence** to write sampled observations and client/action results under `%LOCALAPPDATA%\WUWAScope\kafka-evidence\`. The record does not establish every controller transition, fetch, acknowledgment, exact timing, durability or general correctness. Three combined broker/controller containers on one Docker host are not independent failure domains. See the official [Kafka 4.3 documentation](https://kafka.apache.org/43/documentation.html), [KRaft documentation](https://kafka.apache.org/43/operations/kraft/) and [Apache Kafka Docker image](https://hub.docker.com/r/apache/kafka), then use the walkthrough to exercise compatibility and failure behavior.

### Native HDFS cluster window

`HdfsLab` implements `IClusterLab` for one NameNode and two DataNodes (`datanode-1`, `datanode-2`) using `apache/hadoop:3.4.3`. The file replication factor is 2 and minimum replication is 1. The presentation selects the tree topology and `hdfs-evidence` folder, with a 10-minute deployment timeout and 180-second action timeout. Docker container state, NameNode DataNode registration and file-replica state are distinct evidence. Only a DataNode is stoppable.

The adapter waits for the NameNode to report one live DataNode before the stopped-period file write. Restart readiness requires two live DataNodes and restored file replication. This is separate from verification: the client reads the HDFS file through the selected container, not its local disk. Manual reads must not be described as recovery verification. The user must choose **Save evidence** to write the record. See the official [Apache Hadoop 3.4.3 documentation](https://hadoop.apache.org/docs/r3.4.3/) and [Apache Hadoop Docker image](https://hub.docker.com/r/apache/hadoop).

### Interrupted run recovery

`RunRecovery` lists interrupted `ComposeRun` deployments for Teaching Task Scheduling and native etcd, Redis, ZooKeeper, Kafka and HDFS. `ListInterrupted()` enumerates valid run directory IDs that have `run.json` present and an available local state lock; it does not validate the metadata. Metadata validation happens in `InspectAsync(id, token)` and `CleanupAsync(id, token)` after validating the run ID and taking the lock. `InspectAsync` reads actual container states for that run only, scoped by its Compose project identity and saved services; missing expected services appear as **unknown**. `CleanupAsync` removes only that run's containers, network and run-scoped volumes, plus images recorded as owned by that run (currently only the private Teaching Task Scheduling image), then deletes the run state folder. Shared system images, recordings and experiment evidence are preserved. Recovery does not resume a run or send commands to its services. Both operations take a cancellation token. If cleanup is cancelled or fails, resources may remain and the run remains available for inspection or a later retry. `DockerLabWindow` calls these operations only on explicit user actions; listing, selecting, refreshing and closing the window are not destructive.

## Proposed platform boundaries

The desktop now offers two entry points through the lab chooser. Algorithm Lab drives a simulation clock. Docker Lab starts from the selected template without creating a simulation and sends commands to a run controller. Teaching Task Scheduling has the live per-node diagram and inspector; Native etcd has member cards, an inspector, guided actions and evidence checks backed by `EtcdRun`. `RunRecovery` lists, inspects and explicitly cleans up interrupted ComposeRun deployments from all six templates; it does not list active runs or clean anything automatically. Both labs can reuse the diagram and inspector pattern, but Docker Lab must derive node state from service and container observations. Keep container lifecycle, service readiness and a peer's view of health separate. A change of view must never send a command to the running system.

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

Use Docker Compose to describe a group of services and their private network. Scope resources to a unique run. Record command requests, outcomes and independent readiness observations. Discover surviving resources by run identity after a desktop restart. Cleanup must be repeatable and leave unrelated containers and saved data alone. `ComposeRun` provides this lifecycle for Teaching Task Scheduling and native etcd, Redis, ZooKeeper, Kafka and HDFS. `RunRecovery` discovers interrupted runs from all six templates and cleans up only the selected run's containers, network, run-scoped volumes and owned image (currently only the private Teaching Task Scheduling image); shared images and separate evidence files are preserved.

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

**Keep the existing preview and etcd adapter as concrete examples.** `ComposeRun` owns reusable Docker Compose lifecycle operations. `TeachingRun` is the Task Scheduling service adapter: it defines the teaching services, maps `worker-3` to its run and Compose service, reads coordinator `/state`, submits work, and maps crash and restart to service operations. The live canvas consumes the coordinator snapshot and container-state map through `LiveTeachingViewModel`. `EtcdRun` is the first native system adapter: it defines the three etcd members, checks each member through its loopback client port, reads and writes the run key, rechecks unanimity before stopping a leader, restarts the same container, and exposes status/member-list observations. `EtcdExperimentViewModel` keeps the experiment's checks and evidence independent of Docker so they can be tested deterministically. Further systems should keep Docker lifecycle in `ComposeRun`, put system-specific startup, commands and readiness in a system adapter, and assemble observations from both. A restarted process can have a new session while the design ID stays the same; in etcd the restarted container keeps its data and original member ID. Reuse `RunJournal` or the etcd evidence document where their evidence is sufficient; recorded replay for etcd is not implemented yet.

**Choose integration by protocol, not implementation language.** Prefer a documented service API with a compatible .NET client. If a product requires its own command-line tool, use a version-matched tool with structured output. If only a language-specific library exposes the operation, consider a small helper container that runs that library and exposes a narrow interface. Keep the helper's failures separate from the service's health.

The three-member etcd experiment is implemented by `EtcdRun` and uses the JSON HTTP v3 API. For candidate images and further systems, pin a version and verify the required interfaces against it. Before extending the [implemented etcd experiment](PRODUCT_SPEC.md#first-native-system-three-member-etcd) or adding a system, start with the official [container guide](https://etcd.io/docs/v3.6/op-guide/container/), [cluster status guide](https://etcd.io/docs/v3.6/tasks/operator/how-to-check-cluster-status/) and [v3 API reference](https://etcd.io/docs/v3.6/dev-guide/api_reference_v3/). These are design references, not a tested compatibility claim.

| System | Interface or adapter status | First useful observation |
| --- | --- | --- |
| Redis (C) | Redis command protocol and `INFO`; implemented in `RedisLab` | Replication role and connection to the primary |
| ZooKeeper (Java) | Client API and AdminServer | Session events and server state |
| Kafka (JVM) | Admin API and Java management metrics | Partition leader and replicas in sync |
| HDFS (Java) | WebHDFS and NameNode management metrics | File operation result and reported data nodes |

### What the live diagram can show

| Source | Display | Limit |
| --- | --- | --- |
| Docker | Container lifecycle and sampled CPU, memory or network counters when available | Network byte totals do not identify a peer, message type or packet count. |
| Service API | Reported role, membership, work or application health | Keep the reporting member and sample time. Peers may disagree during a transition. |
| Events and traces | Observed sends, receives and related operations | Animate a specific transfer only when the endpoints and timing are supported by evidence. Otherwise show the event or configured connection. |

For example, if Docker reports a worker stopped but the coordinator still lists it as registered, show both facts. If the coordinator cannot be reached, mark its last report stale. Never fill missing live data from a simulation. The Teaching Docker preview implements this split in `LiveTeachingViewModel`: each selected node lists the Docker observation and coordinator observation with their own source, UTC time and age, and stale or missing data is labelled rather than replaced. The Native etcd window applies the same split in `EtcdExperimentViewModel`: each member card lists Docker container state separately from the etcd-reported role, cluster ID, member ID, revision and age; a stopped member shows Docker `exited`, no etcd report and its status error, while stale observations replace the last card values with **stale** and keep the last values in the detail text.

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
