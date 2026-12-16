# WUWAScope — Product specification

**Product:** One desktop application with two primary workflows: demonstrating distributed algorithms and operating distributed systems deployed in Docker.

**Delivery status:** The desktop workspace runs [11 simulations](../README.md#simulation-catalog). A lab chooser offers **Algorithm Lab** and **Docker Lab** as equal entries. Docker Lab configures connected Task Scheduling workers and task time, then opens the live Teaching Docker preview with a selectable live topology, separate Docker and coordinator observations, per-worker crash and restart, recorded events and a single-acceptance check. Docker Lab also lists interrupted local runs so you can inspect a selected run's actual container states and explicitly clean up only that run without removing recordings. Task Scheduling also supports worker placement, links, timing and design files in Algorithm Lab. General graph editing, a reusable Docker Lab canvas for more systems, native Docker systems and full experiment reports are planned. See [Architecture](ARCHITECTURE.md) for implementation boundaries.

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

Today the chooser opens Docker Lab directly with a setup step for one to six connected workers and a 200–1500 ms task time, then opens the live Task Scheduling preview window. The same Docker Lab window lists locally discovered **interrupted runs** left by a preview that stopped early or failed cleanup. Selecting a run ID inspects only that run's actual Docker container states. Cleanup needs an explicit confirmation and removes only the selected run; active runs are excluded, cancellation is available during inspection and cleanup, and saved recordings are kept. The preview shows the run ID, runtime and deployed instances on a white thin-outline diagram with proper **Client → Coordinator → workers** links. Any client, coordinator or worker can be selected. Worker boxes show Docker container state separately from coordinator registration and work attempt; the inspector shows the source, time and age of each observation. A selected worker offers **Crash selected worker** and **Restart selected worker**, alongside the existing submit, submit-and-crash, late-reply, review and cleanup flows. The preview can also still be opened from the Task Scheduling draft in Algorithm Lab. Returning to Algorithm Lab from the chooser in the same session preserves its simulation run, draft edits, navigation and selection.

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

| Capability | Simulation (available) | Teaching Docker (Task Scheduling preview) | Native Docker (planned) |
| --- | --- | --- | --- |
| Execution | In-process C# model | Instrumented services that exchange real messages | Existing software such as Kafka or etcd |
| Time | Simulated clock | Wall time | Wall time |
| Pause / Step | Freeze time / process one event | No simulation clock; saved history is read-only | Review must not control live processes |
| Fault | Engine action | Stop a process or affect a supported connection | Only operations supported by the system adapter |
| Evidence | Engine snapshots and ordered events | Coordinator events and desktop action outcomes | Exposed APIs, logs and measurements |
| Repeatability | Same inputs produce the same trace | Repeat the procedure; timings can differ | Same limitation |

Show **Simulated**, **Live · Teaching**, **Live · Native** or **Replay** with the original runtime. Live observation pause, container pause, graceful stop, crash and restart have different meanings and must have distinct controls. Never map simulation Reset to deletion of live data.

The app must explain missing Docker prerequisites and keep simulations usable. Show startup, readiness, failure and cleanup progress. A running container is not enough to mark its service ready. A failed deployment must identify what started, what failed and how to clean up this run. Persistent data removal is a separate explicit action.

Interrupted-run recovery is for inspection and explicit cleanup only. It does not resume a run or send commands to its services. Listing, selecting, refreshing or closing Docker Lab never cleans up automatically. Cleanup removes only the explicitly confirmed run's containers, network and image, and recordings are kept separately. Failed or cancelled cleanup reports that resources may remain so the user can refresh and try again.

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

Each check states its scope, starting condition, deadline where relevant, required evidence and expected outcome. Distinguish the application's observation deadline from the system's own timeout.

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

1. **Available:** enter **Docker Lab** directly through the lab chooser or `--lab docker`, configure Task Scheduling with one to six connected workers and 200–1500 ms task time, and choose **Open preview…**. If Docker is unavailable, explain how to start it and keep Algorithm Lab accessible. More deployable templates are planned.
2. **Available:** show the run ID, runtime and deployed instances. Select the client, coordinator or a worker to see its actual Docker container state, registration with the coordinator, current assignment and attempt if known, and the source and age of each observation. An observation that stops refreshing is marked stale; missing data is marked unknown.
3. **Available:** submit a job through the client. Select the busy worker and request a crash, or use the submit-and-crash automation. Record the request, Docker's result, the coordinator's timeout and the next assignment separately. If the job finished first, say so.
4. **Available:** select the stopped worker and restart it. Show when its container starts and when it registers again. If observation stops, mark the last report as stale rather than declaring the worker offline.
5. **Available:** Docker Lab lists locally discovered interrupted runs and excludes active runs. Select a run ID to inspect the actual Docker container states scoped to that run, then confirm cleanup of only that run. Cleanup can be cancelled and is never automatic; failed or cancelled cleanup explains what may remain. Saved recordings are kept and can be opened read-only without contacting Docker. Recovery inspects and cleans up only; it does not resume the run or send it commands.
6. **Next:** make the live diagram, inspector and interrupted-run pattern reusable for more Docker Lab systems. The reusable local Compose lifecycle is now separated from the Task Scheduling service adapter; the first native system still needs its own supported operations and observable behavior.

### First native candidate: three-member etcd

**Proposal, not available today.** Raft is an algorithm. etcd is a distributed key-value store that uses Raft. Algorithm Lab can explain the steps of an election; Docker Lab should show what clients and members actually report.

| Experiment step | Evidence required |
| --- | --- |
| Deploy | Three distinct voting members report the same cluster ID. Record member IDs and the current leader. Leave leader selection to etcd. |
| Establish a baseline | Write a key unique to this run. Read it back and record the returned value and revision. |
| Stop the leader | Confirm the target is still the reported leader just before stopping its container. Record the target and outcome. Stopping a container does not remove a member. |
| Observe recovery | The two remaining voters form a majority. Check that they report the same new leader, read the original value, then write and read a new value. Record any failed requests during the transition. |
| Rejoin and clean up | Restart the original member with its data. Verify its identity and check that it catches up. Remove run-owned resources and report any retained data. |

Declare the observation deadline before the experiment. Check leadership change and successful client operations separately. If the target changed before the stop or the observation window has gaps, mark the affected check **Inconclusive**. Polling can bound when a change was observed; it cannot reveal every vote or the exact election time.

### Later systems

Redis, ZooKeeper, Kafka and HDFS are candidates. Each needs a versioned deployment, a useful client operation, a failure and recovery exercise, documented evidence limits and reliable teardown. The [simulation catalog](../README.md#simulation-catalog) is not a list of supported Docker systems.
