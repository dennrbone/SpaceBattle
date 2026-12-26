using SpaceBattle.Core;

namespace SpaceBattle.Server;

internal sealed class ServerOptions
{
    public string Url { get; init; } = "http://127.0.0.1:8080";
    public string SnapshotPath { get; init; } = "state/spacebattle.json";
    public int WorkerCount { get; init; } = 2;
    public int InboxCapacity { get; init; } = 1024;
    public int GameQueueCapacity { get; init; } = 128;
    public int CommandQuantum { get; init; } = 8;
    public int QuantumMilliseconds { get; init; } = 10;
    public int WebTurnMilliseconds { get; init; } = 250;
    public Dictionary<int, string> AgentTokens { get; init; } = [];
    public InitialGame[] Games { get; init; } = [];
}

internal sealed record InitialGame(int GameId, int FirstPlayerId, int SecondPlayerId, BattleConfig Config);
