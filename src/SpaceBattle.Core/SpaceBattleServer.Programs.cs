namespace SpaceBattle.Core;

public sealed partial class SpaceBattleServer
{
    public ProgramVersion UploadProgram(AuthSession session, string language, string sourceCode)
    {
        var playerId = RequirePlayerId(session);
        var reasons = ValidateProgram(language, sourceCode);
        var status = reasons.Count == 0 ? ProgramStatus.Admitted : ProgramStatus.Rejected;
        var version = new ProgramVersion(nextVersionId++, playerId, language, sourceCode, status, reasons);
        programVersions.Add(version.VersionId, version);
        return version;
    }

    public ProgramVersion GetProgramVersion(int versionId) => programVersions[versionId];

    public IReadOnlyList<ProgramVersion> GetPlayerPrograms(int playerId) =>
        programVersions.Values.Where(version => version.PlayerId == playerId).OrderBy(version => version.VersionId).ToArray();

    private IReadOnlyList<string> ValidateProgram(string language, string sourceCode)
    {
        var launch = runtime.Launch(language, sourceCode);
        if (!launch.Succeeded)
            return launch.Errors;

        using var session = launch.Session!;
        var probeSnapshot = CreateProbeSnapshot();
        IReadOnlyList<BattleOrder> probeOrders;
        try
        {
            probeOrders = session.DecideOrders(1, probeSnapshot);
        }
        catch (Exception error)
        {
            return [$"Program threw during contract check: {error.Message}"];
        }

        if (probeOrders is null)
            return ["Program returned null instead of an order list."];

        foreach (var order in probeOrders)
        {
            if (order.PlayerId != 1 || order.ShipId != 10)
                return ["Program issued an order outside its own ship contract."];
        }

        return [];
    }

    private static BattleSnapshot CreateProbeSnapshot() => new(
        6,
        6,
        0,
        BattleStatus.InProgress,
        null,
        [
            new ShipSnapshot(10, 1, new(1, 1), 0d, new(1, 0), 3, 2, false, true),
            new ShipSnapshot(20, 2, new(4, 4), Math.PI, new(-1, 0), 3, 2, false, true)
        ],
        [],
        []);

    private ProgramVersion ResolveAdmittedVersion(int playerId, int? requestedVersionId)
    {
        if (requestedVersionId is int versionId)
        {
            if (!programVersions.TryGetValue(versionId, out var version)
                || version.PlayerId != playerId
                || version.Status != ProgramStatus.Admitted)
                throw new InvalidOperationException("Requested program version is not an admitted version owned by the player.");

            return version;
        }

        return programVersions.Values
            .Where(version => version.PlayerId == playerId && version.Status == ProgramStatus.Admitted)
            .OrderByDescending(version => version.VersionId)
            .FirstOrDefault()
            ?? throw new InvalidOperationException("Player has no admitted program version.");
    }
}
