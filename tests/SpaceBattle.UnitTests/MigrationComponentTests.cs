using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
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
    public async Task DoubleMoveSurvivesTransferBetweenTwoKestrelHostsAndReceiptReplay()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        await using var target = await Node.StartAsync(nodeId: 1, scopeParent: OcpOrderTests.Extensions());
        await using var source = await Node.StartAsync(target.Client.BaseAddress!.AbsoluteUri, scopeParent: OcpOrderTests.Extensions());
        var settings = OcpOrderTests.Settings with { Width = 12 };
        using var created = await Post(source, "", new { player1Id = 1, player2Id = 2, config = settings });
        var id = Guid.NewGuid();
        var order = new AgentOrder(10, "DoubleMove");
        using var alice = await Connect(source, "alice");
        using var bob = await Connect(source, "bob");
        Assert.Equal(0, await alice.SnapshotAsync());
        Assert.Equal(0, await bob.SnapshotAsync());
        Assert.Equal("accepted", await alice.ReplyAsync(0, id, order));
        using var moved = await Post(source, "/transfer", new { target = 1, transferId = Guid.NewGuid() });
        var result = await moved.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.Equal("Committed", result.GetProperty("phase").GetString());
        var redirect = (await alice.NextAsync("battleMoved")).GetProperty("reconnect").GetString();
        Assert.Equal(target.Client.BaseAddress!.Port, new Uri(redirect!).Port);
        Assert.Equal(redirect, (await bob.NextAsync("battleMoved")).GetProperty("reconnect").GetString());
        using var reconnected = await Connect(source, "alice");
        Assert.Equal(redirect, (await reconnected.NextAsync("battleMoved")).GetProperty("reconnect").GetString());
        using var first = await Connect(target, "alice");
        using var second = await Connect(target, "bob");
        Assert.Equal(0, await first.SnapshotAsync());
        Assert.Equal(0, await second.SnapshotAsync());
        Assert.Equal("accepted", await first.ReplyAsync(0, id, order));
        Assert.Equal("accepted", await first.ReplyAsync(0, id, new AgentOrder(10, "doubleMOVE")));
        Assert.Equal("messageIdConflict", await first.ReplyAsync(0, id, new AgentOrder(10, BattleOrderKind.Move)));
        Assert.Equal("accepted", await second.ReplyAsync(0, Guid.NewGuid()));
        var step = await first.SnapshotAsync();
        Assert.Equal(step, await second.SnapshotAsync());
        Assert.Equal("accepted", await first.ReplyAsync(step, Guid.NewGuid(), order));
        Assert.Equal("accepted", await second.ReplyAsync(step, Guid.NewGuid()));
        var snapshot = (await first.NextAsync("battleSnapshot")).GetProperty("snapshot").Deserialize<BattleSnapshot>(GameState.Json)!;
        Assert.Equal(new Vector2D(6, 1), snapshot.Ships[0].Position);
        Assert.Equal(3, snapshot.Ships[0].Fuel);

        async Task<HttpResponseMessage> Post(Node node, string path, object payload)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/control/battles/1{path}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ManagementKey);
            request.Content = JsonContent.Create(payload, options: GameState.Json);
            return (await node.Client.SendAsync(request, token)).EnsureSuccessStatusCode();
        }

        async Task<MigrationCluster.Agent> Connect(Node node, string login)
        {
            using var response = await node.Client.PostAsJsonAsync("/sessions", new { login, password = "pass" }, token);
            var session = await response.Content.ReadFromJsonAsync<AuthSession>(token);
            var socket = new ClientWebSocket();
            socket.Options.Proxy = null;
            socket.Options.SetRequestHeader("Authorization", $"Bearer {session!.Token}");
            await socket.ConnectAsync(new UriBuilder(node.Client.BaseAddress!) { Scheme = "ws", Path = "/ws/battles/1" }.Uri, token);
            return new MigrationCluster.Agent(1, socket, token);
        }
    }

    [Fact]
    public async Task RestartCompletesReleasedTransferAndQueuedMacroUsesRestoredProperties()
    {
        var battle = GameItemSerializationTests.PreparedBattle();
        battle.Submit(new BattleOrder(1, 10, "Stamp"));
        var recovered = await RestartQueuedTransfer(battle, () => GameItemSerializationTests.Extensions());
        AssertStamp(recovered, 101);
        Assert.Empty(recovered.Battle.CommandQueue!.Queue);
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData(null, false)]
    [InlineData("2", false)]
    public async Task OnlyCompatibleCodecCanTakeOwnershipAndOwnerKeepsOpenGeneration(string? version, bool moved)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var path = await SaveStampedBattle();
        await using var target = await Node.StartAsync(nodeId: 1, scopeParent: GameItemSerializationTests.Extensions(version));
        await using var source = await Node.StartAsync(target.Client.BaseAddress!.AbsoluteUri, directory: path,
            scopeParent: GameItemSerializationTests.Extensions());
        var initial = await WaitAtTenAsync(source.Service);
        AssertStamp(initial, 100);
        var stamp = new BattleOrder(1, 10, "Stamp");
        var message = Guid.NewGuid();
        Assert.Equal(ReplyReceipt.Accepted, (await source.Service.ReceiveAsync(1, 1, 0, message, [stamp])).Receipt);
        var transfer = new MoveBattleRequest(1, Guid.NewGuid());
        var phase = moved ? TransferPhase.Committed : TransferPhase.Aborted;
        Assert.Equal(phase, (await source.Service.MoveAsync(1, transfer)).Phase);
        Assert.Equal(phase, (await source.Service.MoveAsync(1, transfer)).Phase);
        Assert.Equal(moved, target.Scheduler.Receiver.IsParticipant(1, 1));
        Assert.Equal(!moved, source.Scheduler.Receiver.IsParticipant(1, 1));
        var owner = moved ? target : source;
        var saved = await owner.Service.CheckpointAsync(1);
        Assert.Equal(0, saved.OpenRequest!.Snapshot.Step);
        Assert.Equal(0, saved.Cycle.RemainingTicks);
        Assert.Equal(message, Assert.Single(saved.Accepted).MessageId);
        Assert.Equal(ReplyReceipt.Accepted, (await owner.Service.ReceiveAsync(1, 1, 0, message, [stamp])).Receipt);
        Assert.Equal(ReplyReceipt.Accepted, (await owner.Service.ReceiveAsync(1, 2, 0, Guid.NewGuid(), [])).Receipt);
        await WaitForRequestAsync(owner, 10, timeout.Token);
        var next = await owner.Service.CheckpointAsync(1);
        AssertStamp(next, 101);
        Assert.Equal(2, next.Accepted.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestartReplaysPropertyChangesFromDurableProgressWithoutAnotherCheckpoint(bool failEncoding)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var path = await SaveStampedBattle();
        var recovery = Directory.CreateTempSubdirectory().FullName;
        var message = Guid.NewGuid();
        var stamp = new BattleOrder(1, 10, "Stamp");
        var encodingFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parent = GameItemSerializationTests.Extensions(encode: marker =>
        {
            if (failEncoding && marker.Number == 101)
            {
                encodingFailed.TrySetResult();
                throw new InvalidOperationException("Codec unavailable");
            }
            return marker.Number;
        });
        await using (var original = await Node.StartAsync(directory: path, scopeParent: parent))
        {
            await WaitAtTenAsync(original.Service);
            var checkpoint = Path.Combine(path, "1.json");
            var before = File.ReadAllBytes(checkpoint);
            Assert.Equal(ReplyReceipt.Accepted, (await original.Service.ReceiveAsync(1, 1, 0, message, [stamp])).Receipt);
            Assert.Equal(ReplyReceipt.Accepted, (await original.Service.ReceiveAsync(1, 2, 0, Guid.NewGuid(), [])).Receipt);
            if (failEncoding)
            {
                await encodingFailed.Task.WaitAsync(timeout.Token);
                var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                    original.Service.CheckpointAsync(1).WaitAsync(timeout.Token));
                Assert.Contains("Marker", error.Message);
                Assert.Null(original.Scheduler.Receiver.GetOpenRequest(1, 1));
            }
            else
                await WaitForRequestAsync(original, 10, timeout.Token);
            // Copy only durable records, before graceful shutdown can change the journal.
            Assert.Equal(before, File.ReadAllBytes(checkpoint));
            File.Copy(checkpoint, Path.Combine(recovery, "1.json"));
            var progress = Directory.CreateDirectory(Path.Combine(recovery, "1.progress"));
            foreach (var record in Directory.GetFiles(Path.Combine(path, "1.progress"), "*.json"))
                File.Copy(record, Path.Combine(progress.FullName, Path.GetFileName(record)));
        }
        await using var restarted = await Node.StartAsync(directory: recovery, scopeParent: GameItemSerializationTests.Extensions());
        await WaitForRequestAsync(restarted, 10, timeout.Token);
        Assert.Equal(ReplyReceipt.Accepted, (await restarted.Service.ReceiveAsync(1, 1, 0, message, [stamp])).Receipt);
        var saved = await restarted.Service.CheckpointAsync(1);
        AssertStamp(saved, 101);
        Assert.Equal(10, saved.OpenRequest!.Snapshot.Step);
        Assert.Equal(2, saved.Accepted.Length);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SerializationFailureSuspendsOnlyTheOwnerAndRestartReplaysDurablePackets(bool missing)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var attempts = 0;
        var parent = GameItemSerializationTests.Extensions(missing ? null : "1", encode: marker =>
        {
            if (marker.Number == 101)
            {
                Interlocked.Increment(ref attempts);
                throw new InvalidOperationException("private-codec-payload");
            }
            return marker.Number;
        });
        var battle = new Battle(parent, GameItemSerializationTests.Config);
        var item = battle.GetGameItem("Ship:10");
        item.SetValue("Shield", 100);
        item.SetValue("Armor", 50);
        var path = await SaveStampedBattle(battle);
        var recovery = Directory.CreateTempSubdirectory().FullName;
        var moved = Guid.NewGuid();
        var empty = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var stamp = new BattleOrder(1, 10, "Stamp");
        using var logs = new CompactionLog();
        await using var target = await Node.StartAsync(nodeId: 1, scopeParent: GameItemSerializationTests.Extensions());
        await using (var source = await Node.StartAsync(target.Client.BaseAddress!.AbsoluteUri, directory: path,
            scopeParent: parent, logs: logs))
        {
            await WaitAtTenAsync(source.Service);
            var receiver = source.Scheduler.Receiver;
            var order = BattleOrder.Move(1, 10);
            Assert.Equal(ReplyReceipt.Accepted, (await receiver.ReceiveAsync(1, 1, 0, moved, [order])).Receipt);
            Assert.Equal(ReplyReceipt.Accepted, (await receiver.ReceiveAsync(1, 2, 0, empty, [])).Receipt);
            await WaitForRequestAsync(source, 10, token);
            var committed = await WaitAtTenAsync(source.Service, 20);
            Assert.Equal(new Vector2D(2, 1), committed.Battle.Ships[0].Position);
            var file = Path.Combine(path, "1.json");
            var before = File.ReadAllBytes(file);
            var finish = receiver.GetBattleFinished(1, 1)!;
            Assert.Equal(ReplyReceipt.Accepted, (await receiver.ReceiveAsync(1, 1, 10, first, [stamp])).Receipt);
            Assert.Equal(ReplyReceipt.Accepted, (await receiver.ReceiveAsync(1, 2, 10, second, [])).Receipt);
            await logs.Suspended.Task.WaitAsync(token);
            Assert.Null(receiver.GetOpenRequest(1, 1));
            Assert.False(finish.IsCompleted);
            Assert.Equal(ReplyReceipt.Accepted, (await receiver.ReceiveAsync(1, 1, 10, first, [stamp])).Receipt);
            Assert.Equal(ReplyReceipt.MessageIdConflict, (await receiver.ReceiveAsync(1, 1, 10, first, [])).Receipt);
            for (var i = 0; i < 10; i++)
                Assert.Equal(ReplyReceipt.RetryLater, (await receiver.ReceiveAsync(1, 1, 20, Guid.NewGuid(), [])).Receipt);

            var error = await Assert.ThrowsAsync<InvalidDataException>(() => source.Service.CheckpointAsync(1));
            Assert.Contains("Marker", error.Message);
            var move = new MoveBattleRequest(1, Guid.NewGuid());
            await Assert.ThrowsAsync<InvalidDataException>(() => source.Service.MoveAsync(1, move));
            Assert.Null(source.Service.GetStatus(1, move.TransferId));
            Assert.True(receiver.IsParticipant(1, 1));
            Assert.False(target.Scheduler.Receiver.IsParticipant(1, 1));

            // Four workers, assigned by battle ID modulo four.
            foreach (var id in new[] { 5, 2 })
            {
                await source.Service.CreateAsync(id, new(1, 2, GameItemSerializationTests.Config), 2, null);
                await WaitForRequestAsync(source, 0, token, id);
                Assert.Equal(ReplyReceipt.Accepted, (await receiver.ReceiveAsync(id, 1, 0, Guid.NewGuid(), [])).Receipt);
                Assert.Equal(ReplyReceipt.Accepted, (await receiver.ReceiveAsync(id, 2, 0, Guid.NewGuid(), [])).Receipt);
                await WaitForRequestAsync(source, 1, token, id);
            }
            await source.StopAsync().WaitAsync(token);
            Assert.Equal(missing ? 0 : 4, attempts);
            Assert.Equal(before, File.ReadAllBytes(file));
            File.Copy(file, Path.Combine(recovery, "1.json"));
            var progress = Directory.CreateDirectory(Path.Combine(recovery, "1.progress"));
            foreach (var record in Directory.GetFiles(Path.Combine(path, "1.progress"), "*.json"))
                File.Copy(record, Path.Combine(progress.FullName, Path.GetFileName(record)));
        }
        var failure = Assert.Single(logs.Messages, message => message.Contains("suspended"));
        Assert.Contains("Battle 1 step 20", failure);
        Assert.Contains("Marker", failure);
        Assert.Contains(missing ? "cannot be serialized" : "Codec 'marker' version '1'. Encoding failed (InvalidOperationException)", failure);
        Assert.Equal(missing ? 0 : 1, logs.Messages.Count(message => message.Contains("Retry pending")));
        Assert.DoesNotContain(logs.Messages, message => message.Contains("private-codec-payload"));

        await using var restarted = await Node.StartAsync(target.Client.BaseAddress!.AbsoluteUri, directory: recovery,
            scopeParent: GameItemSerializationTests.Extensions());
        await WaitForRequestAsync(restarted, 20, token);
        var saved = await restarted.Service.CheckpointAsync(1);
        AssertStamp(saved, 101);
        Assert.Equal(new Vector2D(2, 1), saved.Battle.Ships[0].Position);
        Assert.Equal(new[] { moved, empty, first, second }, saved.Accepted.Select(packet => packet.MessageId));
        Assert.Equal(ReplyReceipt.Accepted, (await restarted.Service.ReceiveAsync(1, 1, 10, first, [stamp])).Receipt);
        Assert.Equal(TransferPhase.Committed, (await restarted.Service.MoveAsync(1, new(1, Guid.NewGuid()))).Phase);
        Assert.False(restarted.Scheduler.Receiver.IsParticipant(1, 1));
        AssertStamp(await target.Service.CheckpointAsync(1), 101);
    }

    [Fact]
    public async Task CompactionCannotReplaceTheCheckpointWithAnUnreadableProperty()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var battle = GameItemSerializationTests.PreparedBattle();
        battle.Submit(new BattleOrder(1, 10, "Stamp"));
        Assert.True(battle.ProcessNextCommand()!.Value.Succeeded);
        var path = await SaveStampedBattle(battle);
        var file = Path.Combine(path, "1.json");
        var before = File.ReadAllBytes(file);
        // Only a full checkpoint includes the old value in the transaction history.
        var parent = GameItemSerializationTests.Extensions(encode: marker => marker.Number == 100
            ? new object() : marker.Number);
        using var logs = new CompactionLog();
        await using var node = await Node.StartAsync(directory: path, scopeParent: parent, logs: logs);
        var step = await ReachCompactionThreshold(1);
        Assert.IsType<InvalidDataException>(await logs.Failure.Task.WaitAsync(timeout.Token));
        Assert.True(logs.Suspended.Task.IsCompletedSuccessfully);
        Assert.Equal(ReplyReceipt.RetryLater, (await node.Service.ReceiveAsync(1, 2, step, Guid.NewGuid(), [])).Receipt);

        // Observe another maintenance cycle without relying on the timer's wall-clock phase.
        await node.Service.CreateAsync(2, new(1, 2, GameItemSerializationTests.Config), 2, null);
        await ReachCompactionThreshold(2);
        while (Directory.GetFiles(Path.Combine(path, "2.progress"), "*.json").Length >= 128)
            await Task.Delay(5, timeout.Token);
        await node.StopAsync().WaitAsync(timeout.Token);
        Assert.Single(logs.Messages, message => message.Contains("Unable to compact progress"));
        Assert.Equal(before, File.ReadAllBytes(file));
        Assert.Equal(128, Directory.GetFiles(Path.Combine(path, "1.progress"), "*.json").Length);

        async Task<int> ReachCompactionThreshold(int id)
        {
            // Opening + 42 pairs of receipts and publications + one receipt = 128 records.
            var minimum = 0;
            for (var index = 0; index < 42; index++)
            {
                var open = await WaitForRequestAsync(node, minimum, timeout.Token, id);
                foreach (var player in new[] { 1, 2 })
                    Assert.Equal(ReplyReceipt.Accepted, (await node.Service.ReceiveAsync(id, player,
                        open.Snapshot.Step, Guid.NewGuid(), [])).Receipt);
                minimum = open.Snapshot.Step + 1;
            }
            var last = await WaitForRequestAsync(node, minimum, timeout.Token, id);
            Assert.Equal(ReplyReceipt.Accepted, (await node.Service.ReceiveAsync(id, 1, last.Snapshot.Step, Guid.NewGuid(), [])).Receipt);
            return last.Snapshot.Step;
        }
    }

    [Fact]
    public async Task UnreadableCodecOutputAfterStageAbortsBeforeOwnershipChanges()
    {
        var failNext = 0;
        using var logs = new CompactionLog();
        await using var target = await Node.StartAsync(nodeId: 1, scopeParent: GameItemSerializationTests.Extensions(),
            intercept: async (context, next) =>
            {
                if (Equals(context.Request.RouteValues["operation"], "stage"))
                    Interlocked.Exchange(ref failNext, 1);
                await next(context);
            });
        var parent = GameItemSerializationTests.Extensions(encode: marker =>
            Interlocked.Exchange(ref failNext, 0) == 1 ? "private-codec-payload" : marker.Number);
        await using var source = await Node.StartAsync(target.Client.BaseAddress!.AbsoluteUri, directory: await SaveStampedBattle(),
            scopeParent: parent, logs: logs);
        await WaitAtTenAsync(source.Service);
        var id = Guid.NewGuid();
        var stamp = new BattleOrder(1, 10, "Stamp");
        Assert.Equal(ReplyReceipt.Accepted, (await source.Service.ReceiveAsync(1, 1, 0, id, [stamp])).Receipt);
        var result = await source.Service.MoveAsync(1, new(1, Guid.NewGuid()));
        Assert.Equal(TransferPhase.Aborted, result.Phase);
        Assert.True(source.Scheduler.Receiver.IsParticipant(1, 1));
        Assert.False(target.Scheduler.Receiver.IsParticipant(1, 1));
        Assert.Contains(logs.Messages, message => message.Contains("Decoding failed (InvalidCastException)"));
        Assert.DoesNotContain(logs.Messages, message => message.Contains("private-codec-payload"));
        Assert.Equal(ReplyReceipt.Accepted, (await source.Service.ReceiveAsync(1, 1, 0, id, [stamp])).Receipt);
        Assert.Equal(ReplyReceipt.Accepted, (await source.Service.ReceiveAsync(1, 2, 0, Guid.NewGuid(), [])).Receipt);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await WaitForRequestAsync(source, 10, timeout.Token);
        AssertStamp(await source.Service.CheckpointAsync(1), 101);
    }

    [Fact]
    public async Task TransientCodecFailureRetriesPublicationWithoutExecutingTheCommandAgain()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var attempts = 0;
        using var logs = new CompactionLog();
        var parent = GameItemSerializationTests.Extensions(encode: marker =>
        {
            if (marker.Number == 101 && Interlocked.Increment(ref attempts) <= 2)
                throw new InvalidOperationException("private-codec-payload");
            return marker.Number;
        });
        await using var node = await Node.StartAsync(directory: await SaveStampedBattle(), scopeParent: parent, logs: logs);
        await WaitAtTenAsync(node.Service);
        Assert.Equal(ReplyReceipt.Accepted, (await node.Service.ReceiveAsync(1, 1, 0, Guid.NewGuid(), [new(1, 10, "Stamp")])).Receipt);
        Assert.Equal(ReplyReceipt.Accepted, (await node.Service.ReceiveAsync(1, 2, 0, Guid.NewGuid(), [])).Receipt);
        await WaitForRequestAsync(node, 10, timeout.Token);
        AssertStamp(await node.Service.CheckpointAsync(1), 101);
        Assert.Single(logs.Messages, message => message.Contains("Retry pending"));
        Assert.DoesNotContain(logs.Messages, message => message.Contains("private-codec-payload") || message.Contains("suspended"));
    }

    [Fact]
    public async Task FailedAdmissionDoesNotRememberAnUnsavedUuidAndDiskErrorsAreLoggedOnce()
    {
        var path = await SaveStampedBattle();
        var unavailable = true;
        var parent = GameItemSerializationTests.Extensions(encode: marker => unavailable
            ? throw new IOException("codec offline") : marker.Number);
        using var logs = new CompactionLog();
        await using var node = await Node.StartAsync(directory: path, scopeParent: parent, logs: logs);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await WaitForRequestAsync(node, 0, timeout.Token);
        while (node.Scheduler.GetWorkerLoads().Sum(load => load.WaitingBattles) == 0)
            await Task.Delay(5, timeout.Token);
        var id = Guid.NewGuid();
        Assert.Equal(ReplyReceipt.RetryLater, (await node.Service.ReceiveAsync(1, 1, 0, id, [])).Receipt);
        unavailable = false;
        var progress = Path.Combine(path, "1.progress");
        Directory.Move(progress, progress + ".backup");
        File.WriteAllText(progress, "unwritable directory");
        try
        {
            for (var i = 0; i < 3; i++)
                Assert.Equal(ReplyReceipt.RetryLater, (await node.Service.ReceiveAsync(1, 1, 0, id, [])).Receipt);
            Assert.Single(logs.Messages, message => message.Contains("Unable to persist progress"));
        }
        finally
        {
            File.Delete(progress);
            Directory.Move(progress + ".backup", progress);
        }
        Assert.Equal(ReplyReceipt.Accepted, (await node.Service.ReceiveAsync(1, 1, 0, id, [new(1, 10, "Stamp")])).Receipt);
        Assert.Equal(id, Assert.Single((await node.Service.CheckpointAsync(1)).Accepted).MessageId);
    }

    private static async Task<string> SaveStampedBattle(Battle? battle = null)
    {
        var path = Directory.CreateTempSubdirectory().FullName;
        var state = GameState.Create(1, 1, 2, battle ?? GameItemSerializationTests.PreparedBattle(), 2) with
        {
            Player1Login = "alice", Player2Login = "bob"
        };
        using var store = new BattleStore(path, 0);
        await store.WriteAsync(BattleJournal.Empty(1) with { Ownership = LocalOwnership.Owned, Snapshot = state });
        return path;
    }

    private static void AssertStamp(GameState state, int expected)
    {
        var battle = state.RestoreBattle(GameItemSerializationTests.Extensions());
        var item = battle.GetGameItem("Ship:10");
        Assert.Equal(expected, item.GetValue("Shield"));
        Assert.Equal(50, item.GetValue("Armor"));
        var marker = new GameItemSerializationTests.Marker(expected);
        Assert.Equal(marker, item.GetValue("Marker"));
        Assert.Equal(marker, battle.Transactions.ChangeLog.Entries.Last(e => e.PropertyKey == "Marker").NewValue);
        Assert.DoesNotContain("LocalService", JsonSerializer.Serialize(state, GameState.Json));
    }

    [Fact]
    public async Task RestartFinishesAnInterruptedTransferWithAQueuedExtendedOrder()
    {
        var battle = new Battle(OcpOrderTests.Extensions(), OcpOrderTests.Settings);
        battle.Submit(new BattleOrder(1, 10, "DoubleMove"));
        var recovered = await RestartQueuedTransfer(battle, OcpOrderTests.Extensions);
        Assert.Equal(new Vector2D(4, 1), recovered.Battle.Ships[0].Position);
        Assert.Empty(recovered.Battle.CommandQueue!.Queue);
    }

    [Fact]
    public async Task RepeatedParametersRetainTheirPositionsAcrossServerTransfer()
    {
        var recovered = await RestartQueuedTransfer(ParameterCodecTests.QueuedBattle(), ParameterCodecTests.Extensions);
        Assert.Equal(123456, recovered.Battle.Ships[0].Fuel);
        Assert.Empty(recovered.Battle.CommandQueue!.Queue);
    }

    private static async Task<GameState> RestartQueuedTransfer(Battle battle, Func<BattleScopeParent> extensions)
    {
        var left = Directory.CreateTempSubdirectory().FullName;
        var right = Directory.CreateTempSubdirectory().FullName;
        var ticket = new TransferTicket(Guid.NewGuid(), 1, 0, 1, 1);
        var state = GameState.Create(1, 1, 2, battle, 2) with { Player1Login = "alice", Player2Login = "bob" };
        using (var store = new BattleStore(right, 1))
            await store.WriteAsync(BattleJournal.Empty(1).Change(ticket, TransferPhase.Staged) with
            {
                Staged = new TransferOffer(ticket, state)
            });
        using (var store = new BattleStore(left, 0))
            await store.WriteAsync(BattleJournal.Empty(1).Change(ticket, TransferPhase.Released) with
            {
                Ownership = LocalOwnership.Released, Epoch = 1, CurrentTransfer = ticket.TransferId, Snapshot = state
            });
        await using var target = await Node.StartAsync(nodeId: 1, directory: right, scopeParent: extensions());
        Assert.False(target.Scheduler.Receiver.IsParticipant(1, 1));
        await using var source = await Node.StartAsync(target.Client.BaseAddress!.AbsoluteUri, directory: left,
            scopeParent: extensions());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (source.Service.GetStatus(1, ticket.TransferId)?.Phase != TransferPhase.Committed)
            await Task.Delay(10, timeout.Token);
        Assert.False(source.Scheduler.Receiver.IsParticipant(1, 1));
        return await WaitAtTenAsync(target.Service);
    }

    [Fact]
    public async Task UnwritableProgressAndRollbackJournalsKeepTheOrderRetryableAndTheOwnerUnique()
    {
        var path = Directory.CreateTempSubdirectory().FullName;
        var checkpoint = Path.Combine(path, "1.json");
        var progress = Path.Combine(path, "1.progress");
        using var logs = new CompactionLog();
        await using var target = await Node.StartAsync(nodeId: 1, scopeParent: OcpOrderTests.Extensions(), intercept: async (context, next) =>
        {
            if (Equals(context.Request.RouteValues["operation"], "stage"))
            {
                File.Move(checkpoint, checkpoint + ".backup");
                Directory.CreateDirectory(checkpoint);
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }
            await next(context);
        });
        await using var source = await Node.StartAsync(target.Client.BaseAddress!.AbsoluteUri, directory: path,
            logs: logs, scopeParent: OcpOrderTests.Extensions());
        await source.Service.CreateAsync(1, new(1, 2, OcpOrderTests.Settings), 2, null);
        await WaitAtTenAsync(source.Service);
        var order = new BattleOrder(1, 10, "DoubleMove");
        var message = Guid.NewGuid();
        Directory.Move(progress, progress + ".backup");
        await File.WriteAllTextAsync(progress, "unwritable directory");
        try
        {
            Assert.Equal(ReplyReceipt.RetryLater, (await source.Service.ReceiveAsync(1, 1, 0, message, [order])).Receipt);
        }
        finally
        {
            File.Delete(progress);
            Directory.Move(progress + ".backup", progress);
        }
        Assert.Empty((await source.Service.CheckpointAsync(1)).Accepted);
        Assert.Equal(ReplyReceipt.Accepted, (await source.Service.ReceiveAsync(1, 1, 0, message, [order])).Receipt);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var transferId = Guid.NewGuid();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/control/battles/1/transfer");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ManagementKey);
        request.Content = JsonContent.Create(new { target = 1, transferId });
        try
        {
            using var response = await source.Client.SendAsync(request, timeout.Token);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            await logs.RollbackFailed.Task.WaitAsync(timeout.Token);
            Assert.Equal(TransferPhase.Preparing, source.Service.GetStatus(1, transferId)!.Phase);
            Assert.False(target.Scheduler.Receiver.IsParticipant(1, 1));
        }
        finally
        {
            Directory.Delete(checkpoint);
            File.Move(checkpoint + ".backup", checkpoint);
        }
        while (source.Service.GetStatus(1, transferId)?.Phase != TransferPhase.Aborted)
            await Task.Delay(10, timeout.Token);
        Assert.Equal(ReplyReceipt.Accepted, (await source.Service.ReceiveAsync(1, 1, 0, message, [order])).Receipt);
        var saved = await source.Service.CheckpointAsync(1);
        Assert.Equal(message, Assert.Single(saved.Accepted).MessageId);
        Assert.Equal("Orders.DoubleMove", Assert.Single(saved.Accepted[0].Orders).Key);
    }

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
                request.Headers.Add("X-Test-Body-Feature", "buffered");
            if (operation == "status" && phase == TransferPhase.Staged)
                request.Headers.Add("X-Test-Body-Feature", "absent");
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
        await Assert.ThrowsAsync<InvalidDataException>(() => service.CreateAsync(1, request with { Player2Id = 99 }, 2, null));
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
    public async Task AdmissionRetriesWhileCheckpointWaitsForTheRunningQuantum()
    {
        using var releaseQuantum = new ManualResetEventSlim();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var quantumStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string strategy = "Collisions.Ship.BlockQuantum";
        var strategies = new Dictionary<string, Func<IReadOnlyList<Ship>, ICommand>>
        {
            [strategy] = _ => new ActionCommand(() =>
            {
                quantumStarted.TrySetResult();
                releaseQuantum.Wait(timeout.Token);
            })
        };
        await using var node = await Node.StartAsync(strategies: strategies);
        var service = node.Service;
        var config = new BattleConfig
        {
            ShipCollisionRuleKey = strategy,
            InitialShips = [new(10, 1, new(3, 3), 0, 0), new(20, 2, new(3, 3), 0, 0)]
        };
        await service.CreateAsync(1, new(1, 2, config), 2, null);
        var messageId = Guid.NewGuid();
        Task<GameState> checkpoint;
        try
        {
            await quantumStarted.Task.WaitAsync(timeout.Token);
            checkpoint = service.CheckpointAsync(1);
            Assert.False(checkpoint.IsCompleted);
            Assert.Equal((ReplyReceipt.RetryLater, (int?)null),
                await service.ReceiveAsync(1, 1, 0, messageId, []).WaitAsync(timeout.Token));
        }
        finally
        {
            releaseQuantum.Set();
        }

        Assert.Empty((await checkpoint.WaitAsync(timeout.Token)).Accepted);
        await WaitForRequestAsync(node, 0, timeout.Token);
        Assert.Equal(ReplyReceipt.Accepted, (await service.ReceiveAsync(1, 1, 0, messageId, [])).Receipt);
        Assert.Equal(messageId, Assert.Single((await service.CheckpointAsync(1)).Accepted).MessageId);
    }

    [Fact]
    public async Task BackgroundCompactionRetriesAfterAWriteFailureAndPreservesAcceptedPackets()
    {
        var path = Path.Combine(Path.GetTempPath(), $"spacebattle-component-{Guid.NewGuid():N}");
        using var logs = new CompactionLog();
        await using var node = await Node.StartAsync(directory: path, logs: logs);
        var service = node.Service;
        await service.CreateAsync(1, new(1, 2, new BattleConfig()), 2, null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await WaitForRequestAsync(node, 0, timeout.Token);
        var checkpointPath = Path.Combine(path, "1.json");
        var progressPath = Path.Combine(path, "1.progress");
        var backup = checkpointPath + ".backup";
        var checkpointBefore = await File.ReadAllBytesAsync(checkpointPath);
        File.Move(checkpointPath, backup);
        Directory.CreateDirectory(checkpointPath);
        var accepted = new List<Guid>();
        try
        {
            var step = 0;
            while (Directory.GetFiles(progressPath, "*.json").Length < 128)
            {
                var open = await WaitForRequestAsync(node, step, timeout.Token);
                foreach (var player in new[] { 1, 2 })
                {
                    var messageId = Guid.NewGuid();
                    Assert.Equal(ReplyReceipt.Accepted,
                        (await service.ReceiveAsync(1, player, open.Snapshot.Step, messageId, [])).Receipt);
                    accepted.Add(messageId);
                }
                step = open.Snapshot.Step + 1;
            }
            Assert.True(await logs.Failure.Task.WaitAsync(timeout.Token) is IOException or UnauthorizedAccessException);
            Assert.Equal(checkpointBefore, await File.ReadAllBytesAsync(backup));
            Assert.True(node.Scheduler.Receiver.IsParticipant(1, 1));
            Assert.True(Directory.GetFiles(progressPath, "*.json").Length >= 128);
        }
        finally
        {
            Directory.Delete(checkpointPath);
            File.Move(backup, checkpointPath);
        }

        while (Directory.GetFiles(progressPath, "*.json").Length >= 128)
            await Task.Delay(10, timeout.Token);
        var saved = await service.CheckpointAsync(1);
        Assert.Equal(accepted, saved.Accepted.Select(packet => packet.MessageId));
        Assert.Equal(ReplyReceipt.Accepted, (await service.ReceiveAsync(1, 1, 0, accepted[0], [])).Receipt);
    }

    [Fact]
    public async Task SourceRetriesLostAbortUntilTheTargetReleasesItsReservation()
    {
        var abortRetried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var allowDelivery = 0;
        await using var target = await Node.StartAsync(nodeId: 1, intercept: async (context, next) =>
        {
            var operation = context.Request.RouteValues["operation"] as string;
            if (operation == "stage" && Volatile.Read(ref allowDelivery) == 0)
            {
                var original = context.Response.Body;
                await using var buffer = new MemoryStream();
                context.Response.Body = buffer;
                try
                {
                    await next(context);
                }
                finally
                {
                    context.Response.Body = original;
                }
                context.Response.Clear();
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }
            if (operation == "abort" && Volatile.Read(ref allowDelivery) == 0)
            {
                if (Interlocked.Increment(ref attempts) >= 2)
                    abortRetried.TrySetResult();
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }
            await next(context);
        });
        await using var source = await Node.StartAsync(target.Client.BaseAddress!.AbsoluteUri);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await source.Service.CreateAsync(1, new(1, 2, new BattleConfig()), 2, null);
        var open = await WaitForRequestAsync(source, 0, timeout.Token);
        var transfer = new MoveBattleRequest(1, Guid.NewGuid());
        Assert.Equal(TransferPhase.Aborted, (await source.Service.MoveAsync(1, transfer)).Phase);
        await abortRetried.Task.WaitAsync(timeout.Token);
        Assert.Equal(TransferPhase.Staged, target.Service.GetStatus(1, transfer.TransferId)!.Phase);
        Assert.False(target.Scheduler.Receiver.IsParticipant(1, 1));
        var messageId = Guid.NewGuid();
        Assert.Equal(ReplyReceipt.Accepted,
            (await source.Service.ReceiveAsync(1, 1, open.Snapshot.Step, messageId, [])).Receipt);

        Volatile.Write(ref allowDelivery, 1);
        while (target.Service.GetStatus(1, transfer.TransferId)?.Phase != TransferPhase.Aborted)
            await Task.Delay(10, timeout.Token);
        Assert.False(target.Service.IsRegistered(1));
        Assert.Equal(TransferPhase.Committed,
            (await source.Service.MoveAsync(1, transfer with { TransferId = Guid.NewGuid() })).Phase);
        Assert.False(source.Scheduler.Receiver.IsParticipant(1, 1));
        Assert.True(target.Scheduler.Receiver.IsParticipant(1, 1));
        Assert.Equal(messageId, Assert.Single((await target.Service.CheckpointAsync(1)).Accepted).MessageId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnknownAndMismatchedPeerRepliesKeepReleasedOwnerFencedUntilVerified(bool releaseAgain)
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
        Assert.Null(migration.GetReconnectAddress(1, 99));
        Assert.False(source.Scheduler.Receiver.IsParticipant(1, 1));
        // A newer handoff can arrive while the status response for the old epoch is still in flight.
        Volatile.Write(ref mode, 3);
        await migration.CreateAsync(2, new(1, 2, new BattleConfig()), 1, null);
        var outgoing = new MoveBattleRequest(1, Guid.NewGuid());
        var sending = migration.MoveAsync(2, outgoing);
        Task<MigrationResult>? oldRetry = null;
        Task<MigrationResult>? nextHandoff = null;
        var next = new MoveBattleRequest(1, Guid.NewGuid());
        try
        {
            var released = await returning.Task.WaitAsync(timeout.Token);
            Assert.Equal(TransferPhase.Released, migration.GetStatus(2, outgoing.TransferId)!.Phase);
            oldRetry = migration.MoveAsync(2, outgoing);
            var returned = new TransferTicket(Guid.NewGuid(), 2, 1, 0, released.Epoch + 1);
            var originalState = offers[2].Snapshot;
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                migration.IncomingAsync("stage", returned with { TransferId = Guid.NewGuid(), Epoch = released.Epoch }, originalState));
            Assert.Equal(TransferPhase.Staged, (await migration.IncomingAsync("stage", returned, originalState))!.Phase);
            Assert.Equal(TransferPhase.Committed, (await migration.IncomingAsync("commit", returned, originalState))!.Phase);
            Assert.True(source.Scheduler.Receiver.IsParticipant(2, 1));
            if (releaseAgain)
            {
                nextHandoff = migration.MoveAsync(2, next);
                while (migration.GetStatus(2, next.TransferId)?.Phase != TransferPhase.Released ||
                       source.Scheduler.Receiver.IsParticipant(2, 1))
                    await Task.Delay(5, timeout.Token);
            }
        }
        finally
        {
            acknowledgeOldOwner.TrySetResult();
        }
        Assert.Equal(TransferPhase.Committed, (await sending).Phase);
        Assert.Equal(outgoing.TransferId, (await oldRetry).Ticket.TransferId);
        if (nextHandoff is null)
            Assert.True(source.Scheduler.Receiver.IsParticipant(2, 1));
        else
        {
            var result = await nextHandoff;
            Assert.Equal(TransferPhase.Committed, result.Phase);
            Assert.Equal(next.TransferId, result.Ticket.TransferId);
            Assert.Equal(3, result.Ticket.Epoch);
            Assert.False(source.Scheduler.Receiver.IsParticipant(2, 1));
        }

        Volatile.Write(ref mode, -1);
        await migration.CreateAsync(3, new(1, 2, new BattleConfig()), 1, null);
        var rejected = await migration.MoveAsync(3, new MoveBattleRequest(1, Guid.NewGuid()));
        Assert.Equal(TransferPhase.Aborted, rejected.Phase);
        await inspectedAbort.Task.WaitAsync(timeout.Token);
        Assert.True(source.Scheduler.Receiver.IsParticipant(3, 1));
        await peer.StopAsync(timeout.Token);
    }

    [Fact]
    public async Task AStageResponseDuringShutdownRollsBackWithoutReactivatingTheSuspendedBattle()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var stageReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var peer = builder.Build();
        peer.MapPost("/internal/transfers/{id:int}/{transferId:guid}/stage", async (HttpContext context) =>
        {
            var offer = (await context.Request.ReadFromJsonAsync<TransferOffer>(GameState.Json))!;
            stageReceived.TrySetResult();
            await releaseStage.Task.WaitAsync(timeout.Token);
            return Results.Json(new MigrationResult(offer.Ticket, TransferPhase.Staged), GameState.Json);
        });
        await peer.StartAsync(timeout.Token);
        await using var source = await Node.StartAsync(peer.Urls.Single());
        var service = source.Service;
        await service.CreateAsync(1, new(1, 2, new BattleConfig()), 2, null);
        var transfer = new MoveBattleRequest(1, Guid.NewGuid());
        var moving = service.MoveAsync(1, transfer);
        try
        {
            await stageReceived.Task.WaitAsync(timeout.Token);
            Assert.Equal(TransferPhase.Preparing, service.GetStatus(1, transfer.TransferId)!.Phase);
            await source.StopAsync();
        }
        finally
        {
            releaseStage.TrySetResult();
        }
        Assert.Equal(TransferPhase.Aborted, (await moving.WaitAsync(timeout.Token)).Phase);
        Assert.False(source.Scheduler.Receiver.IsParticipant(1, 1));
        Assert.Null(service.GetReconnectAddress(1, 1));
    }

    [Fact]
    public async Task DamagedOrUnavailableJournalsKeepTheirIdsReservedWhileOtherBattlesLoad()
    {
        var path = Path.Combine(Path.GetTempPath(), $"spacebattle-component-{Guid.NewGuid():N}");
        var state = State(2);
        var ticket = new TransferTicket(Guid.NewGuid(), 2, 0, 1, 1);
        var forwarded = new TransferTicket(Guid.NewGuid(), 3, 0, 1, 1);
        using (var store = new BattleStore(path, 0))
        {
            await store.WriteAsync(BattleJournal.Empty(1) with { Ownership = LocalOwnership.Owned, Snapshot = State(1) });
            await store.WriteAsync(BattleJournal.Empty(2).Change(ticket, TransferPhase.Preparing) with
            {
                Ownership = LocalOwnership.Preparing, CurrentTransfer = ticket.TransferId, Snapshot = state
            });
            await store.WriteAsync(BattleJournal.Empty(3).Change(forwarded, TransferPhase.Committed) with
            {
                Ownership = LocalOwnership.Forwarded, CurrentTransfer = forwarded.TransferId, Epoch = forwarded.Epoch,
                Snapshot = State(3) with { Player2Login = "previous-bob" }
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
        Assert.NotNull(node.Service.GetReconnectAddress(3, 1));
        Assert.Null(node.Service.GetReconnectAddress(3, 2));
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
            appended with { WaitRemaining = TimeSpan.Zero },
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
        Assert.Null(service.GetReconnectAddress(RemoteBattle, 1));
        var cancelledBeforeStage = incoming with { TransferId = Guid.NewGuid(), BattleId = RemoteBattle };
        Assert.Equal(TransferPhase.Aborted, (await service.IncomingAsync("abort", cancelledBeforeStage, null))!.Phase);
        Assert.Equal(TransferPhase.Aborted, (await service.IncomingAsync("stage", cancelledBeforeStage, State(RemoteBattle)))!.Phase);
        Assert.False(service.IsRegistered(RemoteBattle));

        var config = new BattleConfig
        {
            RuleConfigs = new Dictionary<string, string> { ["Collisions.Ship"] = """["Collisions.Ship.Component"]""" },
            InitialShips = [new(10, 1, new(3, 3), 0, 0), new(20, 2, new(3, 3), 0, 0)]
        };
        var invalidRule = config with { RuleConfigs = new Dictionary<string, string> { ["Collisions.Ship"] = "null" } };
        await Assert.ThrowsAsync<FormatException>(() => service.CreateAsync(4, new(1, 2, invalidRule), 2, null));
        Assert.False(service.IsRegistered(4));
        Assert.Null(service.GetReconnectAddress(4, 1));
        await service.CreateAsync(3, new(1, 2, config), 2, null);
        var saved = await service.CheckpointAsync(3);
        Assert.Equal("Collisions.Ship.Component", Assert.Single(saved.Battle.CollisionStrategyKeys));
        Assert.All(saved.Battle.Ships, ship => Assert.True(ship.IsActive));
        Assert.Equal(BattleStatus.InProgress, saved.Battle.Status);
        Assert.Throws<InvalidDataException>(() => saved.Validate());
        saved.Validate(Node.CollisionStrategies);
    }

    [Fact]
    public async Task VersionedScopeRejectsAnIncompatibleTargetAndRestoresCustomRulesBeforeHandoff()
    {
        const string collision = "Collisions.Ship.Versioned";
        const string velocity = "IMovingObject.Velocity";
        var sourceParent = new BattleScopeParent();
        var targetParent = new BattleScopeParent();
        var targetCollided = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stageEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayStage = false;
        sourceParent.Update(Collision("north", () => { }), Velocity("north", new(0, 2)));
        var newerCollision = Collision("east", () => throw new InvalidOperationException("Unexpected collision version."));
        var newerVelocity = Velocity("east", new(2, 0));
        targetParent.Update(newerCollision, newerVelocity);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var target = await Node.StartAsync(nodeId: 1, scopeParent: targetParent, intercept: async (context, next) =>
        {
            if (Volatile.Read(ref delayStage) && Equals(context.Request.RouteValues["operation"], "stage"))
            {
                stageEntered.TrySetResult();
                await releaseStage.Task.WaitAsync(timeout.Token);
            }
            await next(context);
        });
        await using var source = await Node.StartAsync(target.Client.BaseAddress!.AbsoluteUri, scopeParent: sourceParent);
        var config = new BattleConfig
        {
            RuleConfigs = new Dictionary<string, string> { ["Collisions.Ship"] = """["Collisions.Ship.Versioned"]""" },
            InitialShips = [new(10, 1, new(3, 3), 0, 0), new(20, 2, new(3, 3), 0, 0)]
        };
        await source.Service.CreateAsync(1, new(1, 2, config), 2, null);
        var before = await WaitAtTenAsync(source.Service);
        await AssertRejectedAsync();
        targetParent.Update(Collision("north", () => targetCollided.TrySetResult()));
        await AssertRejectedAsync();
        targetParent.Update(Velocity("north", new(0, 2)));
        targetParent.Update(newerCollision, newerVelocity);

        Volatile.Write(ref delayStage, true);
        var transfer = source.Service.MoveAsync(1, new(1, Guid.NewGuid()));
        try
        {
            await stageEntered.Task.WaitAsync(timeout.Token);
            sourceParent.Update(Velocity("west", new(-2, 0)));
        }
        finally
        {
            releaseStage.TrySetResult();
        }
        Assert.Equal(TransferPhase.Committed, (await transfer.WaitAsync(timeout.Token)).Phase);
        Assert.False(source.Scheduler.Receiver.IsParticipant(1, 1));
        Assert.True(target.Scheduler.Receiver.IsParticipant(1, 1));
        var restored = await target.Service.CheckpointAsync(1);
        Assert.Equal(before.Battle.Scope!.Shared, restored.Battle.Scope!.Shared.AsEnumerable());
        Assert.Equal(before.Battle.Ships, restored.Battle.Ships);
        Assert.Equal(before.Battle.Step, restored.Battle.Step);
        foreach (var (player, ship) in new[] { (1, 10), (2, 20) })
        {
            var received = await target.Service.ReceiveAsync(1, player, restored.Cycle.OpenStep!.Value, Guid.NewGuid(),
                [BattleOrder.Move(player, ship)]);
            Assert.Equal(ReplyReceipt.Accepted, received.Receipt);
        }
        var next = await WaitForRequestAsync(target, restored.Battle.Step, timeout.Token);
        Assert.All(next.Snapshot.Ships, ship =>
        {
            Assert.Equal(new Vector2D(3, 5), ship.Position);
            Assert.Equal(new Vector2D(0, 2), ship.Velocity);
        });
        await targetCollided.Task.WaitAsync(timeout.Token);

        async Task AssertRejectedAsync()
        {
            var result = await source.Service.MoveAsync(1, new(1, Guid.NewGuid()));
            Assert.Equal(TransferPhase.Aborted, result.Phase);
            Assert.True(source.Scheduler.Receiver.IsParticipant(1, 1));
            Assert.False(target.Scheduler.Receiver.IsParticipant(1, 1));
        }

        static ScopeRegistration Collision(string version, Action run) => new(collision, version, (scope, _) => new ActionCommand(() =>
        {
            Assert.Same(scope, BattleScope.Current);
            run();
        }));

        static ScopeRegistration Velocity(string version, Vector2D value) => new(velocity, version, (_, _) => value);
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

    private static async Task<GameState> WaitAtTenAsync(BattleMigration service, int minimumStep = 10)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var state = await service.CheckpointAsync(1);
            if (state.Battle.Step >= minimumStep)
                return state;
            await Task.Delay(5, timeout.Token);
        }
    }

    private static GameState State(int id) => GameState.Create(id, 1, 2, new Battle(10, 10), 2) with
    {
        Player1Login = "alice",
        Player2Login = "bob"
    };

    private static async Task<BattleSnapshotRequest> WaitForRequestAsync(Node node, int minimumStep, CancellationToken token,
        int battleId = 1)
    {
        while (true)
        {
            if (node.Scheduler.Receiver.GetOpenRequest(battleId, 1) is { } open && open.Snapshot.Step >= minimumStep)
                return open;
            await Task.Delay(5, token);
        }
    }

    private sealed class CompactionLog : ILoggerProvider, ILogger
    {
        internal ConcurrentQueue<string> Messages { get; } = new();
        internal TaskCompletionSource Suspended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<Exception?> Failure { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource RollbackFailed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ILogger CreateLogger(string categoryName) => this;
        public bool IsEnabled(LogLevel logLevel) => logLevel is LogLevel.Debug or LogLevel.Warning or LogLevel.Error;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            Messages.Enqueue(message + exception);
            if (message.Contains("suspended", StringComparison.Ordinal))
                Suspended.TrySetResult();
            if (message.StartsWith("Unable to compact progress", StringComparison.Ordinal))
                Failure.TrySetResult(exception);
            if (message.StartsWith("Awaiting a writable journal", StringComparison.Ordinal))
                RollbackFailed.TrySetResult();
        }
        public void Dispose() { }
    }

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
            string? agentAddress = null, string? directory = null, int nodeId = 0,
            IReadOnlyDictionary<string, Func<IReadOnlyList<Ship>, ICommand>>? strategies = null,
            ILoggerProvider? logs = null, Func<HttpContext, RequestDelegate, Task>? intercept = null,
            BattleScopeParent? scopeParent = null)
        {
            var path = directory ?? Path.Combine(Path.GetTempPath(), $"spacebattle-component-{Guid.NewGuid():N}");
            var peerId = 1 - nodeId;
            var app = Program.Build([
                $"--BattleServer:NodeId={nodeId}", "--BattleServer:Port=0", "--BattleServer:CertificatePath=",
                $"--BattleServer:DataDirectory={path}", $"--BattleServer:ManagementToken={ManagementKey}", "--BattleServer:Players:1:Login=alice",
                "--BattleServer:Players:1:Password=pass", "--BattleServer:Players:2:Login=bob", "--BattleServer:Players:2:Password=pass",
                "--BattleServer:Players:3:Login=charlie", "--BattleServer:Players:3:Password=pass",
                $"--BattleServer:Peers:{peerId}:Address={peer}", $"--BattleServer:Peers:{peerId}:AgentAddress={agentAddress ?? peer}",
                $"--BattleServer:Peers:{peerId}:Token={PeerKey}",
                "--BattleServer:PeerTimeoutMs=2000", "--BattleServer:ReplyTimeoutMs=3000", "--Logging:LogLevel:Default=Error",
                $"--Logging:LogLevel:SpaceBattle.Server.BattleMigration={(logs is null ? "Error" : "Debug")}"
            ], strategies ?? CollisionStrategies, scopeParent: scopeParent);
            if (logs is not null)
                app.Services.GetRequiredService<ILoggerFactory>().AddProvider(logs);
            app.Use(async (HttpContext context, RequestDelegate next) =>
            {
                if (context.Request.Headers["X-Test-Body-Feature"] == "buffered")
                {
                    context.Request.EnableBuffering();
                    await context.Request.Body.CopyToAsync(Stream.Null, context.RequestAborted);
                    context.Request.Body.Position = 0;
                }
                if (context.Request.Headers["X-Test-Body-Feature"] == "absent")
                    context.Features.Set<IHttpMaxRequestBodySizeFeature>(null);
                if (intercept is null)
                    await next(context);
                else
                    await intercept(context, next);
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
