using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public sealed class SnapshotValidationTests
{
    [Fact]
    public void RejectsInconsistentRequestClockReceiptsAndPendingOrder()
    {
        var state = Waiting();
        state.Validate();

        Reject("Invalid battle identity", state with { BattleId = 0 }, state with { Player2Id = state.Player1Id },
            state with { PacketCapacity = 0 });
        Reject("Incomplete game snapshot", state with { Battle = null! }, state with { Cycle = null! },
            state with { Accepted = null! }, state with { Mailbox = null! }, state with { Incoming = null! });
        Reject("Invalid reply timeout", state with { ReplyTimeout = TimeSpan.Zero },
            state with { ReplyTimeout = TimeSpan.FromDays(60) });
        Reject("Invalid remaining reply time", state with { WaitRemaining = -TimeSpan.FromSeconds(1) },
            state with { WaitRemaining = state.ReplyTimeout!.Value.Add(TimeSpan.FromSeconds(1)) },
            state with { ReplyTimeout = null }, state with { Cycle = state.Cycle with { OpenStep = null } },
            state with { Cycle = state.Cycle with { RemainingTicks = 1 } },
            state with { Cycle = state.Cycle with { RepliedPlayers = [1, 2] } },
            state with { Cycle = state.Cycle with { RepliedPlayers = null! } },
            state with { EndReason = BattleEndReason.Stopped });
        Reject("Missing reply deadline", state with { WaitRemaining = null });
        Reject("Invalid final status", state with { WaitRemaining = null, EndReason = BattleEndReason.Natural });
        Reject("Unknown end reason", state with { WaitRemaining = null, EndReason = (BattleEndReason)720 });
        Reject("Invalid completed step", state with { CompletedStep = -1 }, state with { CompletedStep = state.Battle.Step + 1 },
            state with { CompletedStep = state.Battle.Step - 1 });
        Reject("Invalid request history",
            WithCycle(state with { WaitRemaining = null }, c => c with { RepliedPlayers = null! }),
            WithCycle(state, c => c with { PublishedSteps = null! }),
            WithCycle(state, c => c with { PublishedSteps = [0, 0] }),
            WithCycle(state, c => c with { PublishedSteps = [-1, 0] }),
            WithCycle(state, c => c with { PublishedSteps = [0, 11] }),
            WithCycle(state with { WaitRemaining = null }, c => c with { RemainingTicks = 11 }),
            WithCycle(state with { WaitRemaining = null }, c => c with { RepliedPlayers = [2, 2] }),
            WithCycle(state, c => c with { RepliedPlayers = [3] }));
        Reject("Invalid gap between requests", WithCycle(state with
        {
            Battle = state.Battle with { Step = 21 }, CompletedStep = 21
        }, c => c with { PublishedSteps = [0, 11], OpenStep = 11 }));
        Reject("Open step was not published", WithCycle(state, c => c with { PublishedSteps = [] }),
            WithCycle(state, c => c with { OpenStep = 1 }));
        Reject("Unexpected open request", state with { WaitRemaining = null, Cycle = state.Cycle with { OpenStep = null } });

        var request = state.OpenRequest!;
        var snapshot = request.Snapshot;
        Reject("Invalid open request", state with { OpenRequest = null },
            state with { OpenRequest = request with { Snapshot = null! } },
            state with { OpenRequest = request with { BattleId = 2 } },
            state with { OpenRequest = request with { Player1Id = 2 } },
            state with { OpenRequest = request with { Player2Id = 1 } },
            WithSnapshot(s => s with { Step = 1 }), WithSnapshot(s => s with { Width = 99 }),
            WithSnapshot(s => s with { Height = 99 }), WithSnapshot(s => s with { Status = BattleStatus.Draw }),
            WithSnapshot(s => s with { WinnerPlayerId = 1 }), WithSnapshot(s => s with { Ships = null! }),
            WithSnapshot(s => s with { Rockets = null! }), WithSnapshot(s => s with { Meteorites = null! }),
            state with { CompletedStep = 9, Battle = state.Battle with { Step = 9 } });

        var packet = Assert.Single(state.Accepted);
        Reject("Invalid accepted packet", state with { Accepted = [null!] },
            WithPacket(p => p with { PlayerId = 3 }), WithPacket(p => p with { MessageId = Guid.Empty }),
            WithPacket(p => p with { Orders = null! }),
            WithPacket(p => p with { Orders = Enumerable.Repeat(p.Orders[0], Receiver.MaxOrdersPerReply + 1).ToArray() }),
            WithPacket(p => p with { ReplyToStep = 1 }), state with { Accepted = [packet, packet] },
            state with { Accepted = [packet, packet with { MessageId = Guid.NewGuid() }] });
        Reject("Invalid packet order", WithPacket(p => p with { Orders = [null!] }),
            WithPacket(p => p with { Orders = [p.Orders[0] with { PlayerId = 2 }] }));
        Reject("Reply history disagrees", WithCycle(state, c => c with { RepliedPlayers = [] }));
        Reject("Incoming queue exceeds", state with { PacketCapacity = 1, Incoming = [packet, packet] });
        Reject("Invalid pending packet order", state with { Incoming = [null!] },
            state with { Incoming = [packet with { Orders = null! }] },
            state with { Incoming = [packet with { MessageId = Guid.NewGuid() }] },
            state with { Incoming = [packet with { ReplyToStep = 1 }] },
            state with { Incoming = [packet with { Orders = [] }] },
            state with { Mailbox = [packet], Incoming = [packet] });

        GameState WithSnapshot(Func<BattleSnapshot, BattleSnapshot> change) =>
            state with { OpenRequest = request with { Snapshot = change(snapshot) } };

        GameState WithPacket(Func<PacketState, PacketState> change) => state with { Accepted = [change(packet)] };
    }

    [Fact]
    public void RejectsInvalidObjectsRulesAndPhysicalHistory()
    {
        var game = Waiting();
        var state = game.Battle;
        var ship = state.Ships[0];
        var rocket = new RocketState(1, 1, new(3, 3), 0, 1);
        var meteorite = new MeteoriteState(2, new(3, 4), 0, 1);
        state = state with { Rockets = [rocket], Meteorites = [meteorite], NextObjectId = 3 };
        game = game with { Battle = state };
        game.Validate();

        Check("Incomplete battle state", s => s with { Config = null! }, Settings(c => c with { InitialShips = null! }),
            Settings(c => c with { MeteoriteSpawns = null! }), Settings(c => c with { RuleConfigs = null }),
            s => s with { CollisionStrategyKeys = null! }, s => s with { Ships = null! }, s => s with { Rockets = null! },
            s => s with { Meteorites = null! }, s => s with { Orders = null! }, s => s with { Events = null! });
        Check("Invalid counters or result", s => s with { Step = -1 }, s => s with { NextObjectId = 0 },
            s => s with { MeteoriteSpawnIndex = -1 }, s => s with { MeteoriteSpawnIndex = 11 },
            s => s with { Status = (BattleStatus)500 }, s => s with { WinnerPlayerId = 1 });
        Check("Missing rule", Settings(c => c with { RuleConfigs = new Dictionary<string, string>() }));
        Check("Invalid battle configuration", Settings(c => c with { MovementJson = "[]" }),
            Settings(c => c with { ShipSpeed = double.NaN }), Settings(c => c with { RocketSpeed = double.NaN }),
            Settings(c => c with { MeteoriteSpeed = double.NaN }), Settings(c => c with { RotationStepRadians = double.NaN }),
            Settings(c => c with { InitialShips = [null!] }), Settings(c => c with
            {
                InitialShips = [new(10, 1, new(1, 1), double.NaN, 0)]
            }), Settings(c => c with { InitialShips = [new(10, 1, new(1, 1), 0, 0, Speed: double.PositiveInfinity)] }),
            Settings(c => c with { MeteoriteSpawns = [null!] }),
            Settings(c => c with { MeteoriteSpawns = [new(new(1, 1), double.NaN)] }));
        Check("Invalid ship state", s => s with { Ships = [null!] }, Ships(ship with { Position = new(-1, 0) }),
            Ships(ship with { BaseDirection = double.NaN }), Ships(ship with { Direction = double.NaN }),
            Ships(ship with { Speed = double.NaN }), Ships(ship with { Speed = -1 }));
        Check("Missing rocket state", s => s with { Rockets = [null!] });
        Check("Missing meteorite state", s => s with { Meteorites = [null!] });
        Check("Invalid projectile or meteorite", Rockets(rocket with { Id = 0 }), Rockets(rocket with { Id = 3 }),
            s => s with { Meteorites = [meteorite with { Id = 1 }] }, Rockets(rocket with { Position = new(-1, 0) }),
            Rockets(rocket with { Direction = double.NaN }), Rockets(rocket with { Speed = double.NaN }),
            Rockets(rocket with { Speed = -1 }));
        Check("Missing queued command", s => s with { Orders = [null!] });
        Check("Invalid battle event", s => s with { Events = [null!] },
            s => s with { Events = [new((BattleEventKind)500)] },
            s => s with { Events = [new(BattleEventKind.OrderRejected, RejectionReason: (OrderResult)500)] });

        static Func<BattleState, BattleState> Settings(Func<BattleConfig, BattleConfig> change) =>
            s => s with { Config = change(s.Config) };
        static Func<BattleState, BattleState> Ships(ShipState item) => s => s with { Ships = [item] };
        static Func<BattleState, BattleState> Rockets(RocketState item) => s => s with { Rockets = [item] };

        void Check(string message, params Func<BattleState, BattleState>[] changes)
        {
            foreach (var change in changes)
                Assert.StartsWith(message, Assert.Throws<InvalidDataException>(() => Battle.Restore(change(state), null)).Message);
        }
    }

    [Fact]
    public void ProgressCannotMoveTheSimulationBackwardOrInventAcceptedAndPublishedHistory()
    {
        var state = Waiting();
        var record = new BattleProgress(null, state.Battle.Events.Length, 0, 0, [1], null, null, 10,
            state.WaitRemaining, 0, 1, null);
        var packet = PacketState.From(2, 0, Guid.NewGuid(), []);
        var invalidFrame = new BattleFrame(9, state.Battle.Status, null, 1, 0, [], [], [], [], []);
        Reject(record with { EventOffset = 0 }, record with { RepliedPlayers = null! },
            record with { Frame = invalidFrame }, record with { Frame = invalidFrame with { Events = null! } },
            record with { MailboxCount = -1 }, record with { IncomingCount = -1 }, record with { IncomingCount = int.MaxValue },
            record with { AcceptedPacket = packet with { ReplyToStep = 1 } },
            record with { OpenStep = 1, AcceptedPacket = packet },
            record with { OpenedRequest = state.OpenRequest, AcceptedPacket = packet },
            record with { IncomingCount = 0, AcceptedPacket = packet },
            record with { OpenedRequest = state.OpenRequest! with { Snapshot = null! } },
            record with { OpenedRequest = state.OpenRequest, OpenStep = 1 },
            record with { OpenedRequest = state.OpenRequest, EndReason = BattleEndReason.Stopped },
            record with { OpenedRequest = state.OpenRequest });

        var closed = state with { EndReason = BattleEndReason.Stopped, WaitRemaining = null, OpenRequest = null };
        Assert.Throws<InvalidDataException>(() => record.Apply(closed));
        Assert.Throws<InvalidDataException>(() => (record with
        {
            EndReason = closed.EndReason, AcceptedPacket = packet
        }).Apply(closed));
        Assert.Null((record with { EndReason = closed.EndReason, WaitRemaining = null }).Apply(closed).OpenRequest);
        Assert.Throws<InvalidDataException>(() => (record with { AcceptedPacket = packet }).Apply(
            state with { OpenRequest = null }));
        var appended = (record with { AcceptedPacket = packet, RepliedPlayers = [1, 2], IncomingCount = 2,
            WaitRemaining = null }).Apply(state);
        appended.Validate();
        Assert.Equal(packet.MessageId, appended.Incoming[1].MessageId);

        void Reject(params BattleProgress[] candidates)
        {
            foreach (var candidate in candidates)
                Assert.Throws<InvalidDataException>(() => candidate.Apply(state));
        }
    }

    [Fact]
    public async Task FinishedSnapshotAndFaultedSnapshotKeepTheLastObservableBoundary()
    {
        var battle = new Battle(new BattleConfig
        {
            InitialShips = [new(1, 1, new(3, 3), 0, 0), new(2, 2, new(3, 3), 0, 0)]
        });
        battle.AdvanceStep();
        var saved = GameState.Create(1, 1, 2, battle, 2);
        Assert.Equal(BattleEndReason.Natural, saved.EndReason);
        Assert.Equal(BattleStatus.Draw, saved.Battle.Status);
        saved.Validate();
        Reject("Missing end reason", saved with { EndReason = null });
        var faulted = saved with { EndReason = BattleEndReason.Faulted, CompletedStep = 0 };
        using var scheduler = new BattleScheduler(1, new NoSnapshots());
        var proxy = scheduler.RestoreBattle(faulted);
        var final = scheduler.Receiver.GetBattleFinished(1, 1)!;
        proxy.Resume();
        var notification = await final.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(BattleEndReason.Faulted, notification.Reason);
        Assert.Equal(0, notification.Step);
        Assert.Null(notification.Snapshot);
    }

    private static GameState Waiting()
    {
        var battle = new Battle(10, 10);
        battle.AddShip(10, 1, new(1, 1), new(1, 0), 0);
        battle.AddShip(20, 2, new(8, 8), new(1, 0), 0);
        var open = new BattleSnapshotRequest(1, 1, 2, battle.GetSnapshot());
        for (var index = 0; index < 10; index++)
            battle.AdvanceStep();
        var packet = PacketState.From(1, 0, Guid.NewGuid(), [BattleOrder.Move(1, 10)]);
        return GameState.Create(1, 1, 2, battle, 2, TimeSpan.FromSeconds(10)) with
        {
            Cycle = new BattleCycleState([0], 0, 0, [1]),
            OpenRequest = open,
            Accepted = [packet],
            Incoming = [packet],
            WaitRemaining = TimeSpan.FromSeconds(5)
        };
    }

    private static GameState WithCycle(GameState state, Func<BattleCycleState, BattleCycleState> change) =>
        state with { Cycle = change(state.Cycle) };

    private static void Reject(string message, params GameState[] candidates)
    {
        foreach (var state in candidates)
            Assert.StartsWith(message, Assert.Throws<InvalidDataException>(() => state.Validate()).Message);
    }

    private sealed class NoSnapshots : IBattleSnapshotSink
    {
        public void Enqueue(BattleSnapshotRequest request) =>
            throw new InvalidOperationException("The finished battle cannot open a new request.");
    }
}
