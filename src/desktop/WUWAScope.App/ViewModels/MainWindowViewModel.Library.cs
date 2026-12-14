using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WUWAScope.App.Workspace;
using WUWAScope.Simulation.Models;

namespace WUWAScope.App.ViewModels;

/// <summary>A named group of component tiles shown in the left library.</summary>
public sealed record ComponentGroupItem(string Name, IReadOnlyList<ComponentTileItem> Items);

/// <summary>
/// One palette tile. A tile either selects an existing node from the current run or adds a
/// worker to the Task Scheduling draft. It never invents a component that the scenario lacks.
/// </summary>
public sealed record ComponentTileItem(
    string NodeId,
    string Name,
    string GlyphKind,
    string ToolTip,
    bool IsDraftAdd,
    bool IsEnabled,
    bool IsSelected,
    string AutomationName);

/// <summary>One scenario template. All entries start a fresh run when selected.</summary>
public sealed record TemplateListItem(
    string Id,
    string Name,
    string Category,
    bool IsActive,
    string ToolTip)
{
    public string StatusText => IsActive ? "Current" : string.Empty;
}

/// <summary>
/// Left library: components for the active simulation and the list of runnable templates.
/// Marked partial so the main view model can own navigation, playback and design commands.
/// </summary>
public partial class MainWindowViewModel
{
    private string? _libraryKey;
    private bool _isRefreshingLibrary;

    [ObservableProperty]
    private string? _librarySearchText = string.Empty;

    [ObservableProperty]
    private bool _isComponentsTabSelected = true;

    [ObservableProperty]
    private bool _isOutlineExpanded = true;

    public ObservableCollection<ComponentGroupItem> ComponentGroups { get; } = [];

    public ObservableCollection<TemplateListItem> TemplateItems { get; } = [];

    public bool IsTemplatesTabSelected => !IsComponentsTabSelected;

    public bool HasLibrarySearch => !string.IsNullOrWhiteSpace(LibrarySearchText);

    public bool HasVisibleComponentGroups => ComponentGroups.Count > 0;

    public bool HasVisibleTemplates => TemplateItems.Count > 0;

    public string OutlineHeaderLabel => IsOutlineExpanded ? "▾ Outline" : "▸ Outline";

    public string ComponentEmptyMessage => HasLibrarySearch
        ? "No components match your search."
        : "No components are available for this simulation.";

    public string TemplateEmptyMessage => HasLibrarySearch
        ? "No templates match your search."
        : "No templates are available.";

    /// <summary>Explains why the Worker tile is dimmed once the draft is full.</summary>
    public string WorkerLimitNote =>
        $"Worker limit reached ({TaskSchedulingDesign.MaxWorkers} in the draft).";

    public bool ShowWorkerLimitNote => CanEditDesign && !CanAddWorker && !HasLibrarySearch;

