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
        HasRecoveryCheck: true);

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
        HasRecoveryCheck: true);
}
