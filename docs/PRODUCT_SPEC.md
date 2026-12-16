# WUWAScope — Product specification

**Product:** One desktop application with two primary workflows: demonstrating distributed algorithms and operating distributed systems deployed in Docker.

**Delivery status:** The desktop workspace runs [11 simulations](../README.md#simulation-catalog). Docker Lab offers Teaching Task Scheduling, Native etcd, Native Redis, Native ZooKeeper and Native Kafka. Redis uses the reusable cluster window and adapter for a primary/two-replica write, stop, restart and read check. ZooKeeper uses the same window for a three-peer quorum and run-specific znode exercise. Kafka uses it for a three-broker KRaft topic/ISR recovery exercise with a cluster read through the recovered broker as bootstrap. These bounded labs save local JSON evidence; use the walkthroughs below to exercise live Docker behavior. See [Architecture](ARCHITECTURE.md) for implementation boundaries.

## 1. Who uses it and why

### Two entry points (target design)

| | Algorithm Lab | Docker Lab |
| --- | --- | --- |
| Starting point | Choose an algorithm and an example. | Choose a deployable system and configure its nodes. |
| Main question | What rule led to this decision? | What is each running node doing right now? |
| Canvas | Show simulated state, local decisions and messages in simulated time. | Show the deployed nodes, their reported state, current work and observed communication. |
| Controls | Play, pause, step, adjust speed and reset. | Deploy, send work, select a node for supported operations, inspect the result and clean up the run. |

Both workflows are accessible directly. Entering Docker Lab does not start a simulation. Teaching Docker and Native Docker are deployment choices within Docker Lab. Recording, verification and review support both workflows.

For example, selecting a worker in the live diagram shows its container state alongside the coordinator's view of it. After a crash, the container can be stopped while the coordinator still considers the worker healthy; both observations and their times remain visible. Unavailable observations are marked unknown, and old reports are marked stale. The event log explains the transition.

Today the chooser opens Docker Lab, which offers **Teaching Task Scheduling**, **Native etcd**, **Native Redis**, **Native ZooKeeper** and **Native Kafka** as template choices and shows setup only for the selected template. Teaching Task Scheduling has a setup step for one to six connected workers and a 200–1500 ms task time, then opens the live Task Scheduling preview window. Native etcd shows the fixed three-member setup, then opens the etcd experiment window. Redis, ZooKeeper and Kafka use the reusable cluster window with template-specific actions and topology. ZooKeeper shows three equal peers without inferred links; any peer can be stopped, a write waits for quorum and goes through a surviving peer, a selected-peer read goes directly to that peer, and restart waits for service readiness. Kafka shows three equal broker/controller peers; any broker can be stopped, writes require two in-sync replicas, restart waits for all three in sync, and verification reads the cluster through the recovered broker as bootstrap (not from its local storage). The same Docker Lab window lists locally discovered **interrupted runs** left by supported lifecycle paths when a run stopped early or cleanup failed. Selecting a run ID inspects only that run's actual Docker container states. Cleanup needs an explicit confirmation and removes only the selected run; active runs are excluded, cancellation is available during inspection and cleanup, and saved evidence is kept. The preview shows the run ID, runtime and deployed instances on a white thin-outline diagram with proper **Client → Coordinator → workers** links. Any client, coordinator or worker can be selected. Worker boxes show Docker container state separately from coordinator registration and work attempt; the inspector shows the source, time and age of each observation. The etcd window uses a white, spacious, thin-outlined layout with three selectable member cards. Each card shows the member's reported role, Docker container state (`running`, `exited` or `unknown`), status, cluster ID, member ID, revision and observation age, or **stale** when the last report is too old or a read fails. Its guided steps, separate checks and local evidence are described in [section 8](#first-native-system-three-member-etcd). The preview can also still be opened from the Task Scheduling draft in Algorithm Lab. Returning to Algorithm Lab from the chooser in the same session preserves its simulation run, draft edits, navigation and selection.

### Users

A learner should be able to ask “What happens if this worker stops?”, try it, and explain the outcome from evidence. An instructor should be able to share a design and an experiment so others can repeat the steps. An engineer should be able to compare a teaching model with a real implementation and see where their assumptions differ.

The primary interface is a local C# and Avalonia desktop app. A first-time Docker user should be able to run a supported template without writing a Compose file. The first live target is a single local Docker host. Its containers share a physical machine; they do not reproduce independent hardware failures.

## 2. Available today: simulation

The top bar selects a scenario and shows **SIMULATED**, Play/Pause, Step, Reset, speed and simulated time. Explorer contains searchable Components and Templates tabs and a collapsible Outline. The center shows a flat diagram with moving messages. Story starts closed and opens on selection or request. It contains Packet Flow and Node Info.

- Select a machine, open it, inspect a module and return with **Esc** without changing the run. Position changes affect the drawing only.
- **Space** toggles playback, **N** steps through one event and **R** resets. The same settings, seed and ordered actions must reproduce the same event trace.
- Task Scheduling defaults to one client, one coordinator and three workers. The coordinator chooses healthy workers with capacity. Each retry gets a higher attempt number. At most one result is accepted per task; an outdated result cannot replace it.
- A crash stops work. The coordinator detects missed heartbeats after a timeout. Delay and drop instead target the next non-heartbeat message: a task can time out while its worker is still healthy.
- Queue, running and completed counts must match the engine. Simulated values are never presented as measured resource use.

The [normal and crash walkthrough](../README.md#try-a-failure) remains a release check as the platform grows.

### First editor: a Task Scheduling preset

Use a white drawing area with simple outlined rectangles. Show names and short status labels inside the boxes. Keep details in Story, design controls in Explorer, zoom controls above the drawing and run actions below it. No perspective, decorative grid or floating controls covering the diagram.

Center the client above the coordinator. Connect the coordinator to a single row of workers with a shared horizontal branch and vertical lines to each box. This branch represents separate coordinator-to-worker links, not a network bus. Animate each message along its own route.

```text
Scenario · SIMULATED          Playback · Clock                Panel toggles
┌───────────────────┬────────────────────────────────┬─────────────────────┐
│ Explorer          │                                │ Story               │
│ Design            │        Client                  │ Packet Flow         │
│ Workers   − 3 +   │          ↓                     │          / Node Info│
│ Draft actions     │      Coordinator               │                     │
│ Save / Open       │      ┌────┼────┐               │ Selected object and │
│ ───────────────── │     W1   W2   W3               │ observed events     │
│ Active node tree  │                                │                     │
│   and modules     │     Run actions and faults     │                     │
└───────────────────┴────────────────────────────────┴─────────────────────┘
```

| Object | Identity and behavior |
| --- | --- |
| Client and coordinator | One of each. Required by this template. |
| Worker | Keep one to six workers. Drag a worker onto the canvas or add one automatically. Removing an individual worker leaves the IDs of its neighbors unchanged. A second worker is needed for reassignment during a crash. |
| Link | Generated from client to coordinator and coordinator to each worker. Removing a worker removes its link in the next run. |
| Draft | Proposed membership, coordinator links and base execution time. Dashed overlays mark draft changes. Discard restores applied settings. Moving a node is a view operation. |
| Preset file | Versioned JSON with template, runtime, stable worker IDs, links, task time and manual node positions. Opening a file updates the layout and draft without changing the active engine. |

Applying changes starts a fresh paused simulation at time zero. Reset keeps the applied worker count. Switching scenarios drops uncommitted changes and remembers the applied count for this session. Hide the editor for other scenarios. A rejected file must leave both draft and run intact.

## 3. Target: one workspace, multiple views

The following sections define target behavior. A **system template** describes what can be built. A **design** is the user's saved set of components, connections and settings. An **experiment** adds actions and expected outcomes. A **run** is one execution with its own evidence.

| Stage | User action | Visible result |
| --- | --- | --- |
| Design | Start from a template or a compatible blank canvas. Add, duplicate, connect, configure or remove components. | A topology showing the intended system and any invalid settings. |
| Deploy | Choose a supported runtime and review the generated plan. | Each instance shows requested and observed state separately. |
| Observe | Select a machine, message or time range. | Related views focus on the same run and selection. |
| Experiment | Send work, stop a node, restart it or apply a supported network fault. | The action request, its outcome and what the system detects appear separately. |
| Verify | Compare observed events with the experiment's checks. | Each verdict links to evidence or explains what is missing. |
| Replay | Open a saved run and step through the record. | Review events without issuing commands or repeating side effects. |

Keep the topology as the default view. Add a sequence view for messages, a timeline, logs, measured metrics and a verification report. System-specific views can show Raft terms and votes, Kafka partitions and replicas, or a Chord ring. Switching views must preserve run identity and selection where applicable.

Use readable labels, keyboard focus, icons alongside color, scalable graphics and a layout that works on smaller desktops. Keep runtime and recording status visible in every view.

### Component rules

- The palette offers only components that the selected template can configure. A generic database drawing alone cannot create a working integration.
- A component type (Raft node), stable instance ID (`raft-01`), observed role (leader), health and lifecycle state are separate. A user adds voters; the protocol chooses a leader. A Kafka broker may lead one partition and follow another.
- Removing an instance must show affected links and settings. Validate required components, compatible endpoints and system rules before deployment. For example, a replication factor of three requires at least three eligible brokers.
- Dragging changes layout only. Editing a running design creates pending changes. Apply them only through supported operations; otherwise explain why redeployment is required.
- Save template ID and version, runtime choice, instance IDs, settings, connections and layout. Opening a design must not deploy it. Explain an unavailable template version rather than silently substituting another.

## 4. Runtime behavior

| Capability | Simulation (available) | Teaching Docker (Task Scheduling preview) | Native Docker (etcd, Redis, ZooKeeper and Kafka bounded experiments) |
| --- | --- | --- | --- |
| Execution | In-process C# model | Instrumented services that exchange real messages | Existing software using its own APIs and protocols |
| Time | Simulated clock | Wall time | Wall time |
| Pause / Step | Freeze time / process one event | No simulation clock; saved history is read-only | Review must not control live processes |
| Fault | Engine action | Stop a process or affect a supported connection | Only operations supported by the system adapter |
| Evidence | Engine snapshots and ordered events | Coordinator events and desktop action outcomes | Sampled service APIs and client results; depends on the adapter |
| Repeatability | Same inputs produce the same trace | Repeat the procedure; timings can differ | Same limitation |

Show **Simulated**, **Live · Teaching**, **Live · Native** or **Replay** with the original runtime. Live observation pause, container pause, graceful stop, crash and restart have different meanings and must have distinct controls. Never map simulation Reset to deletion of live data.

The app must explain missing Docker prerequisites and keep simulations usable. Show startup, readiness, failure and cleanup progress. A running container is not enough to mark its service ready. A failed deployment must identify what started, what failed and how to clean up this run. Persistent data removal is a separate explicit action.

Interrupted-run recovery is for inspection and explicit cleanup only. It does not resume a run or send commands to its services. Listing, selecting, refreshing or closing Docker Lab never cleans up automatically. Cleanup removes only the explicitly confirmed run's containers and network, plus its run-owned image when it is a Teaching Task Scheduling run. The Native etcd image is shared and retained. Recordings and etcd evidence are kept separately. Failed or cancelled cleanup reports that resources may remain so the user can refresh and try again.

## 5. First end-to-end experiment: worker failure

**Scope:** one client, one coordinator and a configurable number of workers. Default to three workers. Require at least two for the reassignment experiment. First support changes before deployment, not live cluster resizing.

| Checkpoint | Acceptance criteria |
| --- | --- |
| Edit | Add a worker, remove another, reconnect it if needed, save and reopen. IDs, configuration and layout survive. Invalid designs identify the affected component and block deployment. |
| Start | Deploy the selected workers as distinct local services. Show readiness and the run ID. A second run cannot be confused with the first. |
| Baseline | Submit a job with one task. Observe dispatch, execution, acceptance of A1 and the client reply. |
| Crash | Submit another job. Once a worker starts it, crash that worker. Capture the runtime outcome separately from the coordinator's later timeout. If the task already ended, report that the fault missed its target. |
| Retry | Observe the lost attempt, requeue, assignment to another healthy worker with a higher attempt number, acceptance and client reply. A failed worker must not start new work until recovered. |
| Recover | Restart the worker, wait for registration and confirm it can take new work. |
| Late reply | In a separate delay experiment, deliver an older result after a newer one was accepted. Confirm rejection and an unchanged accepted result. |
| Review | Link checks to the job, task, attempt and source events. Reopen the recording with Docker stopped. |
| Cleanup | Stop and remove only resources belonging to this run. Report leftovers after partial failure. An interrupted run can be selected by ID, inspected and cleaned up only on explicit confirmation; recordings stay. |

## 6. Verification means checking a run

Each check states its scope, starting condition, deadline where relevant, required evidence and expected outcome. Distinguish the application's observation deadline from the system's own timeout. A deadline is inclusive: evaluate the result at the declared instant, not on the next poll.

- **Passed:** sufficient evidence supports the check over the declared interval.
- **Failed:** evidence contradicts the check, or a required result misses its deadline under complete observation.
- **Inconclusive:** evidence is missing, ambiguous, interrupted or the required starting condition never occurred.

Example: checking “at most one accepted result for T1” requires the coordinator's acceptance history for that task, not just the final client reply. Two distinct accepted attempts establish failure even if other events are missing. One acceptance in a partial trace cannot establish a pass. Retries may execute work more than once.

The report records the template version, runtime, configuration, actions, observation window, evidence gaps and verdict per check. A passing run is not a proof of protocol correctness.

## 7. Workspace delivery stages

Each stage builds on the previous one. Start with Task Scheduling. Expose an operation on other templates only when its behavior is defined for that system.

| Stage | Acceptance gate |
| --- | --- |
| A · Library | Search components or templates in a compact left panel. Distinguish selecting an existing instance from adding one. Keep the main canvas visible and the inspector closed until requested. |
| B · Placement | Click or drag a supported component onto the canvas. Respect pan and zoom. Move and delete individual instances without changing the identity of their neighbors. |
| C · Relationships | Show the states of nested objects in place. Allow independent expansion. Distinguish a communication link from containment and cluster membership. Reject incompatible endpoints with an explanation. |
| D · Persistence | Edit properties, validate a draft and round-trip stable IDs, positions, links and settings. Read earlier count-only presets. Invalid input leaves the current work intact. |
| E · Execution | Apply a valid design to a supported simulation. Match actions and observations to the drawn objects. Keep unsupported compositions editable without pretending to run them. |
| F · Local deployment | Deploy the first teaching system using Docker, observe actual service events and check the failure and cleanup paths in section 5. Keep simulation usable if Docker is missing. |

Keep the visual language consistent across stages: white workspace, thin dark outlines, clear text, and color for status or selection. Keep secondary information out of the way until requested. A palette item must explain whether it adds an object, selects one or starts a new scenario.

## 8. Docker Lab roadmap

### Operate the teaching cluster from the canvas

Use the [worker failure experiment](#5-first-end-to-end-experiment-worker-failure) to judge the first live workspace.

1. **Available:** enter **Docker Lab** directly through the lab chooser or `--lab docker`, choose a supported template, and use only the selected template's setup. Teaching Task Scheduling configures one to six connected workers and 200–1500 ms task time; Native etcd shows its fixed three-member setup; Redis and ZooKeeper open the reusable cluster window. If Docker is unavailable, explain how to start it and keep Algorithm Lab accessible.
2. **Available:** show the run ID, runtime and deployed instances. Select the client, coordinator or a worker to see its actual Docker container state, registration with the coordinator, current assignment and attempt if known, and the source and age of each observation. An observation that stops refreshing is marked stale; missing data is marked unknown.
3. **Available:** submit a job through the client. Select the busy worker and request a crash, or use the submit-and-crash automation. Record the request, Docker's result, the coordinator's timeout and the next assignment separately. If the job finished first, say so.
4. **Available:** select the stopped worker and restart it. Show when its container starts and when it registers again. If observation stops, mark the last report as stale rather than declaring the worker offline.
5. **Available:** Docker Lab lists locally discovered interrupted runs from both templates and excludes active runs. Select a run ID to inspect the actual Docker container states scoped to that run, then confirm cleanup of only that run. Cleanup can be cancelled and is never automatic; failed or cancelled cleanup explains what may remain. Saved recordings and etcd evidence are kept and can be opened read-only without contacting Docker (recordings). Recovery inspects and cleans up only; it does not resume the run or send it commands.
6. **Available:** the reusable cluster window serves Native Redis, Native ZooKeeper and Native Kafka with template-specific labels, topology, evidence location and actions. Kafka reports a partition leader/replica role only, and keeps ISR readiness distinct from its read-through-cluster verification. The `ComposeRun` lifecycle and interrupted-run recovery are shared by the Task Scheduling preview and Native etcd. Recovery ignores separate evidence folders and never removes them.
7. **Available:** the Native etcd window and `EtcdRun` adapter provide the guided three-member experiment, separate checks, local JSON evidence, cancellation and run-scoped cleanup described below. Follow the etcd walkthrough with Docker Desktop using Linux containers to exercise the live path.
8. **Next:** add design/editor and replay support for native experiments and apply the same template and adapter pattern to more Docker Lab systems.

### First native system: three-member etcd

**Available in Docker Lab as Native etcd (requires Docker Desktop with Linux containers).** Raft is an algorithm. etcd is a distributed key-value store that uses Raft. Algorithm Lab can explain the steps of an election; Docker Lab shows what clients and members actually report for a real three-member etcd cluster. The window and adapter are implemented; use the walkthrough below to exercise and assess live behavior.

The template uses three voting members (`etcd-1`, `etcd-2`, `etcd-3`) running `quay.io/coreos/etcd:v3.6.18` in one local, run-scoped Docker Compose project. etcd chooses the leader; the user never deploys a permanent leader. Client ports bind to loopback on this computer. Each run writes its own key `/wuwascope/<run-id>/baseline` through etcd's v3 API. Members are observed about once per second through each member's status and member-list endpoints. Observations older than 4 seconds or a failed observation are shown as stale; missing values are shown as unknown and never filled from simulation. Each member card shows reported role, Docker container state (`running`, `exited` or `unknown` — a state, not a container name), status, cluster ID, member ID, revision and age. A stopped member is expected to report `exited` with an error and no member values; that requested fault is not treated as an observation gap for the two surviving voters.

| Experiment step | Evidence required |
| --- | --- |
| Deploy | Three distinct voting members report the same cluster ID. Record member IDs and the current leader. Leave leader selection to etcd. |
| Establish a baseline | Write the run key unique to this run. Read it back and record the returned value and revision. The baseline must pass before a leader can be stopped. |
| Stop the leader | Confirm the target is still the unanimously reported leader just before stopping its container. Record the target and outcome. Stopping a container does not remove a member. One stop attempt is allowed per run. |
| Observe recovery | The two remaining voters form a majority. Wait for them to report the same new leader within the declared 30-second deadline after the stop. Then read the original value, write a different value and read it back. Record request failures and cancellations. |
| Rejoin and clean up | Restart the original stopped member with its data. Wait up to the declared 30-second deadline for its original member ID and cluster ID at a revision at least as high as the highest revision observed before the restart. Remove run-owned resources and report any retained data. |

Three checks are reported separately, each with a reason and event references into the evidence log:

- **Leadership change.** Passed when both remaining voting members report the same new leader within 30 seconds of the completed stop under continuous observations. Failed when continuous observation shows no unanimous new leader by the deadline. Inconclusive when survivor observation has gaps, the stop is cancelled or fails, or the reported target changes before the stop completes. The stopped member's expected error does not create a gap.
- **Client operations.** Available after the baseline passes and a new leader has been observed. Reads the original key, writes a second value different from the baseline and reads it back. Passed when the original value is unchanged and the second write/read returns the second value. Failed on a value mismatch or a failed request. Inconclusive on cancellation or timeout, or when no new leader was observed.
- **Rejoin and catch-up.** Available after the stop and a terminal client check. Restarts the stopped member and waits up to 30 seconds for it to report its original member ID, the expected cluster ID and a revision at least the catch-up target (the highest revision observed in the run before the restart). Passed when those conditions hold under continuous observation; Failed on a different member or cluster ID or when the target is not met by the deadline under continuous observation; Inconclusive on failed/cancelled restart or observation gaps or incomplete reports during the wait.

Free **Write** and **Read** requests stay available while the run is live and log values, revisions, errors, cancellations and timeouts; they are not part of the guided client check. Unfinished checks become **Inconclusive** when cleanup starts or the window is left without cleanup. If the target changed before the stop or the observation window has gaps, the affected check is **Inconclusive**; complete the affected check in a new run. Polling can bound when a change was observed; it cannot reveal every vote or the exact election time. A passing run is evidence for that run, not proof of Raft correctness.

Evidence is saved locally as JSON under `%LOCALAPPDATA%\WUWAScope\etcd-evidence\<run-id>.json`, distinct from teaching recordings under `%LOCALAPPDATA%\WUWAScope\recordings\`. The record includes the template, image, run ID, key, declared deadline, baseline/second values and revisions, catch-up target, last observation, timestamped events and the three check results with references. **Save evidence** writes the current record on demand. **Stop & clean up** removes only that run's Docker resources; closing the window requests cleanup. If cleanup fails, the user can retry or leave the resources for Docker Lab interrupted runs; saved evidence is kept. Design/editor integration and replay for etcd are not implemented yet.

### Native Redis · primary and two replicas

The Redis template uses the pinned `redis:8.6.10-alpine` image and exposes one primary plus two replicas. The experiment writes a value through the primary, stops a selected replica, writes a new value while it is stopped, restarts it and reads from that replica. The check passes only when that read exactly matches the latest successful write while the replica was stopped. A mismatch fails; missing write/read or observation evidence is inconclusive. This is a bounded observation, not proof of durability or general replication correctness. Redis replication is asynchronous, so a primary can acknowledge a write before replicas receive it; this template does not configure Sentinel, Cluster mode or automatic promotion. See the official [Redis replication documentation](https://redis.io/docs/latest/operate/oss_and_stack/management/replication/) and [Redis Docker image](https://hub.docker.com/_/redis/).

The desktop shows the Redis-reported role (`master`/`slave`) separately from Docker's container state. Missing values are unknown; failed or old observations are stale. Timestamped action/evidence events are saved separately under `%LOCALAPPDATA%\WUWAScope\redis-evidence\`. The compact reusable cluster window is intended for additional native adapters; Redis design editing and replay are not included. Closing requests run-scoped cleanup; saved evidence is retained.

### Native ZooKeeper · three-peer quorum and znode

The Native ZooKeeper template uses three equal peers (`zk-1`, `zk-2`, `zk-3`) from `zookeeper:3.9.7` in one run-scoped Compose project. It exposes each peer's sampled server state independently from Docker container state. It does not draw a leader tree or claim network links from topology. Any one peer may be stopped. A run-specific znode is written through a surviving peer only after the adapter observes quorum readiness; reads target the selected peer directly. Restart waits for ZooKeeper readiness before returning.

The guided recovery check writes a different value while the selected peer is stopped, restarts that same peer, then reads the znode directly from it. **Passed** means that read matched the stopped-period write; **Failed** means it did not; a missing write, failed read, cancellation or incomplete sequence cannot pass. The check is one observed result, not a durability guarantee. The desktop records actions, command outcomes, peer observations and Docker state in local JSON under `%LOCALAPPDATA%\WUWAScope\zookeeper-evidence\`. These bounded samples and client results do not expose every proposal, acknowledgment, session event or exact transition time. A peer reporting ready is not proof of protocol correctness. Evidence gaps remain unknown/inconclusive rather than being filled in. See the official [ZooKeeper programmer's guide](https://zookeeper.apache.org/doc/r3.9.7/zookeeperProgrammers.html), [administrator's guide](https://zookeeper.apache.org/doc/r3.9.7/zookeeperAdmin.html) and [Docker image](https://hub.docker.com/_/zookeeper/). Use this walkthrough and those references to exercise and assess the pinned image and failure path.

### Native Kafka · three-broker KRaft ISR recovery

The Kafka template uses the official `apache/kafka:4.3.2` image with three equal services (`kafka-1`, `kafka-2`, `kafka-3`), each running combined broker and controller roles in KRaft mode. It does not run ZooKeeper. A single topic partition has replication factor 3 and minimum in-sync replicas 2. Each node's observed role is deliberately limited to **partition leader** or **replica**; it is not a permanent broker role. The topology shows equal peers without inferred communication links.

Deploy waits until all three brokers report metadata-quorum readiness, creates the topic, then waits for all three replicas to appear in ISR. A stop is allowed for any one broker only after fresh Docker and topic observations confirm the full initial ISR. After stop, the adapter separately waits for the two surviving replicas to report in sync before permitting a new record to be written through a surviving broker with `acks=all`. Restart waits for the full three-member ISR before returning. The recovery check reads the latest record through the cluster using the recovered broker as the selected `bootstrap-server`; it does not read that broker's local log. The cluster/ISR readiness observation and the client read result are distinct and both are recorded.

The saved JSON under `%LOCALAPPDATA%\WUWAScope\kafka-evidence\` contains desktop actions, sampled container state and Kafka topic/ISR observations, plus the client operation outcome and event references. Sampling does not reveal every controller election, fetch, acknowledgment or exact transition. A matching read is one observed result, not proof of durability or general correctness. Combined broker/controller processes and a shared local Docker host are not independent hardware failure domains. The pin and configuration references are the official [Kafka 4.3 documentation](https://kafka.apache.org/43/documentation.html), [KRaft documentation](https://kafka.apache.org/43/operations/kraft/) and [Apache Kafka Docker image](https://hub.docker.com/r/apache/kafka); use the walkthrough above to exercise the live path.

HDFS remains a candidate and still needs a versioned deployment, useful client operation, failure/recovery exercise, documented evidence limits and reliable teardown. Redis, ZooKeeper and Kafka are bounded experiments, not general production topologies. The [simulation catalog](../README.md#simulation-catalog) is not a list of supported Docker systems.
