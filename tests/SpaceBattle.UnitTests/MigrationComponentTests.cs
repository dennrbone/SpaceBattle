using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SpaceBattle.Core;
using SpaceBattle.Server;

namespace SpaceBattle.UnitTests;

public sealed class MigrationComponentTests
{
    private const int RemoteBattle = 1 << MigrationOptions.LocalIdBits | 4;
    private const string ManagementKey = "migration-component-management-key-1234";
    private const string PeerKey = "migration-component-peer-key-0000000000";

    [Fact]
    public async Task AuthorizedTargetStagesValidatesAndCommitsIdempotentlyWithoutRunningAStagedGame()
    {
        await using var target = await Node.StartAsync();
        var ticket = new TransferTicket(Guid.NewGuid(), RemoteBattle, 1, 0, 1);
        var state = State(RemoteBattle);
        var service = target.Service;
        Assert.False(target.Scheduler.Receiver.IsParticipant(RemoteBattle, 1));

        using (var missingBattle = new HttpRequestMessage(HttpMethod.Post, "/control/battles/9/save"))
        {
            using var denied = await target.Client.SendAsync(missingBattle);
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        }
        using (var missingBattle = new HttpRequestMessage(HttpMethod.Post, "/control/battles/9/save"))
        {
            missingBattle.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ManagementKey);
            using var missing = await target.Client.SendAsync(missingBattle);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }
        await CheckStatus("stage", null, HttpStatusCode.BadRequest);
        foreach (var invalid in new[]
        {
            ticket with { BattleId = 0 }, ticket with { TransferId = Guid.Empty }, ticket with { Target = 1 },
            ticket with { Epoch = 0 }, ticket with { Source = 2 }
        })
            await Assert.ThrowsAsync<InvalidDataException>(() => service.IncomingAsync("stage", invalid, state));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.IncomingAsync("bad-operation", ticket, state));

        await CheckStatus("stage", new TransferOffer(ticket, state), HttpStatusCode.Unauthorized, token: ManagementKey);
        await CheckStatus("stage", new TransferOffer(ticket, state), HttpStatusCode.Unauthorized, node: "not-an-id");
        await CheckStatus("stage", new TransferOffer(ticket, state), HttpStatusCode.Unauthorized, node: "2");
        await CheckStatus("stage", new TransferOffer(ticket with { Source = 2 }, state), HttpStatusCode.BadRequest);
        await CheckStatus("stage", new TransferOffer(ticket with { Target = 2 }, state), HttpStatusCode.BadRequest);
        await CheckStatus("stage", new TransferOffer(ticket with { TransferId = Guid.NewGuid() }, state), HttpStatusCode.BadRequest);
        await CheckStatus("status", ticket with { BattleId = RemoteBattle + 1 }, HttpStatusCode.BadRequest);
        await CheckStatus("misspelled", ticket, HttpStatusCode.NotFound);
        await CheckStatus("status", ticket, HttpStatusCode.NotFound);
        await CheckStatus("commit", new TransferOffer(ticket, state), HttpStatusCode.Conflict);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CheckpointAsync(RemoteBattle));

        await CheckStatus("stage", new TransferOffer(ticket, state with { Player1Login = "wrong" }), HttpStatusCode.BadRequest);
        await CheckStatus("stage", new TransferOffer(ticket, state), HttpStatusCode.OK, TransferPhase.Staged);
        await CheckStatus("stage", new TransferOffer(ticket, state), HttpStatusCode.OK, TransferPhase.Staged);
        await CheckStatus("status", ticket, HttpStatusCode.OK, TransferPhase.Staged);
        await CheckStatus("status", ticket with { Epoch = 2 }, HttpStatusCode.Conflict);
        Assert.False(target.Scheduler.Receiver.IsParticipant(RemoteBattle, 1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CheckpointAsync(RemoteBattle));
        var unrelatedTicket = ticket with { TransferId = Guid.NewGuid() };
        Assert.Equal(TransferPhase.Aborted, (await service.IncomingAsync("abort", unrelatedTicket, null))!.Phase);
        Assert.Equal(TransferPhase.Staged, service.GetStatus(RemoteBattle, ticket.TransferId)!.Phase);

        var changed = state with { Battle = state.Battle with { Events = [] } };
        await CheckStatus("commit", new TransferOffer(ticket, changed), HttpStatusCode.BadRequest);
        Assert.False(target.Scheduler.Receiver.IsParticipant(RemoteBattle, 1));
        await CheckStatus("commit", new TransferOffer(ticket, state), HttpStatusCode.OK, TransferPhase.Committed);
        await CheckStatus("commit", new TransferOffer(ticket, state), HttpStatusCode.OK, TransferPhase.Committed);
        await CheckStatus("abort", ticket, HttpStatusCode.OK, TransferPhase.Committed);
        await CheckStatus("stage", new TransferOffer(ticket, state), HttpStatusCode.OK, TransferPhase.Committed);
        Assert.True(target.Scheduler.Receiver.IsParticipant(RemoteBattle, 1));
        var saved = await service.CheckpointAsync(RemoteBattle);
        Assert.Equal(state.Battle.Events, saved.Battle.Events);
        Assert.Equal(state.Player1Id, saved.Player1Id);
        Assert.Single(target.Scheduler.GetWorkerLoads(), load => load.AssignedBattles == 1);

        async Task CheckStatus(string operation, object? body, HttpStatusCode status, TransferPhase? phase = null,
            string node = "1", string token = PeerKey)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post,
                $"/internal/transfers/{RemoteBattle}/{ticket.TransferId:D}/{operation}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Add("X-SpaceBattle-Node", node);
            request.Content = JsonContent.Create(body, options: GameState.Json);
            if (operation == "stage" && phase == TransferPhase.Staged)
                request.Headers.Add("X-Test-Buffered", "1");
            using var response = await target.Client.SendAsync(request);
            Assert.Equal(status, response.StatusCode);
            if (phase.HasValue)
                Assert.Equal(phase.Value, (await response.Content.ReadFromJsonAsync<MigrationResult>(GameState.Json))!.Phase);
        }
    }

    [Fact]
    public async Task LocalSaveAdmissionAndNetworkFailureKeepOneOwnerAndCanBeRetried()
    {
        await using var node = await Node.StartAsync();
        var service = node.Service;
        var config = new BattleConfig { InitialShips = [new(10, 1, new(1, 1), 0, 0), new(20, 2, new(8, 8), 0, 0)] };
        var request = new StartBattleRequest(1, 2, config);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateAsync(RemoteBattle, request, 2, null));
        await Assert.ThrowsAsync<InvalidDataException>(() => service.CreateAsync(1, request with { Player2Id = 3 }, 2, null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateAsync(0, request, 2, null));
        await Assert.ThrowsAsync<InvalidDataException>(() => service.CreateAsync(1, request with { Player1Id = 2 }, 2, null));
        await Assert.ThrowsAsync<InvalidDataException>(() => service.CreateAsync(1, request with
        {
            Config = config with { InitialShips = [null!] }
        }, 2, null));
        await Assert.ThrowsAsync<InvalidDataException>(() => service.CreateAsync(1, request with { Config = null! }, 2, null));
        await Assert.ThrowsAsync<InvalidDataException>(() => service.CreateAsync(1, request with
        {
            Config = config with { InitialShips = null! }
        }, 2, null));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.CheckpointAsync(99));
        Assert.Equal(ReplyReceipt.UnknownBattle, (await service.ReceiveAsync(99, 1, 0, Guid.NewGuid(), [])).Receipt);
        await service.CreateAsync(1, request, 2, null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateAsync(1, request, 2, null));
        await Assert.ThrowsAsync<InvalidDataException>(() => service.MoveAsync(1, new MoveBattleRequest(1, Guid.Empty)));
        await Assert.ThrowsAsync<InvalidDataException>(() => service.MoveAsync(1, new MoveBattleRequest(2, Guid.NewGuid())));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (node.Scheduler.Receiver.GetOpenRequest(1, 1) is null)
            await Task.Delay(5, timeout.Token);

        var transfer = new MoveBattleRequest(1, Guid.NewGuid());
        var message = Guid.NewGuid();
        var accepted = service.ReceiveAsync(1, 1, 0, message, [BattleOrder.Move(1, 10)]);
        var checkpoint = SaveOrObserveTransfer();
        var moving = service.MoveAsync(1, transfer);
        await Task.WhenAll(accepted, checkpoint, moving);
        Assert.Equal(TransferPhase.Aborted, (await moving).Phase);
        Assert.Equal(TransferPhase.Aborted, (await service.MoveAsync(1, transfer)).Phase);
        Assert.Equal(ReplyReceipt.Accepted, (await service.ReceiveAsync(1, 1, 0, message, [BattleOrder.Move(1, 10)])).Receipt);
        await service.CreateAsync(2, request, 2, null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.MoveAsync(2, transfer));
        var saved = await service.CheckpointAsync(1);
        Assert.Equal(message, Assert.Single(saved.Accepted).MessageId);
        Assert.Null(service.GetReconnectAddress(1, 1));
        return;

        async Task SaveOrObserveTransfer()
        {
            try
            {
                Assert.Equal(1, (await service.CheckpointAsync(1)).BattleId);
            }
            catch (InvalidOperationException error)
            {
                Assert.Contains("does not own", error.Message);
            }
        }
    }

    [Fact]
    public async Task UnknownAndMismatchedPeerRepliesKeepReleasedOwnerFencedUntilVerified()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var respond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var peerPhase = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mode = 0;
        var returning = new TaskCompletionSource<TransferTicket>(TaskCreationOptions.RunContinuationsAsynchronously);
        var acknowledgeOldOwner = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inspectedAbort = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var offers = new ConcurrentDictionary<int, TransferOffer>();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var peer = builder.Build();
        peer.MapPost("/internal/transfers/{id:int}/{transferId:guid}/{operation}",
            async (HttpContext context, string operation) =>
            {
                if (operation == "stage")
                {
                    var offer = (await context.Request.ReadFromJsonAsync<TransferOffer>(GameState.Json))!;
                    offers[offer.Ticket.BattleId] = offer;
                    staged.TrySetResult();
                    await respond.Task.WaitAsync(timeout.Token);
                    var phase = Volatile.Read(ref mode) == -1 ? TransferPhase.Aborted : TransferPhase.Staged;
                    return Results.Json(new MigrationResult(offer.Ticket, phase), GameState.Json);
                }
                var ticket = (await context.Request.ReadFromJsonAsync<TransferTicket>(GameState.Json))!;
                if (operation == "abort")
                {
                    inspectedAbort.TrySetResult();
                    return Results.Json(new MigrationResult(ticket, TransferPhase.Staged), GameState.Json);
                }
                if (Volatile.Read(ref mode) == 0)
                    return Results.NotFound();
                if (Volatile.Read(ref mode) == 3 && ticket.BattleId == 2)
                {
                    returning.TrySetResult(ticket);
                    await acknowledgeOldOwner.Task.WaitAsync(timeout.Token);
                }
                if (Volatile.Read(ref mode) == 1)
                {
                    peerPhase.TrySetResult();
                    return Results.Json(new MigrationResult(ticket with { Epoch = 2 }, TransferPhase.Committed), GameState.Json);
                }
                if (Volatile.Read(ref mode) == 4)
                    return Results.Text("null", "application/json");
                return Results.Json(new MigrationResult(ticket, TransferPhase.Committed), GameState.Json);
            });
        await peer.StartAsync(timeout.Token);
        await using var source = await Node.StartAsync(peer.Urls.Single(), "https://agent.example");
        var migration = source.Service;
        await migration.CreateAsync(1, new StartBattleRequest(1, 2, new BattleConfig()), 1, null);
        while (source.Scheduler.Receiver.GetOpenRequest(1, 1) is null)
            await Task.Delay(5, timeout.Token);

        var transfer = new MoveBattleRequest(1, Guid.NewGuid());
        var moving = migration.MoveAsync(1, transfer);
        try
        {
            await staged.Task.WaitAsync(timeout.Token);
            Assert.Equal(TransferPhase.Preparing, (await migration.MoveAsync(1, transfer)).Phase);
            var prematureReturn = new TransferTicket(Guid.NewGuid(), 1, 1, 0, 2);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                migration.IncomingAsync("stage", prematureReturn, State(1)));
            await Assert.ThrowsAsync<InvalidOperationException>(() => migration.MoveAsync(1, transfer with { TransferId = Guid.NewGuid() }));
            await Assert.ThrowsAsync<InvalidOperationException>(() => migration.CheckpointAsync(1));
            Assert.Equal(ReplyReceipt.Accepted, (await migration.ReceiveAsync(1, 1, 0, Guid.NewGuid(), [])).Receipt);
        }
        finally
        {
            respond.TrySetResult();
        }
        Assert.Equal(TransferPhase.Released, (await moving).Phase);
        Assert.Equal(ReplyReceipt.RetryLater, (await migration.ReceiveAsync(1, 2, 0, Guid.NewGuid(), [])).Receipt);
        Assert.Null(migration.GetReconnectAddress(1, 1));

        Volatile.Write(ref mode, 1);
        Assert.Equal(TransferPhase.Released, (await migration.MoveAsync(1, transfer)).Phase);
        await peerPhase.Task.WaitAsync(timeout.Token);
        Assert.Null(migration.GetReconnectAddress(1, 1));
        Volatile.Write(ref mode, 4);
        Assert.Equal(TransferPhase.Released, (await migration.MoveAsync(1, transfer)).Phase);
        Volatile.Write(ref mode, 2);
        Assert.Equal(TransferPhase.Committed, (await migration.MoveAsync(1, transfer)).Phase);
        Assert.Equal(new Uri("wss://agent.example/ws/battles/1"), migration.GetReconnectAddress(1, 2));
        Assert.Null(migration.GetReconnectAddress(1, 3));
        Assert.False(source.Scheduler.Receiver.IsParticipant(1, 1));
        // A newer handoff can arrive while the status response for the old epoch is still in flight.
        Volatile.Write(ref mode, 3);
        await migration.CreateAsync(2, new(1, 2, new BattleConfig()), 1, null);
        var outgoing = new MoveBattleRequest(1, Guid.NewGuid());
        var sending = migration.MoveAsync(2, outgoing);
        try
        {
            var released = await returning.Task.WaitAsync(timeout.Token);
            Assert.Equal(TransferPhase.Released, migration.GetStatus(2, outgoing.TransferId)!.Phase);
            var returned = new TransferTicket(Guid.NewGuid(), 2, 1, 0, released.Epoch + 1);
            var originalState = offers[2].Snapshot;
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                migration.IncomingAsync("stage", returned with { TransferId = Guid.NewGuid(), Epoch = released.Epoch }, originalState));
            Assert.Equal(TransferPhase.Staged, (await migration.IncomingAsync("stage", returned, originalState))!.Phase);
            Assert.Equal(TransferPhase.Committed, (await migration.IncomingAsync("commit", returned, originalState))!.Phase);
        }
        finally
        {
            acknowledgeOldOwner.TrySetResult();
        }
        Assert.Equal(TransferPhase.Committed, (await sending).Phase);
        Assert.True(source.Scheduler.Receiver.IsParticipant(2, 1));

        Volatile.Write(ref mode, -1);
        await migration.CreateAsync(3, new(1, 2, new BattleConfig()), 1, null);
        var rejected = await migration.MoveAsync(3, new MoveBattleRequest(1, Guid.NewGuid()));
        Assert.Equal(TransferPhase.Aborted, rejected.Phase);
        await inspectedAbort.Task.WaitAsync(timeout.Token);
        Assert.True(source.Scheduler.Receiver.IsParticipant(3, 1));
        await peer.StopAsync(timeout.Token);
    }

    [Fact]
    public async Task DamagedOrUnavailableJournalsKeepTheirIdsReservedWhileOtherBattlesLoad()
    {
        var path = Path.Combine(Path.GetTempPath(), $"spacebattle-component-{Guid.NewGuid():N}");
        var state = State(2);
        var ticket = new TransferTicket(Guid.NewGuid(), 2, 0, 1, 1);
        using (var store = new BattleStore(path, 0))
        {
            await store.WriteAsync(BattleJournal.Empty(1) with { Ownership = LocalOwnership.Owned, Snapshot = State(1) });
            await store.WriteAsync(BattleJournal.Empty(2).Change(ticket, TransferPhase.Preparing) with
            {
                Ownership = LocalOwnership.Preparing, CurrentTransfer = ticket.TransferId, Snapshot = state
            });
        }
        var damaged = Path.Combine(path, "1.json");
        await File.WriteAllTextAsync(damaged, "damaged");
        await using var node = await Node.StartAsync(directory: path);
        Assert.True(node.Service.IsRegistered(1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => node.Service.CheckpointAsync(1));
        Assert.False(node.Scheduler.Receiver.IsParticipant(1, 1));
        Assert.Equal("damaged", await File.ReadAllTextAsync(damaged));
        Assert.Null(node.Service.GetStatus(1, Guid.NewGuid()));
        Assert.Equal(ReplyReceipt.RetryLater, (await node.Service.ReceiveAsync(1, 1, 0, Guid.NewGuid(), [])).Receipt);
        await Assert.ThrowsAsync<InvalidOperationException>(() => node.Service.CreateAsync(1, new(1, 2, new()), 2, null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => node.Service.IncomingAsync("stage",
            new TransferTicket(Guid.NewGuid(), 1, 1, 0, 2), State(1)));

        Assert.Equal(TransferPhase.Aborted, node.Service.GetStatus(2, ticket.TransferId)!.Phase);
        Assert.True(node.Scheduler.Receiver.IsParticipant(2, 1));
        Assert.Equal(2, (await node.Service.CheckpointAsync(2)).BattleId);
        Assert.Null(node.Service.GetReconnectAddress(1, 1));
    }

    [Fact]
    public async Task FailedCheckpointKeepsThePreviousStateAndDoesNotReleaseTheOwner()
    {
        var path = Path.Combine(Path.GetTempPath(), $"spacebattle-component-{Guid.NewGuid():N}");
        await using var node = await Node.StartAsync(directory: path);
        var service = node.Service;
        await service.CreateAsync(1, new(1, 2, new BattleConfig()), 2, null);
        await WaitAtTenAsync(service);
        var snapshotPath = Path.Combine(path, "1.json");
        var backup = snapshotPath + ".backup";
        var before = await File.ReadAllBytesAsync(snapshotPath);
        var move = new MoveBattleRequest(1, Guid.NewGuid());
        File.Move(snapshotPath, backup);
        Directory.CreateDirectory(snapshotPath);
        try
        {
            var error = await Record.ExceptionAsync(() => service.MoveAsync(1, move));
            Assert.True(error is IOException or UnauthorizedAccessException);
            Assert.Null(service.GetStatus(1, move.TransferId));
            Assert.True(node.Scheduler.Receiver.IsParticipant(1, 1));
            Assert.Equal(before, await File.ReadAllBytesAsync(backup));
            // Shutdown can keep recovery at the last durable checkpoint when disk is unavailable.
            await node.StopAsync();
            Assert.False(node.Scheduler.Receiver.IsParticipant(1, 1));
            Assert.Equal(before, await File.ReadAllBytesAsync(backup));
        }
        finally
        {
            Directory.Delete(snapshotPath);
            File.Move(backup, snapshotPath);
        }
    }

    [Fact]
    public async Task ACheckpointRemainsUsableWhenOldProgressFilesCannotBePruned()
    {
        var path = Path.Combine(Path.GetTempPath(), $"spacebattle-component-{Guid.NewGuid():N}");
        await using var node = await Node.StartAsync(directory: path);
        var service = node.Service;
        await service.CreateAsync(1, new(1, 2, new BattleConfig()), 2, null);
        var saved = await WaitAtTenAsync(service);
        var records = Path.Combine(path, "1.progress");
        await File.WriteAllTextAsync(Path.Combine(records, "unreadable-name.json"), "old record");
        var snapshot = await service.CheckpointAsync(1);
        Assert.Equal(saved.Battle.Step, snapshot.Battle.Step);
        Assert.True(File.Exists(Path.Combine(records, "unreadable-name.json")));
        File.Delete(Path.Combine(records, "unreadable-name.json"));
        var uuid = Guid.NewGuid();
        Assert.Equal(ReplyReceipt.Accepted, (await service.ReceiveAsync(1, 1, 0, uuid, [])).Receipt);
        Assert.Equal(uuid, Assert.Single((await service.CheckpointAsync(1)).Accepted).MessageId);
    }

    [Fact]
    public void FinalHandoffMustPreserveExactlyTheStagedStateAndAppendOnlyItsOwnReplies()
    {
        var battle = new Battle(10, 10);
        var request = new BattleSnapshotRequest(RemoteBattle, 1, 2, battle.GetSnapshot());
        for (var index = 0; index < 10; index++)
            battle.AdvanceStep();
        var first = PacketState.From(1, 0, Guid.NewGuid(), []);
        var second = PacketState.From(2, 0, Guid.NewGuid(), []);
        var stage = GameState.Create(RemoteBattle, 1, 2, battle, 2, TimeSpan.FromSeconds(15)) with
        {
            Cycle = new BattleCycleState([0], 0, 0, [1]),
            Accepted = [first],
            Incoming = [first],
            WaitRemaining = TimeSpan.FromSeconds(5),
            OpenRequest = request
        };
        var appended = stage with
        {
            Cycle = stage.Cycle with { RepliedPlayers = [1, 2] },
            Accepted = [first, second],
            Incoming = [first, second],
            WaitRemaining = null
        };
        BattleMigration.ValidateFinal(stage, stage);
        Assert.Throws<InvalidDataException>(() => BattleMigration.ValidateFinal(
            stage with { OpenRequest = null }, appended));
        BattleMigration.ValidateFinal(stage, appended);
        Reject(stage with { BattleId = RemoteBattle + 1 },
            stage with { Player1Id = 3 }, stage with { Player2Id = 3 },
            stage with { Accepted = [] }, stage with { Incoming = [] },
            appended with { Incoming = [first] }, appended with { Incoming = [first, second with { ReplyToStep = 1 }],
                Accepted = [first, second with { ReplyToStep = 1 }] },
            appended with { Cycle = appended.Cycle with { RepliedPlayers = [2, 1] } },
            stage with { WaitRemaining = TimeSpan.FromSeconds(4) },
            stage with { Battle = stage.Battle with { NextObjectId = 2 } });

        void Reject(params GameState[] changed)
        {
            foreach (var final in changed)
                Assert.Throws<InvalidDataException>(() => BattleMigration.ValidateFinal(stage, final));
        }
    }

    [Fact]
    public async Task ManagedDemoReloadsItsJournalWithoutAllocatingTheBattleAgain()
    {
        Assert.Throws<InvalidOperationException>(() => Program.Build(["--BattleServer:Players:2:Login=alice"]));
        Assert.Throws<InvalidOperationException>(() => Program.Build(["--BattleServer:Players:1:Login="]));
        var directory = Path.Combine(Path.GetTempPath(), $"spacebattle-demo-{Guid.NewGuid():N}");
        var args = new[]
        {
            "--BattleServer:NodeId=0", "--BattleServer:Port=0", "--BattleServer:Demo=true",
            $"--BattleServer:DataDirectory={directory}", $"--BattleServer:ManagementToken={ManagementKey}",
            "--BattleServer:AlicePassword=pass", "--BattleServer:BobPassword=pass", "--Logging:LogLevel:Default=Error"
        };
        try
        {
            var decorated = false;
            await using (var initial = Program.Build(args, null, sink =>
            {
                decorated = true;
                return sink;
            }))
            {
                await initial.StartAsync();
                var migration = initial.Services.GetRequiredService<BattleMigration>();
                Assert.True(migration.IsRegistered(1));
                var state = await migration.CheckpointAsync(1);
                Assert.Equal(new[] { 10, 20 }, state.Battle.Ships.Select(ship => ship.Id));
                await initial.StopAsync();
            }
            Assert.True(decorated);
            await using var reloaded = Program.Build(args);
            await reloaded.StartAsync();
            Assert.True(reloaded.Services.GetRequiredService<BattleMigration>().IsRegistered(1));
            Assert.True(reloaded.Services.GetRequiredService<BattleScheduler>().Receiver.IsParticipant(1, 2));
            await reloaded.StopAsync();
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task StagedReservationBlocksAllocationAndCustomCollisionRulesSurviveCheckpoint()
    {
        await using var target = await Node.StartAsync();
        var service = target.Service;
        var incoming = new TransferTicket(Guid.NewGuid(), 3, 1, 0, 2);
        Assert.Equal(TransferPhase.Staged, (await service.IncomingAsync("stage", incoming, State(3)))!.Phase);
        Assert.True(service.IsRegistered(3));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateAsync(3, new(1, 2, new()), 2, null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.MoveAsync(3, new MoveBattleRequest(1, incoming.TransferId)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.IncomingAsync("stage",
            incoming with { TransferId = Guid.NewGuid() }, State(3)));
        Assert.Equal(TransferPhase.Aborted, (await service.IncomingAsync("abort", incoming, null))!.Phase);
        Assert.False(service.IsRegistered(3));

        var config = new BattleConfig
        {
            RuleConfigs = new Dictionary<string, string> { ["Collisions.Ship"] = """["Collisions.Ship.Component"]""" },
            InitialShips = [new(10, 1, new(3, 3), 0, 0), new(20, 2, new(3, 3), 0, 0)]
        };
        await service.CreateAsync(3, new(1, 2, config), 2, null);
        var saved = await service.CheckpointAsync(3);
        Assert.Equal("Collisions.Ship.Component", Assert.Single(saved.Battle.CollisionStrategyKeys));
        Assert.All(saved.Battle.Ships, ship => Assert.True(ship.IsActive));
        Assert.Equal(BattleStatus.InProgress, saved.Battle.Status);
        Assert.Throws<InvalidDataException>(() => saved.Validate());
        saved.Validate(Node.CollisionStrategies);
    }

    [Fact]
    public async Task ManagedEndpointsSupportPinnedTlsAndSeparateManagementCredentials()
    {
        var path = Path.Combine(Path.GetTempPath(), $"spacebattle-component-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        var certPath = Path.Combine(path, "listener.pfx");
        const string password = "integration-only-password";
        await File.WriteAllBytesAsync(certPath, cert.Export(X509ContentType.Pfx, password));
        try
        {
            await using var app = Program.Build([
                "--BattleServer:NodeId=0", "--BattleServer:Port=0", "--BattleServer:Demo=true",
                $"--BattleServer:DataDirectory={path}", $"--BattleServer:ManagementToken={ManagementKey}",
                $"--BattleServer:CertificatePath={certPath}", $"--BattleServer:CertificatePassword={password}",
                "--BattleServer:AlicePassword=pass", "--BattleServer:BobPassword=pass", "--Logging:LogLevel:Default=Error"
            ]);
            await app.StartAsync();
            using var handler = new HttpClientHandler
            {
                UseProxy = false,
                ServerCertificateCustomValidationCallback = (_, peer, _, _) => peer?.Thumbprint == cert.Thumbprint
            };
            using var client = new HttpClient(handler) { BaseAddress = new Uri(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(5) };
            Assert.Equal("https", client.BaseAddress.Scheme);
            using var denied = await client.PostAsync("/control/battles/1/save", null);
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ManagementKey);
            using var result = await client.PostAsync("/control/battles/1/save", null);
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            Assert.Equal(1, (await result.Content.ReadFromJsonAsync<GameState>(GameState.Json))!.BattleId);
            await app.StopAsync();
        }
        finally
        {
            Directory.Delete(path, recursive: true);
        }
    }

    [Fact]
    public void ConfigurationAndCredentialsRequireConsistentOriginsAndPrincipals()
    {
        var settings = new ConfigurationManager();
        Assert.Throws<InvalidOperationException>(() => new MigrationOptions(settings));
        settings["DataDirectory"] = "unused";
        Assert.Throws<ArgumentOutOfRangeException>(() => new MigrationOptions(settings));
        settings["NodeId"] = "2048";
        Assert.Throws<ArgumentOutOfRangeException>(() => new MigrationOptions(settings));
        settings["NodeId"] = "0";
        settings["ManagementToken"] = "short";
        Assert.Throws<InvalidOperationException>(() => new MigrationOptions(settings));
        settings["ManagementToken"] = ManagementKey;
        settings["PeerTimeoutMs"] = "0";
        Assert.Throws<ArgumentOutOfRangeException>(() => new MigrationOptions(settings));
        settings["PeerTimeoutMs"] = "100";
        foreach (var id in new[] { "local", "-1", "2048", "0" })
        {
            var invalid = new ConfigurationBuilder().AddInMemoryCollection(settings.AsEnumerable())
                .AddInMemoryCollection(new Dictionary<string, string?> { [$"Peers:{id}:Address"] = "http://localhost" }).Build();
            Assert.Throws<InvalidOperationException>(() => new MigrationOptions(invalid));
        }
        foreach (var address in new[] { null, "relative", "ftp://localhost", "http://localhost/path",
            "http://user@localhost", "http://localhost/#fragment", "http://localhost/?query" })
        {
            settings["Peers:1:Address"] = address;
            Assert.Throws<InvalidOperationException>(() => new MigrationOptions(settings));
        }
        settings["Peers:1:Address"] = "http://localhost:5000";
        settings["Peers:1:Token"] = PeerKey;
        Assert.Equal(new Uri("http://localhost:5000"), new MigrationOptions(settings).Peers[1].AgentAddress);
        settings["Peers:1:AgentAddress"] = "https://public.example";
        Assert.Equal(new Uri("https://public.example"), new MigrationOptions(settings).Peers[1].AgentAddress);

        var context = new DefaultHttpContext();
        foreach (var value in new[] { "", "Basic dGVzdA==", "Bearer", $"Bearer {ManagementKey}" })
        {
            context.Request.Headers.Authorization = value;
            Assert.False(MigrationOptions.Authorizes(context, PeerKey));
        }
        context.Request.Headers.Authorization = $"bearer {PeerKey}";
        Assert.True(MigrationOptions.Authorizes(context, PeerKey));
    }

    private static async Task<GameState> WaitAtTenAsync(BattleMigration service)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var state = await service.CheckpointAsync(1);
            if (state.Battle.Step >= 10)
                return state;
            await Task.Delay(5, timeout.Token);
        }
    }

    private static GameState State(int id) => GameState.Create(id, 1, 2, new Battle(10, 10), 2) with
    {
        Player1Login = "alice",
        Player2Login = "bob"
    };

    private sealed class Node(string path, WebApplication app) : IAsyncDisposable
    {
        internal static IReadOnlyDictionary<string, Func<IReadOnlyList<Ship>, ICommand>> CollisionStrategies { get; } =
            new Dictionary<string, Func<IReadOnlyList<Ship>, ICommand>>
            {
                ["Collisions.Ship.Component"] = _ => new ActionCommand(() => { })
            };

        internal BattleMigration Service => app.Services.GetRequiredService<BattleMigration>();
        internal BattleScheduler Scheduler => app.Services.GetRequiredService<BattleScheduler>();
        internal HttpClient Client { get; } = new(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri(app.Urls.Single()),
            Timeout = TimeSpan.FromSeconds(10)
        };

        internal static async Task<Node> StartAsync(string peer = "http://127.0.0.1:1",
            string? agentAddress = null, string? directory = null)
        {
            var path = directory ?? Path.Combine(Path.GetTempPath(), $"spacebattle-component-{Guid.NewGuid():N}");
            var app = Program.Build([
                "--BattleServer:NodeId=0", "--BattleServer:Port=0", "--BattleServer:CertificatePath=",
                $"--BattleServer:DataDirectory={path}", $"--BattleServer:ManagementToken={ManagementKey}", "--BattleServer:Players:1:Login=alice",
                "--BattleServer:Players:1:Password=pass", "--BattleServer:Players:2:Login=bob", "--BattleServer:Players:2:Password=pass",
                $"--BattleServer:Peers:1:Address={peer}", $"--BattleServer:Peers:1:AgentAddress={agentAddress ?? peer}",
                $"--BattleServer:Peers:1:Token={PeerKey}",
                "--BattleServer:PeerTimeoutMs=2000", "--BattleServer:ReplyTimeoutMs=3000", "--Logging:LogLevel:Default=Error"
            ], CollisionStrategies);
            app.Use(async (context, next) =>
            {
                if (context.Request.Headers["X-Test-Buffered"] == "1")
                {
                    context.Request.EnableBuffering();
                    await context.Request.Body.CopyToAsync(Stream.Null, context.RequestAborted);
                    context.Request.Body.Position = 0;
                }
                await next(context);
            });
            await app.StartAsync();
            return new Node(path, app);
        }

        internal Task StopAsync() => app.StopAsync();

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await StopAsync();
            await app.DisposeAsync();
            Directory.Delete(path, recursive: true);
        }
    }
}
