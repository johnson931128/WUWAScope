<div align="center">

<img src="docs/assets/logo.png" alt="WUWAScope logo" width="96" />

# WUWAScope

**Explore distributed algorithms and operate distributed systems in Docker**

[Docker Lab architecture walkthrough (Traditional Chinese)](https://johnson931128.github.io/WUWAScope/)

[Run locally](#run-locally) · [Simulate a failure](#try-a-failure) · [Try Docker](#try-a-real-worker-failure) · [Scenarios](#simulation-catalog) · [Roadmap](#roadmap)

</div>

WUWAScope has two goals for one desktop app:

1. **Algorithm Lab** — Run a simulated algorithm, slow it down and step through decisions, messages and changes inside each node.
2. **Docker Lab** — Deploy a distributed system, send it work and operate its nodes from the desktop. Docker Lab offers **Teaching Task Scheduling**, **Native etcd**, **Native Redis**, **Native ZooKeeper**, **Native Kafka** and **Native HDFS**. These are bounded experiments, not production deployments.

For example, in Algorithm Lab you can pause just before a worker timeout. In Docker Lab you can stop a real worker container and see when the coordinator notices. Teaching services and native software are two kinds of Docker deployments.

| Runtime | What runs | Availability |
| --- | --- | --- |
| Simulation | 11 local C# teaching models with a simulated clock | **Available now** |
| Teaching Docker | Separate client, coordinator and worker containers | Task Scheduling preview |
| Native Docker | Existing software using its own APIs | etcd, Redis, ZooKeeper, Kafka and HDFS bounded experiments |

**Docker is optional for simulations.** Start the desktop with no arguments to choose between **Algorithm Lab** and **Docker Lab**. Docker Lab's wrapping selector offers six templates. Native Kafka separates replica readiness from a cluster read; Native HDFS separates NameNode registration and file replica readiness from an HDFS client read through the selected container. For HDFS, stop only one DataNode, write different content while it is down, restart it, and verify the file through HDFS—not by reading a container's disk. Evidence is saved separately under `hdfs-evidence`. Docker Lab also lists interrupted local runs for explicit, run-scoped cleanup.

The live deployment path is **C# desktop → Docker Compose → distributed services**. Docker packages each service with its own runtime. A system-specific adapter translates desktop actions into commands the service understands and reads back the results. This lets the desktop work with software written in other languages without rewriting it in C#. See [how native systems fit](docs/ARCHITECTURE.md#integrating-software-written-in-other-languages).

The center shows the client above the coordinator and a row of workers below. Select a box for details in Story. **Fit** frames the diagram and **Arrange** restores the default positions.

![Task Scheduling with a searchable component library and three workers](docs/assets/workspace.png)

## Run locally

Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). From the repository root:

```sh
dotnet build WUWAScope.slnx
dotnet test WUWAScope.slnx
dotnet run --project src/desktop/WUWAScope.App
```

With no arguments the app opens a compact lab chooser. **Docker Lab** has a wrapping selector for six templates. Its shared cluster window is used by Redis, ZooKeeper, Kafka and HDFS. The interrupted-runs list covers all six ComposeRun templates. Cleanup removes only the selected run's containers, network and run-scoped volumes; it removes a private image only for Teaching Task Scheduling and preserves shared system images. Teaching recordings and etcd evidence are saved automatically; the shared cluster window writes evidence only when you choose **Save evidence**. Cleanup preserves recordings and evidence. Each lab has a **Back to labs** path; returning to Algorithm Lab in the same session keeps its current run, draft edits, navigation and selection.

The earlier command-line flags still open Algorithm Lab directly:

```sh
dotnet run --project src/desktop/WUWAScope.App -- --lab docker
dotnet run --project src/desktop/WUWAScope.App -- --lab algorithm --scenario task-scheduling
```

`--lab docker` opens Docker Lab directly and does not start a simulation. `--scenario`, `--open-node`, `--autoplay` and `--tab info` keep their previous behavior.

## Design a worker pool

Open **Explorer → Templates** to search the 11 simulations. Choosing a different template starts a new run. In **Components**, search by name or group. Select an existing machine to open Story, or expand **Outline** to inspect its modules.

In **Distributed Task Scheduling**, drag **Worker** onto the cluster diagram or click the tile for automatic placement. Select a worker and press **Delete**, or right-click it to remove it. Keep one to six workers. The client and coordinator stay fixed. Dashed boxes show proposed additions; pending removals still participate in the active run until you apply the draft.

Use **+** inside a machine to expand its modules and see their current states alongside other machines. Right-click a worker to disconnect its draft link. Drag between its port and the coordinator to reconnect it. Removing a link does not remove the worker or stop the current run. All workers must be connected before applying.

- **Apply & Reset** starts the new cluster paused at time zero. Each worker gets a link to the coordinator.
- **Task time** sets the simulated base execution time, from 200 to 1,500 ms. Each task adds a seeded variation of −60 to +80 ms, with a 200 ms minimum.
- **Discard** returns to the applied membership, connections and timing. Moving a box affects the view immediately. Use **Arrange** to restore automatic placement.
- **Save** writes worker IDs, coordinator connections, manual node positions and task time to JSON. **Open** restores the layout and loads settings into the draft. Earlier worker-count files still open. History and health belong to a run, not a design.

Try the failure below with two workers, then with one. Who can take over when the only worker stops?

## Try a failure

1. Open **Distributed Task Scheduling** with at least two workers. Press **Space** to play. In **Story → Packet Flow**, watch the coordinator accept attempt A1 and the client receive the reply.
2. Press **R** to reset. Press **N** repeatedly until Worker 1 starts task T1, then choose **Crash Worker 1**.
3. Resume playback. Look for the timeout, A1 being marked lost, T1 returning to the queue, and Worker 2 completing A2. Check that the client receives a reply.
4. Compare the crash time with the timeout time. The coordinator learns about the failure only after the worker's regular “I'm alive” messages stop arriving.

Click a node to inspect it, double-click to open its modules, and press **Esc** to go back. Scroll to zoom, drag empty space to pan, or drag a node to change its position. Use **Node Info** for state and **Packet Flow** for events. Simulation playback starts at **0.25x**. Speed changes how quickly you see the simulation, not its outcome.

Moving dots show individual messages. Labels beside links show direction and payload or a count of similar messages travelling together; Raft instead shows message counts on source-node cards, not as link badges. The cluster total counts messages in transit, not bytes. Expand a machine with **+** to see its health, incoming and outgoing counts, and module states.

The current simulation step also has a short narrative above the diagram. It follows the simulation even when Story's event list is filtered.

In **P2P Chord**, the outer arrows follow peer IDs clockwise. Equal spacing shows order, not key range size. Dashed lines across the ring appear only during direct transfers. For example, `Lookup(42)` uses a finger (a routing shortcut) from N0 to N32 before reaching N45.

To inspect a Raft election, launch `raft-leader-election` and press **Step** three times. At this moment Node 5 times out at 537 ms, with 12 vote requests in flight. Briefly play, then pause: the fading message tails show their direction along the route. See the [Raft election diagram](docs/assets/scenario-raft-election.png).

<details>
<summary>Earlier interface: simulation demo and coordinator view</summary>

This recording and some linked screenshots in the catalog show the earlier isometric layout; the Raft election screenshot shows the current flat diagram.

![Earlier simulation playback](docs/assets/demo.gif)

[Download the earlier demo (MP4)](docs/assets/demo.mp4)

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

## Try a real worker failure

1. Start Docker Desktop with Linux containers. Open **Docker Lab** from the chooser (or run with `--lab docker`), keep **Teaching Task Scheduling** selected, keep one to six workers connected, set **Task time** to 200–1500 ms and choose **Open preview…**. You can also choose **Teaching Docker…** under the Task Scheduling draft in Algorithm Lab; the simulation pauses while the preview is open.
2. Select **Deploy locally**. The first build downloads .NET images. Each run gets a private network and a client port reachable only on this computer. Wait for all workers to register. The diagram shows the configured **Client → Coordinator → workers** links. Each box shows Docker container state separately from coordinator registration and assignment; the inspector shows the source, time and age of each observation.
3. **Submit job** sends one timed task. Watch for the coordinator to accept A1 and the client to receive a reply. Select a busy worker to see its container state, coordinator registration and `J1 / A1` assignment. Resize the window or use it at 125% display scaling; boxes adapt and the history pane scrolls.
4. Select a running worker and choose **Crash selected worker**, or use **Submit & crash worker** to submit another task and kill the container that reports starting it. The desktop records the crash request and Docker's result separately from the coordinator's later timeout and next assignment. The coordinator waits three seconds for missing heartbeats before reassigning work. If the task finishes too soon, the log says the fault missed; increase **Task time** to 1500 ms before deploying a new run.
5. After the reply, select the stopped worker and choose **Restart selected worker**. Wait for Docker to show the container running and the coordinator to list the worker as registered again. **Late reply** runs a separate job that holds A1 until another worker's result is accepted.
6. **Stop & clean up** removes this run’s services, network and image. Closing the live window also requests cleanup. **Open recording…** reads saved evidence without contacting Docker; replay hides live controls and never sends commands. On Windows, recordings are under `%LOCALAPPDATA%\WUWAScope\recordings`. Closing the preview returns to where you opened it.
7. If a preview closes before cleanup finishes or cleanup fails, return to **Docker Lab** and find **Interrupted runs**. The list covers interrupted runs from all six ComposeRun templates. Select a run ID to inspect its Docker container states, then confirm cleanup. Only that run's containers, network and run-scoped volumes are removed. Only a private Teaching Task Scheduling image is removed; shared system images, recordings and evidence are preserved. You can cancel inspection or cleanup, refresh the list, and leave the window at any time; cleanup is never automatic.

Each check counts coordinator acceptances for one task from submission through client acknowledgment. The desktop keeps its own actions separate from the coordinator's event sequence. The recording is a read-only history, not a packet animation or proof of correctness. Lines in the live diagram show configured connections only; they do not imply live packet traffic.

## Try a native etcd failover

The **Native etcd** template runs three real etcd voting members (`etcd-1`, `etcd-2`, `etcd-3`) from `quay.io/coreos/etcd:v3.6.18` in one local, run-scoped Docker Compose project. etcd chooses the leader. The desktop observes each member's status and member list through its local client port and records what members and client requests report.

1. Start Docker Desktop with Linux containers. Open **Docker Lab** from the chooser (or run with `--lab docker`), select **Native etcd** and choose **Open etcd window…**. The white etcd window shows three selectable member cards and a guided run; it does not start any container until you choose **Deploy locally**.
2. Choose **Deploy locally** in step 1. Wait until the three voting members report one cluster ID, three distinct member IDs and a unanimous leader. Each card continuously shows role, Docker container state (`running`, `exited` or `unknown`), status, cluster ID, member ID, revision and observation age, or **stale** if the last observation is older than 4 seconds or a read fails. Select a card to inspect the same values and any error in the inspector.
3. Enter a value (the default is `baseline-1`) and choose **Write & read baseline** in step 2. It writes the run key `/wuwascope/<run-id>/baseline`, reads it back, and records the value and revision. The baseline must pass before a leader can be stopped; the free **Write** and **Read** buttons remain available while the run is live for extra requests and log their failures.
4. Select the card that all three members report as **Leader**, then choose **Stop selected leader** in step 3. The adapter re-reads the members and refuses to stop the container unless all three still unanimously report the selected member as leader with the deployed cluster and member IDs. Stopping a container does not remove the member from the cluster. A changed target, failed stop or cancelled stop marks the affected checks **Inconclusive**; there is one stop attempt per run, so clean up and open a new run to try again.
5. Step 4 waits up to the declared 30 seconds for both remaining voting members to report the same new leader. The stopped member is expected to show container `exited` and no etcd report; that requested fault is not counted as a gap in observing the two surviving voters. If survivor observations have gaps, the leadership check is **Inconclusive**; if observations are continuous and no new leader is reported in time, it is **Failed**.
6. Enter a value different from the baseline and choose **Verify after failover** in step 5. It reads the original key, writes the second value and reads it back. Value mismatches, failed requests, cancellations and timeouts are recorded; failures mark the client check **Failed**, while cancellation or timeout marks it **Inconclusive**.
7. Choose **Restart stopped member** in step 6. Step 7 waits up to 30 seconds for that member to report its original member ID and the same cluster ID at a revision at least as high as the highest revision observed in this run before the restart. A different member or cluster ID, or no catch-up under continuous observation by the deadline, is **Failed**; observation gaps or a failed restart make it **Inconclusive**.
8. The right side shows **Leadership change**, **Client operations** and **Rejoin and catch-up** as separate checks. Each shows **Passed**, **Failed**, **Inconclusive** or not started, the reason and event references (`Refs: #…`) into the evidence log. Polling bounds when a change was seen; it does not reveal every vote or the exact election time. A pass is evidence for this run, not proof of the protocol.
9. Evidence is written locally as JSON to `%LOCALAPPDATA%\WUWAScope\etcd-evidence\<run-id>.json`, separate from teaching recordings under `%LOCALAPPDATA%\WUWAScope\recordings\`. etcd persists evidence as actions occur; **Save evidence** also writes it on demand. **Stop & clean up** removes this run's containers, network and volumes; shared images are retained. Closing the window also requests cleanup. If cleanup fails or is cancelled, retry or inspect the run under **Interrupted runs** in Docker Lab. Saved evidence is kept.

## Try native Redis replication

1. Start Docker Desktop with Linux containers. In **Docker Lab**, select **Native Redis** and open its window. No containers start until **Deploy locally**.
2. Deploy one primary (`redis-primary`) and two replicas (`redis-replica-1`, `redis-replica-2`). Select a node to inspect Docker container state separately from the Redis `INFO replication` role (`master` or `slave`). Missing reports are **unknown**; failed or old observations are **stale**.
3. Write an initial value to the primary. Select a replica and choose **Stop selected replica**. Write a different value to the primary while that replica is stopped, then select and restart that same replica. **Verify recovered replica** reads from it and compares the exact value with the latest successful write while it was stopped.
4. The result is **Passed** only for a matching read, **Failed** for a mismatch and otherwise incomplete without a verdict. This is one observed replication result, not proof of durability or general correctness. Redis replication is asynchronous; this template does not configure Sentinel, Redis Cluster or automatic promotion. See the [official Redis replication documentation](https://redis.io/docs/latest/operate/oss_and_stack/management/replication/).
5. Timestamped actions and observations are saved under `%LOCALAPPDATA%\WUWAScope\redis-evidence\` only when you choose **Save evidence** in the shared window. **Stop & clean up** or close the window to request run-scoped cleanup; saved evidence is retained.

## Try native ZooKeeper quorum

The **Native ZooKeeper** template uses three peers (`zk-1`, `zk-2`, `zk-3`) from the pinned `zookeeper:3.9.7` image in a local, run-scoped Compose project. The cards are equal peers: this view does not draw a leader tree or claim peer-to-peer links. Any one peer can be stopped. A write waits for quorum and is sent through a surviving peer; a read is sent directly to the selected peer. Restart waits for ZooKeeper readiness. The run-specific znode prevents values from different runs sharing the same path.

Use **Write run znode**, stop one selected peer, then write a different value while it is stopped. Restart that peer and choose **Verify recovered peer**. The check reads the run-specific znode directly from that peer and compares it with the value written while it was stopped. A match is one observed result, not proof of durability or general correctness. Sampled JSON actions and observations do not expose every proposal, acknowledgment or session event; choose **Save evidence** to write them under `%LOCALAPPDATA%\WUWAScope\zookeeper-evidence\`. See the [ZooKeeper programmer's guide](https://zookeeper.apache.org/doc/r3.9.7/zookeeperProgrammers.html), [ZooKeeper administrator's guide](https://zookeeper.apache.org/doc/r3.9.7/zookeeperAdmin.html) and [official Docker image](https://hub.docker.com/_/zookeeper/). Cleanup is scoped to the run.

## Try native Kafka replica recovery

The **Native Kafka** template uses the official `apache/kafka:4.3.2` image. Three equal brokers (`kafka-1` through `kafka-3`) each also act as a KRaft controller; ZooKeeper is not used. The run creates one topic partition with replication factor 3 and `min.insync.replicas=2`. Reported role is limited to partition leader or replica; the view does not infer other Kafka roles.

Deploy and wait for all three replicas in the partition's ISR (in-sync replica set). Write a baseline record, stop any one broker, wait until the two survivors are in sync, and write a different record through a surviving broker. Restart the stopped broker; restart waits until all three replicas are back in ISR. **Verify cluster read** obtains the latest record through the cluster using the recovered broker as the selected `bootstrap-server`. This is not a read from that broker's local storage. ISR readiness and the cluster read are separate observations/check steps.

Choose **Save evidence** in the shared window to save a record under `%LOCALAPPDATA%\WUWAScope\kafka-evidence\`. It captures desktop actions, sampled Kafka partition/ISR descriptions, container states and client operation results; it is not a complete protocol trace, proof of durability, or proof of general Kafka correctness. The experiment uses combined broker/controller processes and one local Docker host, so it does not model independent machines or failure domains. See the official [Kafka Docker guide](https://kafka.apache.org/43/getting-started/quickstart/) and [Apache Kafka Docker image](https://hub.docker.com/r/apache/kafka). Use this walkthrough to exercise the live Docker path.

## Try native HDFS file replication

The **Native HDFS** template uses `apache/hadoop:3.4.3`: one NameNode and two DataNodes (`datanode-1`, `datanode-2`). The file replication factor is 2, with minimum replication 1. Docker container state, NameNode DataNode registration, and file replica counts are distinct observations.

1. Start Docker Desktop with Linux containers. In **Docker Lab**, select **Native HDFS** and open its window. Deployment/pull can take up to 10 minutes; individual actions can take up to 180 seconds.
2. Deploy and wait for the NameNode and both DataNodes to be ready. Write a baseline file.
3. Select and stop one DataNode. Wait until the NameNode reports one live DataNode, then write different file content while it is stopped.
4. Restart that same DataNode. Wait until the NameNode reports two live DataNodes and file replication is restored.
5. **Verify cluster file read** is a separate HDFS client read performed through the selected container. It is not a direct disk read, and reaching replication readiness alone does not pass the file-read check. Manual reads do not claim recovery verification.

Choose **Save evidence** in the shared window to save actions and observations under `%LOCALAPPDATA%\WUWAScope\hdfs-evidence\`. A matching read is evidence for this run, not proof of durability or general HDFS correctness. See the official [Apache Hadoop 3.4.3 documentation](https://hadoop.apache.org/docs/r3.4.3/) and [Apache Hadoop Docker image](https://hub.docker.com/r/apache/hadoop).

## Roadmap

1. **Operate the teaching cluster from the live diagram.** The lab chooser, direct Docker Lab entry and live Task Scheduling topology are available. Select any client, coordinator or worker to compare Docker container state with coordinator registration and assignment, and crash or restart a selected worker. Docker Lab also lists interrupted runs: select a run ID to inspect its container states and explicitly clean up only that run. Next: make the diagram and inspector reusable for more Docker Lab systems.
2. **Make local deployments reusable.** Task Scheduling and native etcd, Redis, ZooKeeper, Kafka and HDFS use the reusable `ComposeRun` lifecycle and adapter-driven windows. Interrupted-run recovery lists all six templates.
3. **Try native integrations.** etcd, Redis, ZooKeeper, Kafka and HDFS provide bounded guided experiments. Follow the walkthroughs with Docker Desktop using Linux containers.
4. **Expand by system.** Extend the editor, checks and recorded views as each experiment needs them.

See the [Docker Lab acceptance criteria](docs/PRODUCT_SPEC.md#8-docker-lab-roadmap) for the distinction between a working deployment and a verified experiment.

## Project guides

- [Product specification](docs/PRODUCT_SPEC.md) — user workflows, runtime differences and acceptance criteria.
- [Architecture](docs/ARCHITECTURE.md) — current code, planned boundaries and template integration.
- [Contributor guide](AGENTS.md) — engineering rules and verification commands. [Gemini entrypoint](GEMINI.md) uses the same rules.
