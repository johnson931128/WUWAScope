<div align="center">

<img src="docs/assets/logo.png" alt="WUWAScope logo" width="96" />

# WUWAScope

**A visual platform for distributed systems experiments and verification**

[Run locally](#run-locally) · [Try a failure](#try-a-failure) · [Scenarios](#simulation-catalog) · [Roadmap](#roadmap) · [Product spec](docs/PRODUCT_SPEC.md)

</div>

What happens to a task when its worker crashes? In WUWAScope, you can stop the worker, watch the coordinator wait for missing heartbeats, and check which attempt finally reaches the client.

The goal is to **design a system, deploy it, observe it, introduce a fault, check the outcome, and replay the evidence** in one desktop workspace.

| Runtime | What runs | Availability |
| --- | --- | --- |
| Simulation | 11 local C# teaching models with a simulated clock | **Available now** |
| Teaching Docker | Separate programs built for learning, starting with a client, coordinator and workers | Planned |
| Native Docker | Existing software, such as Apache Kafka or etcd, using its own management interfaces | Planned |

Today you can rearrange nodes in a preset scenario and inspect the results yourself. Editing cluster membership, deploying containers and generating verification reports are planned. **Docker is not required to run the app.**

![Simulation playback in the Avalonia desktop app](docs/assets/demo.gif)

[Download the simulation demo (MP4)](docs/assets/demo.mp4)

## Run locally

Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). From the repository root:

```sh
dotnet build WUWAScope.slnx
dotnet test WUWAScope.slnx
dotnet run --project src/desktop/WUWAScope.App
```

## Try a failure

1. Open **Distributed Task Scheduling**. Press **Space** to play. In **Story → Packet Flow**, watch the coordinator accept attempt A1 and the client receive the reply.
2. Press **R** to reset. Press **N** repeatedly until Worker 1 starts task T1, then choose **Crash Worker 1**.
3. Resume playback. Look for the timeout, A1 being marked lost, T1 returning to the queue, and Worker 2 completing A2. Check that the client receives a reply.
4. Compare the crash time with the timeout time. The coordinator learns about the failure only after the worker's regular “I'm alive” messages stop arriving.

Click a node to inspect it, double-click to open its modules, and press **Esc** to go back. Scroll to zoom, drag empty space to pan, or drag a node to change its position. Use **Node Info** for state and **Packet Flow** for events. Playback speed changes how quickly you see the simulation, not its outcome.

<details>
<summary>Inside the simulated coordinator</summary>

![Coordinator modules on the isometric canvas](docs/assets/scenario-coordinator-inside.png)

</details>

## Simulation catalog

These are simplified models. For example, the Kafka scenario does not start a Kafka broker. The [course notes](https://github.com/johnson931128/Distributed-System/blob/main/notes/README.md) provide background; each model has its own assumptions.

| Scenario ID | Question to explore |
| --- | --- |
| `task-scheduling` | [Which attempt finishes after a crash?](docs/assets/scenario-task-scheduling.png) |
| `logical-clocks` | [Can two events be independent?](docs/assets/scenario-logical-clocks.png) |
| `global-snapshots` | [Where is money while a transfer is in flight?](docs/assets/scenario-global-snapshots.png) |
| `raft-leader-election` | [How does a new leader win a majority?](docs/assets/scenario-raft-election.png) |
| `zookeeper-coordination` | How can storage reject a former lock holder's write? |
| `p2p-chord-gossip` | How do peers find a key and spread updates? |
| `two-phase-commit-occ` | Why can a transfer stall after the coordinator fails? |
| `lsm-tree-leveldb` | How are buffered writes saved and merged? |
| `hdfs-spark-lineage` | Which missing data must be recomputed? |
| `kafka-streaming-isr` | Which replicas must confirm a write? |
| `blockchain-pow-fork` | What happens when two miners extend the same chain? |

Use an ID from the table to launch a scenario, or open a node directly:

```sh
dotnet run --project src/desktop/WUWAScope.App -- --scenario raft-leader-election --autoplay
dotnet run --project src/desktop/WUWAScope.App -- --open-node coordinator --tab info
```

## Roadmap

1. **Editable workspace:** Start from a Task Scheduling template, change the worker count, validate connections, and save and reopen the design.
2. **First Docker experiment:** Deploy that design locally, submit a job, crash its worker and watch another worker finish it. Stop and clean up the lab from the desktop.
3. **Verification and replay:** Link each check to recorded evidence. Report missing evidence explicitly. Review a saved run without starting containers again.
4. **More systems and views:** Add a teaching Raft cluster and native systems such as Kafka. Compare elections, partitions and message sequences using views suited to each system.

## Project guides

- [Product specification](docs/PRODUCT_SPEC.md) — user workflows, runtime differences and acceptance criteria.
- [Architecture](docs/ARCHITECTURE.md) — current code, planned boundaries and template integration.
- [Contributor guide](AGENTS.md) — engineering rules and verification commands. [Gemini entrypoint](GEMINI.md) uses the same rules.
