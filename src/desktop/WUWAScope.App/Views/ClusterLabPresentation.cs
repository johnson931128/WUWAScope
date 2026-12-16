namespace WUWAScope.App.Views;

internal enum ClusterLabAction
{
    Write,
    Stop,
    Restart,
    Verify
}

internal sealed record ClusterLabPresentation(
    string EvidenceFolder,
    string WriteLabel,
    string StopLabel,
    string RestartLabel,
    string VerifyLabel,
    string ValueWatermark,
    string Instructions,
    string TopologyCaption,
    string EvidenceLimit,
    bool PeerTopology,
    bool HasRecoveryCheck)
{
    internal string ReadLabel { get; init; } = "Read selected";
    internal string ManualReadOutcome { get; init; } = "This manual read does not verify recovery.";
    internal string RecoveryTarget { get; init; } = "recovered node";
    internal string RestartOutcome { get; init; } = "Adapter restart completed and Docker reported running.";
    internal TimeSpan OperationTimeout { get; init; } = TimeSpan.FromSeconds(60);
    internal TimeSpan DeployTimeout { get; init; } = TimeSpan.FromSeconds(120);

    internal static ClusterLabPresentation Redis { get; } = new(
        "redis-evidence",
        "Write to primary",
        "Stop selected replica",
        "Restart selected",
        "Verify recovered replica",
        "Value to write",
        "Write an initial value to the primary. Stop a replica, write a different value while it is stopped, restart that replica, then verify by reading from it.",
        "Branches show configured primary-to-replica links, not packet traffic. Role is service-reported; container state is from Docker. Missing reports are unknown; old or failed observations are stale.",
        "A matching read is one observed replication result, not a durability guarantee.",
        PeerTopology: false,
        HasRecoveryCheck: true)
    {
        RecoveryTarget = "recovered replica"
    };

    internal static ClusterLabPresentation ZooKeeper { get; } = new(
        "zookeeper-evidence",
        "Write run znode",
        "Stop selected peer",
        "Restart selected",
        "Verify recovered peer",
        "Value to write",
        "Write an initial value, stop any peer, write a different value while it is stopped, restart that peer, then verify by reading directly from it.",
        "Three equal ZooKeeper peers. No peer-to-peer communication links are inferred; container state is from Docker and server state is reported by ZooKeeper.",
        "A matching read is one observed result, not proof of durability or general correctness.",
        PeerTopology: true,
        HasRecoveryCheck: true)
    {
        RecoveryTarget = "recovered peer"
    };

    internal static ClusterLabPresentation Kafka { get; } = new(
        "kafka-evidence",
        "Write latest record",
        "Stop selected broker",
        "Restart selected broker",
        "Verify cluster read",
        "Record value",
        "Write a baseline record, stop any broker, write a different record while it is stopped, restart it, wait for all three replicas in sync, then read the cluster using the recovered selected broker as bootstrap-server (not from its local storage).",
        "Three equal Kafka brokers. Role is limited to partition leader or replica; container state is from Docker and partition/ISR state is reported by Kafka.",
        "A matching cluster read through the recovered broker is one observed result, not a durability guarantee.",
        PeerTopology: true,
        HasRecoveryCheck: true)
    {
        ReadLabel = "Read cluster via selected broker",
        RecoveryTarget = "cluster through the recovered broker as bootstrap",
        RestartOutcome = "Kafka reported all three replicas in sync; Docker reports the broker running.",
        OperationTimeout = TimeSpan.FromMinutes(4),
        DeployTimeout = TimeSpan.FromMinutes(10)
    };

    internal static ClusterLabPresentation Hdfs { get; } = new(
        "hdfs-evidence",
        "Write file",
        "Stop selected DataNode",
        "Restart DataNode",
        "Verify cluster file read",
        "File content",
        "Write a baseline file. Stop one DataNode, wait for the NameNode to see one live DataNode, then write different content. Restart it; wait for two live DataNodes and restored file replication. Verify separately by reading the file through HDFS from the selected container.",
        "One NameNode and two DataNodes. Docker state is separate from NameNode registration and file replica state.",
        "A matching HDFS client read is one observed result, not proof of durability or general correctness.",
        PeerTopology: false,
        HasRecoveryCheck: true)
    {
        ReadLabel = "Read HDFS via selected node",
        ManualReadOutcome = "Manual HDFS client read only; replication readiness is a separate observation.",
        RecoveryTarget = "HDFS cluster read via the selected container",
        RestartOutcome = "NameNode reports two live DataNodes and file replication is restored.",
        OperationTimeout = TimeSpan.FromSeconds(180),
        DeployTimeout = TimeSpan.FromMinutes(10)
    };
}
