using System.Text.Json;
using WUWAScope.Simulation.Models;

namespace WUWAScope.App.ViewModels;

internal static class MessageLabels
{
    private static readonly Dictionary<MessageKind, string> Labels = Enum.GetValues<MessageKind>()
        .ToDictionary(kind => kind, kind => JsonNamingPolicy.SnakeCaseLower.ConvertName(kind.ToString())
            .Replace('_', ' ').Replace("zab ", "ZAB ").Replace("two pc ", "2PC ")
            .Replace("hdfs ", "HDFS ").Replace("wal ", "WAL ").Replace(" isr ", " ISR "));

    public static string DisplayName(this MessageKind kind) => Labels.GetValueOrDefault(kind, "message");
}
