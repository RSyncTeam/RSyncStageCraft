using RSyncStageCraft.Core.Location;
using System.Net.WebSockets;
using RSyncStageCraft.Core;
using Furniture = RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Authentication;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Core.Receiver;
using RSyncStageCraft.Core.Receiver.Ports;

namespace RSyncStageCraft.Tests;

/// <summary>
/// The connection service's own control flow, driven through scripted
/// sockets: user actions must interrupt work in flight at once, and a manual
/// Reconnect is a fresh start.
/// </summary>
public sealed class ServerConnectionServiceTests
{
    internal const string Key = "rsc1.aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string OtherKey = "rsc1.cccccccccccccccccccccccccccccccc.dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd";
    internal const string Endpoint = "wss://rsc.example.test/rsc/v1/control";
    private static readonly TimeSpan Quick = TimeSpan.FromSeconds(3);

    private static readonly ReceiverDependencySnapshot PluginsReady = new(true, true, true, true, false);

    // Long enough that only the user's action can explain a fast exit.
    private static ServerConnectionOptions SlowNetwork() => new()
    {
        ConnectTimeout = TimeSpan.FromMinutes(5),
        ReplyTimeout = TimeSpan.FromMinutes(5),
        PollInterval = TimeSpan.FromMilliseconds(50),
        MinimumBackoff = TimeSpan.FromMilliseconds(50),
        MaximumBackoff = TimeSpan.FromMilliseconds(100),
    };

    [Fact]
    public async Task DisconnectInterruptsAnUnansweredSnapshotRequest()
    {
        var settings = new Settings(Endpoint, Key, enabled: true);
        var socket = new ClientAuthenticationCoordinatorTests.ScriptedSocket();
        socket.Add(AuthenticationMessageCodec.EncodeAuthorization(new(2, 3, 4)));
        socket.ReceiveSteps.Enqueue(async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return default;
        });
        var runtime = CreateRuntime();
        await using var service = new ServerConnectionService(
            runtime, settings.Read, _ => Task.FromResult(PluginsReady),
            (_, _) => Task.FromResult<WebSocket>(socket), options: SlowNetwork());
        service.Start();
        await WaitForAsync(service, status => status.State == ServerConnectionState.Syncing, TimeSpan.FromSeconds(10));

        settings.Enabled = false;
        service.Wake();