    /// <summary>
    /// The main view model refreshes the tree, inspector and story through its own helpers.
    /// The library observes the same notifications here so it stays in step without a second
    /// copy of scenario or draft state.
    /// </summary>
    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);

        if (_isRefreshingLibrary || e.PropertyName is null)
        {
            return;
        }

        if (e.PropertyName is nameof(CurrentState)
            or nameof(SelectedNodeId)
            or nameof(DraftWorkerCount)
            or nameof(CanEditDesign)
            or nameof(CanAddWorker))
        {
            RefreshLibrary();
        }
    }

    partial void OnLibrarySearchTextChanged(string? value)
    {
        OnPropertyChanged(nameof(HasLibrarySearch));
        RefreshLibrary(force: true);
    }

    partial void OnIsComponentsTabSelectedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsTemplatesTabSelected));
    }

    partial void OnIsOutlineExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(OutlineHeaderLabel));
    }

    [RelayCommand]
    public void ShowComponentsTab() => IsComponentsTabSelected = true;

    [RelayCommand]
    public void ShowTemplatesTab() => IsComponentsTabSelected = false;

    [RelayCommand]
    public void ClearLibrarySearch() => LibrarySearchText = string.Empty;

    [RelayCommand]
    public void ToggleOutline() => IsOutlineExpanded = !IsOutlineExpanded;

    [RelayCommand]
    public void ActivateComponent(ComponentTileItem? tile)
    {
        if (tile is null || !tile.IsEnabled)
        {
            return;
        }

        if (tile.IsDraftAdd)
        {
            AddWorker();
            return;
        }

        if (!string.IsNullOrWhiteSpace(tile.NodeId))
        {
            SelectNode(tile.NodeId);
        }
    }

    [RelayCommand]
    public void SelectTemplate(string? templateId)
    {
        if (string.IsNullOrWhiteSpace(templateId))
        {
            return;
        }

        // Choosing the template that is already running must not reset the current run.
        if (string.Equals(templateId, CurrentState.ScenarioId, StringComparison.Ordinal))
        {
            return;
        }

        var descriptor = Scenarios.FirstOrDefault(s => s.Id == templateId);
        if (descriptor is null || !descriptor.IsAvailable)
        {
            return;
        }

        SelectScenario(templateId);
    }

    private void RefreshLibrary(bool force = false)
    {
        var state = CurrentState;
        if (_isRefreshingLibrary || state is null)
        {
            return;
        }

        var key =
            $"{state.ScenarioId}|{state.Nodes.Count}|{SelectedNodeId}|{DraftWorkerCount}|{CanEditDesign}|{LibrarySearchText}";

        if (!force && string.Equals(key, _libraryKey, StringComparison.Ordinal))
        {
            return;
        }

        _isRefreshingLibrary = true;
        try
        {
            _libraryKey = key;
            RebuildComponentGroups();
            RebuildTemplateItems();

            OnPropertyChanged(nameof(HasVisibleComponentGroups));
            OnPropertyChanged(nameof(HasVisibleTemplates));
            OnPropertyChanged(nameof(ComponentEmptyMessage));
            OnPropertyChanged(nameof(TemplateEmptyMessage));
            OnPropertyChanged(nameof(ShowWorkerLimitNote));
        }
        finally
        {
            _isRefreshingLibrary = false;
        }
    }

    private void RebuildComponentGroups()
    {
        ComponentGroups.Clear();

        var groups = CurrentState.ScenarioId == "task-scheduling"
            ? BuildTaskSchedulingGroups()
            : BuildScenarioNodeGroups();

        var query = LibrarySearchText?.Trim() ?? string.Empty;

        foreach (var group in groups)
        {
            IReadOnlyList<ComponentTileItem> items = query.Length == 0
                ? group.Items
                : group.Items
                    .Where(tile => MatchesComponent(group.Name, tile, query))
                    .ToList();

            if (items.Count > 0)
            {
                ComponentGroups.Add(new ComponentGroupItem(group.Name, items));
            }
        }
    }

    private List<ComponentGroupItem> BuildTaskSchedulingGroups()
    {
        var pipeline = new List<ComponentTileItem>();

        var client = CurrentState.Nodes.FirstOrDefault(n => n.Id == "client");
        if (client is not null)
        {
            pipeline.Add(CreateNodeTile(
                client,
                "client",
                $"Select {client.Name} in the current run."));
        }

        var coordinator = CurrentState.Nodes.FirstOrDefault(n => n.Id == "coordinator");
        if (coordinator is not null)
        {
            pipeline.Add(CreateNodeTile(
                coordinator,
                "coordinator",
                $"Select {coordinator.Name} in the current run."));
        }

        var workerToolTip = !CanEditDesign
            ? "Worker editing is not available for this run."
            : CanAddWorker
                ? $"Click to add a worker or drag onto the canvas. {DraftWorkerCount} of {TaskSchedulingDesign.MaxWorkers} workers in the draft."
                : $"Worker limit reached ({TaskSchedulingDesign.MaxWorkers}). Remove a worker from the draft to change the pool.";

        var worker = new ComponentTileItem(
            NodeId: string.Empty,
            Name: "Worker",
            GlyphKind: "worker",
            ToolTip: workerToolTip,
            IsDraftAdd: true,
            IsEnabled: CanAddWorker,
            IsSelected: false,
            AutomationName: "Add a worker to the draft");

        return
        [
            new ComponentGroupItem("Task pipeline", pipeline),
            new ComponentGroupItem("Worker pool", [worker])
        ];
    }

    private List<ComponentGroupItem> BuildScenarioNodeGroups()
    {
        var groupOrder = ComponentGroupOrder(CurrentState.ScenarioId);
        var map = new Dictionary<string, List<ComponentTileItem>>(StringComparer.Ordinal);

        foreach (var node in CurrentState.Nodes)
        {
            var groupName = ClassifyComponentGroup(CurrentState.ScenarioId, node);
            if (!map.TryGetValue(groupName, out var tiles))
            {
                tiles = [];
                map[groupName] = tiles;
            }

            tiles.Add(CreateNodeTile(
                node,
                ResolveGlyphKind(CurrentState.ScenarioId, node),
                $"Select {node.Name} in the current run."));
        }

        var groups = new List<ComponentGroupItem>();

        foreach (var name in groupOrder)
        {
            if (map.Remove(name, out var tiles))
            {
                groups.Add(new ComponentGroupItem(name, tiles));
            }
        }

        foreach (var pair in map)
        {
            groups.Add(new ComponentGroupItem(pair.Key, pair.Value));
        }

        return groups;
    }

    private void RebuildTemplateItems()
    {
        TemplateItems.Clear();

        var query = LibrarySearchText?.Trim() ?? string.Empty;

        foreach (var scenario in Scenarios.Where(s => s.IsAvailable))
        {
            var (name, category) = DescribeTemplate(scenario.Id);

            if (query.Length > 0 &&
                !name.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !category.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !scenario.Title.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var isActive = string.Equals(scenario.Id, CurrentState.ScenarioId, StringComparison.Ordinal);
            TemplateItems.Add(new TemplateListItem(
                scenario.Id,
                name,
                category,
                isActive,
                isActive ? "This template is already running." : "Selecting this template starts a new run."));
        }
    }

    private ComponentTileItem CreateNodeTile(NodeState node, string glyphKind, string toolTip) =>
        new(
            NodeId: node.Id,
            Name: node.Name,
            GlyphKind: glyphKind,
            ToolTip: toolTip,
            IsDraftAdd: false,
            IsEnabled: true,
            IsSelected: string.Equals(node.Id, SelectedNodeId, StringComparison.Ordinal),
            AutomationName: $"Select {node.Name}");

    private static bool MatchesComponent(string groupName, ComponentTileItem tile, string query) =>
        tile.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        groupName.Contains(query, StringComparison.OrdinalIgnoreCase);

    private static string ClassifyComponentGroup(string scenarioId, NodeState node) => scenarioId switch
    {
        "logical-clocks" => "Processes",
        "global-snapshots" => "Accounts",
        "raft-leader-election" => "Voting servers",
        "zookeeper-coordination" => node.Role switch
        {
            NodeRole.Client => "Clients",
            NodeRole.StorageNode => "Storage",
            _ => "Ensemble"
        },
        "p2p-chord-gossip" => "Ring peers",
        "two-phase-commit-occ" => node.Id switch
        {
            "tx-client" => "Client",
            "tx-coord" => "Coordinator",
            _ => "Participants"
        },
        "lsm-tree-leveldb" => node.Id switch
        {
            "lsm-client" => "Client",
            "lsm-wal" or "lsm-memtable" => "Write path",
            "lsm-compactor" => "Maintenance",
            _ => "Levels"
        },
        "hdfs-spark-lineage" => node.Id switch
        {
            "hs-client" => "Client",
            "hs-namenode" => "Metadata",
            _ => "Storage"
        },
        "kafka-streaming-isr" => node.Id is "kf-b1" or "kf-b2" or "kf-b3" ? "Brokers" : "Clients",
        "blockchain-pow-fork" => node.Id switch
        {
            "bc-miner-a" or "bc-miner-b" => "Miners",
            "bc-rogue" => "Tamper test",
            _ => "Full nodes"
        },
        _ => "Nodes"
    };

    private static IReadOnlyList<string> ComponentGroupOrder(string scenarioId) => scenarioId switch
    {
        "zookeeper-coordination" => ["Ensemble", "Clients", "Storage"],
        "two-phase-commit-occ" => ["Client", "Coordinator", "Participants"],
        "lsm-tree-leveldb" => ["Client", "Write path", "Levels", "Maintenance"],
        "hdfs-spark-lineage" => ["Client", "Metadata", "Storage"],
        "kafka-streaming-isr" => ["Clients", "Brokers"],
        "blockchain-pow-fork" => ["Miners", "Full nodes", "Tamper test"],
        _ => []
    };

    private static string ResolveGlyphKind(string scenarioId, NodeState node) => scenarioId switch
    {
        "logical-clocks" => "process",
        "global-snapshots" => "account",
        "raft-leader-election" => "server",
        "zookeeper-coordination" => node.Role switch
        {
            NodeRole.Client => "client",
            NodeRole.StorageNode => "storage",
            _ => "server"
        },
        "p2p-chord-gossip" => "peer",
        "two-phase-commit-occ" => node.Id switch
        {
            "tx-client" => "client",
            "tx-coord" => "coordinator",
            _ => "storage"
        },
        "lsm-tree-leveldb" => node.Id switch
        {
            "lsm-client" => "client",
            "lsm-memtable" => "memory",
            "lsm-compactor" => "compactor",
            _ => "storage"
        },
        "hdfs-spark-lineage" => node.Id switch
        {
            "hs-client" => "client",
            "hs-namenode" => "metadata",
            _ => "storage"
        },
        "kafka-streaming-isr" => node.Id switch
        {
            "kf-producer" => "client",
            "kf-b1" or "kf-b2" or "kf-b3" => "broker",
            _ => "process"
        },
        "blockchain-pow-fork" => node.Id switch
        {
            "bc-miner-a" or "bc-miner-b" => "miner",
            _ => "node"
        },
        _ => node.Role switch
        {
            NodeRole.Client => "client",
            NodeRole.Coordinator => "coordinator",
            NodeRole.Worker => "worker",
            NodeRole.StorageNode => "storage",
            NodeRole.Process => "process",
            NodeRole.Account => "account",
            NodeRole.PeerNode => "peer",
            _ => "server"
        }
    };

    private static (string Name, string Category) DescribeTemplate(string scenarioId) => scenarioId switch
    {
        "task-scheduling" => ("Task Scheduling", "Scheduling & faults"),
        "logical-clocks" => ("Logical Clocks", "Time & causality"),
        "global-snapshots" => ("Global Snapshots", "Consistent cuts"),
        "raft-leader-election" => ("Raft Leader Election", "Consensus"),
        "zookeeper-coordination" => ("ZooKeeper", "Coordination"),
        "p2p-chord-gossip" => ("Chord & Gossip", "Peer-to-peer"),
        "two-phase-commit-occ" => ("2PC & OCC", "Transactions"),
        "lsm-tree-leveldb" => ("LSM Tree", "Storage"),
        "hdfs-spark-lineage" => ("HDFS & Spark", "Data processing"),
        "kafka-streaming-isr" => ("Kafka ISR", "Streaming"),
        "blockchain-pow-fork" => ("Blockchain PoW", "Ledger"),
        _ => (scenarioId, "Simulation")
    };
}