        await WaitForAsync(service, status => status.State == ServerConnectionState.Disabled, Quick);
        Assert.True(socket.Aborted || socket.Disposed);
        Assert.Equal(0, runtime.Authentication.Count);
        await service.StopAsync();
        await runtime.ShutdownAsync();
    }

    [Fact]
    public async Task AConnectFailureNamesTheHostAndOneActionButNeverTheException()
    {
        // The exception (which could name a local path)
        // never reaches the player text.
        const string sentinel = @"C:\Users\sentinel-user\AppData\secret.json SentinelExceptionMessage-7f3a";
        var settings = new Settings(Endpoint, Key, enabled: true);
        var runtime = CreateRuntime();
        await using var service = new ServerConnectionService(
            runtime, settings.Read, _ => Task.FromResult(PluginsReady),
            (_, _) => throw new IOException(sentinel), options: SlowNetwork());
        service.Start();

        // Checked inside the wait: after the backoff the status moves on to Connecting.
        ServerConnectionStatus? unreachable = null;
        await WaitForAsync(service, status =>
        {
            if (status.State != ServerConnectionState.Unreachable)
                return false;
            unreachable = status;
            return true;
        }, TimeSpan.FromSeconds(10));

        Assert.Equal(
            "Could not reach rsc.example.test. Check the server address in Settings and your internet connection.",
            unreachable!.Detail);
        Assert.DoesNotContain("sentinel", unreachable.Detail, StringComparison.OrdinalIgnoreCase);
        await service.StopAsync();
        await runtime.ShutdownAsync();
    }

    [Fact]
    public async Task ChangingTheKeyInterruptsABlockedConnect()
    {
        var settings = new Settings(Endpoint, Key, enabled: true);
        var connects = 0;
        var runtime = CreateRuntime();
        await using var service = new ServerConnectionService(
            runtime, settings.Read, _ => Task.FromResult(PluginsReady),
            async (_, token) =>
            {
                Interlocked.Increment(ref connects);
                await Task.Delay(Timeout.Infinite, token);
                throw new InvalidOperationException("unreachable");
            },
            options: SlowNetwork());
        service.Start();
        await WaitForAsync(service, status => status.State == ServerConnectionState.Connecting, Quick);
        await WaitUntilAsync(() => Volatile.Read(ref connects) == 1, Quick);

        settings.AccessKey = OtherKey;
        service.Wake();

        // The blocked attempt is abandoned and a new one starts with the new key.
        await WaitUntilAsync(() => Volatile.Read(ref connects) == 2, Quick);
        await service.StopAsync();
        await runtime.ShutdownAsync();
    }

    [Fact]
    public async Task ReconnectInterruptsABlockedConnect()
    {
        var settings = new Settings(Endpoint, Key, enabled: true);
        var connects = 0;
        var runtime = CreateRuntime();
        await using var service = new ServerConnectionService(
            runtime, settings.Read, _ => Task.FromResult(PluginsReady),
            async (_, token) =>
            {
                Interlocked.Increment(ref connects);
                await Task.Delay(Timeout.Infinite, token);
                throw new InvalidOperationException("unreachable");
            },
            options: SlowNetwork());
        service.Start();
        await WaitUntilAsync(() => Volatile.Read(ref connects) == 1, Quick);

        service.Reconnect();

        await WaitUntilAsync(() => Volatile.Read(ref connects) == 2, Quick);
        await service.StopAsync();
        await runtime.ShutdownAsync();
    }

    [Fact]
    public async Task UnrelatedWakeDoesNotDropAHealthyAttempt()
    {
        var settings = new Settings(Endpoint, Key, enabled: true);
        var connects = 0;
        var runtime = CreateRuntime();
        await using var service = new ServerConnectionService(
            runtime, settings.Read, _ => Task.FromResult(PluginsReady),
            async (_, token) =>
            {
                Interlocked.Increment(ref connects);
                await Task.Delay(Timeout.Infinite, token);
                throw new InvalidOperationException("unreachable");
            },
            options: SlowNetwork());
        service.Start();
        await WaitUntilAsync(() => Volatile.Read(ref connects) == 1, Quick);

        // A plugin list change wakes the service, but nothing the attempt
        // depends on changed.
        service.Wake();
        await Task.Delay(TimeSpan.FromMilliseconds(300));

        Assert.Equal(1, Volatile.Read(ref connects));
        Assert.Equal(ServerConnectionState.Connecting, service.Status.State);
        await service.StopAsync();
        await runtime.ShutdownAsync();
    }

    [Theory]
    [InlineData("")]
    [InlineData(",\"poseCatalogRevision\":2")]
    public async Task MismatchedAuthorizationNeverActivatesOrRetries(string field)
    {
        var settings = new Settings(Endpoint, Key, enabled: true);
        var socket = new ClientAuthenticationCoordinatorTests.ScriptedSocket();
        var bytes = AuthenticationMessageCodec.EncodeAuthorization(new(2, 3, 4, "synthetic"));
        var json = System.Text.Encoding.UTF8.GetString(bytes).Replace(",\"poseCatalogRevision\":1", field);
        socket.Add(System.Text.Encoding.UTF8.GetBytes(json));
        var runtime = CreateRuntime();
        var connects = 0;
        await using var service = new ServerConnectionService(
            runtime, settings.Read, _ => Task.FromResult(PluginsReady),
            (_, _) =>
            {
                Interlocked.Increment(ref connects);
                return Task.FromResult<WebSocket>(socket);
            }, options: SlowNetwork());
        service.Start();
        await WaitForAsync(service, status => status.State == ServerConnectionState.SignInRefused, Quick);
        Assert.Equal("Animation catalogue mismatch. Use matching RSC client and server versions.", service.Status.Detail);
        Assert.Equal(1, Volatile.Read(ref connects));
        Assert.False(runtime.Connection.CurrentLease.IsValid);
        Assert.Equal(0, runtime.ControlIngress.RetainedBindingCount);
        Assert.Equal(0, runtime.Authentication.Count);
        Assert.False(socket.BorrowedSend.IsEmpty);
        Assert.False(socket.BorrowedReceive.IsEmpty);
        Assert.False(socket.BorrowedSend.Span.ContainsAnyExcept((byte)0));
        Assert.False(socket.BorrowedReceive.Span.ContainsAnyExcept((byte)0));
        await service.StopAsync();
        await runtime.ShutdownAsync();
    }

    [Theory]
    [InlineData(10, "This server still uses Protocol 10. Ask the host to update to Protocol 11.")]
    [InlineData(11, "Update RSyncStageCraft to Protocol 11.")]
    [InlineData(0, "Animation catalogue mismatch. Use matching RSC client and server versions.")]
    public async Task RecognizedVersionRefusalShowsUpdateWithoutRetry(int protocol, string detail)
    {
        var update = protocol == 0 ? "RSC pose catalogue mismatch." : $"Update RSyncStageCraft to Protocol {protocol}.";
        var settings = new Settings(Endpoint, Key, enabled: true);
        var connects = 0;
        await using var service = new ServerConnectionService(
            CreateRuntime(), settings.Read, _ => Task.FromResult(PluginsReady),
            (_, _) =>
            {
                Interlocked.Increment(ref connects);
                var socket = new ClientAuthenticationCoordinatorTests.ScriptedSocket
                {
                    ReportedClose = WebSocketCloseStatus.ProtocolError,
                    ReportedReason = update,
                };
                socket.Add([], type: WebSocketMessageType.Close);
                return Task.FromResult<WebSocket>(socket);
            }, options: SlowNetwork());
        service.Start();
        await WaitForAsync(service, status => status.State == ServerConnectionState.SignInRefused, Quick);
        Assert.Equal(detail, service.Status.Detail);
        Assert.Equal(1, Volatile.Read(ref connects));
    }

    [Fact]
    public async Task ReconnectAfterARefusalAllowsTheRetryAgain()
    {
        var settings = new Settings(Endpoint, Key, enabled: true);
        var connects = 0;
        var runtime = CreateRuntime();
        await using var service = new ServerConnectionService(
            runtime, settings.Read, _ => Task.FromResult(PluginsReady),
            (_, _) =>
            {
                Interlocked.Increment(ref connects);
                // The server closes right after the hello: a refused sign-in.
                var socket = new ClientAuthenticationCoordinatorTests.ScriptedSocket();
                socket.Add([], type: WebSocketMessageType.Close);
                return Task.FromResult<WebSocket>(socket);
            },
            options: SlowNetwork());
        service.Start();

        await WaitForAsync(service, status => status.State == ServerConnectionState.SignInRefused, Quick);
        Assert.Equal(2, Volatile.Read(ref connects));

        service.Reconnect();

        // A fresh start: one retry again before reporting the refusal.
        await WaitUntilAsync(() => Volatile.Read(ref connects) == 4, Quick);
        await WaitForAsync(service, status => status.State == ServerConnectionState.SignInRefused, Quick);
        await Task.Delay(TimeSpan.FromMilliseconds(300));
        Assert.Equal(4, Volatile.Read(ref connects));
        await service.StopAsync();
        await runtime.ShutdownAsync();
    }

    [Fact]
    public async Task AFirstRunWithoutAServerAddressAsksForOneAndNeverConnects()
    {
        // A new install has no default server: nothing is contacted until the
        // player enters an address in Settings.
        Assert.Empty(ServerConnectionSettings.DefaultEndpoint);
        var settings = new Settings(ServerConnectionSettings.DefaultEndpoint, Key, enabled: true);
        var runtime = CreateRuntime();
        var connects = 0;
        await using var service = new ServerConnectionService(
            runtime, settings.Read, _ => Task.FromResult(PluginsReady),
            (_, _) =>
            {
                Interlocked.Increment(ref connects);
                throw new IOException("unexpected connect");
            },
            options: SlowNetwork());
        service.Start();

        await WaitForAsync(service, status => status.State == ServerConnectionState.NotConfigured, Quick);
        Assert.Equal("Enter the server address (wss://...).", service.Status.Detail);
        service.Wake();
        await Task.Delay(TimeSpan.FromMilliseconds(200));
        Assert.Equal(ServerConnectionState.NotConfigured, service.Status.State);
        Assert.Equal(0, Volatile.Read(ref connects));
        await service.StopAsync();
        await runtime.ShutdownAsync();
    }

    [Fact]
    public async Task FurnitureCreationAndDuplicationRequireInspectedSingletonsBeforeQueueing()
    {
        var row = new Furniture.FurnitureCatalogRow(FurnitureSource.Indoor, 6000, 12, "Desk");
        var assets = new FakeFurnitureAssets();
        assets.AddSingleModel(row);
        var path = Furniture.FurnitureModelPaths.Layout(row.Source, row.ModelKey);
        assets.Layouts[path] = [.. assets.Layouts[path], .. assets.Layouts[path]];
        var resolver = new Furniture.FurnitureSupportResolver(new Furniture.FurnitureCatalog([row]), assets);
        Assert.False(resolver.Resolve(row.Identity).IsSupported);
        var runtime = CreateRuntime();
        await using var service = new ServerConnectionService(runtime, () => new(Endpoint, Key, false),
            _ => Task.FromResult(PluginsReady), furnishings: resolver);
        var attempts = 0;
        var editor = new Furniture.FurnitureEditor((request, token) =>
        {
            attempts++;
            return service.SubmitAsync(request, token);
        });
        var here = TestLocations.Default;
        var state = new FurnitureState(new(Guid.NewGuid()), new(1), new("a"), LocationScenes.SceneFor(here),
            row.Identity, new(1, 2, 3), new(0, 0, 0, 1)) { Location = here };
        Assert.Equal(ServerCommandStatus.Invalid, (await editor.PlaceAsync(here, row.Identity, new(1, 2, 3), 0)).Status);
        Assert.Equal(ServerCommandStatus.Invalid, (await editor.DuplicateAsync(here, state)).Status);
        Assert.Equal(2, attempts);
        await runtime.ShutdownAsync();
    }

    private static RSyncStageCraftRuntime CreateRuntime()
    {
        var ports = new TestGamePorts();
        return new RSyncStageCraftRuntime(ports, ports);
    }

    private static async Task WaitForAsync(
        ServerConnectionService service,
        Func<ServerConnectionStatus, bool> condition,
        TimeSpan within)
    {
        var deadline = DateTime.UtcNow + within;
        var seen = new List<string>();
        while (true)
        {
            var status = service.Status;
            if (condition(status))
                return;
            var text = $"{status.State}: {status.Detail}";
            if (seen.Count == 0 || seen[^1] != text)
                seen.Add(text);
            if (DateTime.UtcNow > deadline)
                Assert.Fail("Timed out. Statuses seen: " + string.Join(" | ", seen.Take(12)));
            await Task.Delay(TimeSpan.FromMilliseconds(10));
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan within)
    {
        var deadline = DateTime.UtcNow + within;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail("Timed out waiting for the condition.");
            await Task.Delay(TimeSpan.FromMilliseconds(10));
        }
    }

    [Fact]
    public async Task ScenePhaseBScriptedTransportAcknowledgesTransactionAfterBatchOnly()
    {
        var rows = ScenePhaseBTests.Rows;
        var socket = new ClientAuthenticationCoordinatorTests.ScriptedSocket();
        socket.Add(AuthenticationMessageCodec.EncodeAuthorization(new(2, 3, 4, "synthetic-a")));
        var codec = new ObjectControlMessageCodec();
        var ports = new TestGamePorts();
        var runtime = new RSyncStageCraftRuntime(ports, ports);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acks = new System.Collections.Concurrent.ConcurrentQueue<long>();
        SceneOperationIdentity? operation = null;
        socket.SendStep = (data, token) =>
        {
            if (!codec.TryDecode(data, out var message, out _)) return ValueTask.CompletedTask;
            var id = message!.Envelope.MessageId;
            void Reply(ObjectProtocolMessageType type, object payload)
            {
                Assert.True(codec.TryEncode(message.Envelope with { MessageType = type }, payload,
                    out var bytes, out var error), error.ToString());
                socket.Add(bytes);
            }
            switch (message.Payload)
            {
                case ObjectSnapshotRequest:
                    Reply(ObjectProtocolMessageType.ObjectSnapshotCompleted,
                        new ObjectSnapshotCompletion(id, (ObjectSnapshotMessage)rows[0]));
                    break;
                case ObjectStreamAcknowledgement ack:
                    acks.Enqueue(ack.AppliedThrough.Value);
                    if (ack.AppliedThrough.Value == 100) ready.TrySetResult();
                    if (ack.AppliedThrough.Value == 101) applied.TrySetResult();
                    break;
                case PreviewClearRequest:
                    Reply(ObjectProtocolMessageType.PreviewClearCompleted,
                        ((PreviewClearCompleted)rows[2]) with { RequestId = id });
                    break;
                case GetRestoreStatusRequest:
                    Reply(ObjectProtocolMessageType.RestoreStatusCompleted,
                        ((RestoreStatusCompleted)rows[17]) with { RequestId = id, NextOperationSequence = 1 });
                    break;
                case CommitClearRequest clear:
                    operation = clear.Operation;
                    Reply(ObjectProtocolMessageType.SceneOperationCompleted,
                        ((SceneOperationCompleted)rows[4]) with { RequestId = id, Operation = clear.Operation });
                    break;
                case ObjectEventBatchRequest batch:
                    var advance = operation.HasValue && batch.After.Value == 100;
                    if (advance)
                    {
                        Assert.Equal(new long[] { 100 }, acks.ToArray());
                        Reply(ObjectProtocolMessageType.SceneTransaction,
                            ((SceneTransaction)rows[5]) with { TransactionId = operation!.Value.OperationId });
                    }
                    var through = advance ? new ServerSequence(101) : batch.After;
                    Reply(ObjectProtocolMessageType.ObjectEventBatchCompleted,
                        new ObjectEventBatchCompletion(id, advance ? ObjectEventBatchCompletionStatus.Advanced :
                            ObjectEventBatchCompletionStatus.UpToDate, batch.After, through, through, advance ? 1 : 0, false));
                    break;
            }
            return ValueTask.CompletedTask;
        };
        await using var service = new ServerConnectionService(runtime, () => new(Endpoint, Key, true),
            _ => Task.FromResult(PluginsReady), (_, _) => Task.FromResult<WebSocket>(socket), options: SlowNetwork() with { PollInterval = TimeSpan.FromHours(1) });
        service.Start();
        var wait = TimeSpan.FromSeconds(10);
        await ready.Task.WaitAsync(wait);
        var location = ((PreviewClearRequest)rows[1]).Location;
        var preview = await service.Scenes.PreviewAsync(location, true, true).WaitAsync(wait);
        var result = await service.Scenes.ClearAsync(location,
            Assert.IsType<PreviewClearCompleted>(preview.SceneReply), true).WaitAsync(wait);
        Assert.True(result.Completed);
        await applied.Task.WaitAsync(wait);
        Assert.Equal(new long[] { 100, 101 }, acks.ToArray());
        Assert.Equal(2, runtime.Receiver.GetDesiredLocalObjects().Count);
    }

    [Fact]
    public async Task CommandsDuringPollRunBeforeSleepAndDuplicateFailsLocally()
    {
        var socket = new ClientAuthenticationCoordinatorTests.ScriptedSocket();
        socket.Add(AuthenticationMessageCodec.EncodeAuthorization(new(2, 3, 4)));
        var codec = new ObjectControlMessageCodec();
        var ports = new TestGamePorts();
        var runtime = new RSyncStageCraftRuntime(ports, ports);
        var held = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var edits = 0;
        var polls = 0;
        socket.SendStep = (data, _) =>
        {
            if (!codec.TryDecode(data, out var message, out var error)) return ValueTask.CompletedTask;
            var id = message!.Envelope.MessageId;
            byte[] Reply(ObjectProtocolMessageType type, object body) =>
                codec.TryEncode(message.Envelope with { MessageType = type }, body, out var bytes, out var failure)
                    ? bytes : throw new InvalidOperationException(failure.ToString());
            switch (message.Payload)
            {
                case ObjectSnapshotRequest:
                    socket.Add(Reply(ObjectProtocolMessageType.ObjectSnapshotCompleted,
                        new ObjectSnapshotCompletion(id, new(new(5), [], []))));
                    break;
                case ObjectEventBatchRequest:
                    Interlocked.Increment(ref polls);
                    socket.ReceiveSteps.Enqueue(async (buffer, token) =>
                    {
                        held.TrySetResult(id);
                        await resume.Task.WaitAsync(token);
                        var bytes = Reply(ObjectProtocolMessageType.ObjectEventBatchCompleted,
                            new ObjectEventBatchCompletion(id, ObjectEventBatchCompletionStatus.UpToDate,
                                new(5), new(5), new(5), 0, false));
                        bytes.CopyTo(buffer);
                        return new ValueWebSocketReceiveResult(bytes.Length, WebSocketMessageType.Text, true);
                    });
                    break;
                case DeleteObjectRequest:
                    Interlocked.Increment(ref edits);
                    socket.Add(Reply(ObjectProtocolMessageType.Rejected,
                        new ObjectRequestRejected(id, ProtocolRejectReason.NotAuthorized, null)));
                    break;
            }
            return ValueTask.CompletedTask;
        };
        await using var service = new ServerConnectionService(runtime, () => new(Endpoint, Key, true),
            _ => Task.FromResult(PluginsReady), (_, _) => Task.FromResult<WebSocket>(socket),
            options: new ServerConnectionOptions { PollInterval = TimeSpan.FromHours(1) });
        service.Start();
        var duplicate = await held.Task.WaitAsync(Quick);
        var refused = service.SubmitAsync(new DeleteObjectRequest(duplicate, new(Guid.NewGuid()), new(1)));
        var fresh = service.SubmitAsync(new DeleteObjectRequest(Guid.NewGuid(), new(Guid.NewGuid()), new(1)));
        resume.TrySetResult();
        var local = await refused.WaitAsync(Quick);
        Assert.Equal(ServerCommandStatus.Invalid, local.Status);
        Assert.False(local.OutcomeUnknown);
        Assert.Equal(ServerCommandStatus.Rejected, (await fresh.WaitAsync(Quick)).Status);
        await WaitUntilAsync(() => Volatile.Read(ref polls) == 2, Quick);
        Assert.Equal(1, edits);
        Assert.Equal(1, service.SessionSerial);
        await service.StopAsync().WaitAsync(Quick);
        await runtime.ShutdownAsync();
    }

    private sealed class Settings(string endpoint, string key, bool enabled)
    {
        private readonly object gate = new();
        private string accessKey = key;
        private bool isEnabled = enabled;

        public string AccessKey
        {
            set { lock (gate) accessKey = value; }
        }

        public bool Enabled
        {
            set { lock (gate) isEnabled = value; }
        }

        public ServerConnectionSettings Read()
        {
            lock (gate)
                return new(endpoint, accessKey, isEnabled);
        }
    }

    [Theory]
    [InlineData("cancel-wait")]
    [InlineData("disconnect")]
    [InlineData("send")]
    [InlineData("receive")]
    public async Task SnapshotAcknowledgedAndDisconnectCompletesBothQueuedAndInFlightCommands(string fault)
    {
        var socket = new ClientAuthenticationCoordinatorTests.ScriptedSocket();
        socket.Add(AuthenticationMessageCodec.EncodeAuthorization(new(2, 3, 4)));
        var codec = new ObjectControlMessageCodec();
        var ports = new TestGamePorts();
        var runtime = new RSyncStageCraftRuntime(ports, ports);
        static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        var atPoll = Signal();
        var resume = Signal();
        var sent = Signal();
        var enabled = true;
        var sends = 0;
        var acks = 0;
        var wait = TimeSpan.FromSeconds(10);
        socket.SendStep = (data, token) =>
        {
            if (!codec.TryDecode(data, out var message, out _))
                return ValueTask.CompletedTask;
            var id = message!.Envelope.MessageId;
            byte[] Reply(ObjectProtocolMessageType kind, object body) =>
                codec.TryEncode(message.Envelope with { MessageType = kind }, body, out var bytes, out var error)
                    ? bytes : throw new InvalidOperationException(error.ToString());
            if (message.Payload is ObjectSnapshotRequest)
                socket.Add(Reply(ObjectProtocolMessageType.ObjectSnapshotCompleted, new ObjectSnapshotCompletion(id, new(new(5), [], []))));
            if (message.Payload is ObjectStreamAcknowledgement)
                acks++;
            if (message.Payload is ObjectEventBatchRequest)
                socket.ReceiveSteps.Enqueue(async (buffer, cancellation) =>
                {
                    atPoll.TrySetResult();
                    await resume.Task.WaitAsync(cancellation);
                    var bytes = Reply(ObjectProtocolMessageType.ObjectEventBatchCompleted,
                        new ObjectEventBatchCompletion(id, ObjectEventBatchCompletionStatus.UpToDate, new(5), new(5), new(5), 0, false));
                    bytes.CopyTo(buffer);
                    return new ValueWebSocketReceiveResult(bytes.Length, WebSocketMessageType.Text, true);
                });
            if (message.Payload is DeleteObjectRequest)
            {
                sends++;
                if (fault == "send")
                {
                    sent.TrySetResult();
                    return ValueTask.FromException(new WebSocketException());
                }
                socket.ReceiveSteps.Enqueue(async (_, cancellation) =>
                {
                    sent.TrySetResult();
                    if (fault == "receive")
                        throw new WebSocketException();
                    await Task.Delay(Timeout.Infinite, cancellation);
                    return default;
                });
            }
            return ValueTask.CompletedTask;
        };
        await using var service = new ServerConnectionService(runtime, () => new(Endpoint, Key, Volatile.Read(ref enabled)),
            _ => Task.FromResult(PluginsReady), (_, _) => Task.FromResult<WebSocket>(socket),
            options: new ServerConnectionOptions { PollInterval = TimeSpan.FromMilliseconds(20) });
        service.Start();
        await atPoll.Task.WaitAsync(wait);
        static DeleteObjectRequest Request() => new(Guid.NewGuid(), new(Guid.NewGuid()), new(1));
        using var cancel = new CancellationTokenSource();
        var cancelled = service.SubmitAsync(Request(), cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        using var stopWaiting = new CancellationTokenSource();
        var active = service.SubmitAsync(Request(), stopWaiting.Token);
        var queued = service.SubmitAsync(Request());
        resume.TrySetResult();
        await sent.Task.WaitAsync(wait);
        if (fault == "cancel-wait")
        {
            stopWaiting.Cancel();
            Assert.True((await active.WaitAsync(wait)).OutcomeUnknown);
        }
        Volatile.Write(ref enabled, false);
        service.Wake();
        Assert.False((await queued.WaitAsync(wait)).OutcomeUnknown);
        Assert.True((await active.WaitAsync(wait)).OutcomeUnknown);
        await service.StopAsync().WaitAsync(wait);
        await runtime.ShutdownAsync();
        Assert.Equal(1, sends);
        Assert.Equal(1, acks);
    }
}
