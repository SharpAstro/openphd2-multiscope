using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Devices.Guider;

namespace TianWen.OpenPHD2MultiScope;

/// <summary>
/// Speaks PHD2's event-monitoring protocol to every connected imaging program and drives the one
/// real PHD2 through TianWen's <see cref="IGuider"/>.
/// <list type="bullet">
/// <item>Every request gets a reply (a result or a JSON-RPC error), so no client waits on a timeout.</item>
/// <item>Commands that would disturb the other programs' exposures (dither, stop, pause, loop,
/// disconnect) go through a <see cref="SharedCommandBarrier{TArgs}"/>: they act once every
/// connected program asked. Commands that do not (guide, unpause, every query) act at once.</item>
/// <item>It is the program that asks, not the connection, of which it can have several (<see cref="Register"/>). Its newest
/// request replaces the one before, and after one to stop, nothing waits for it (<see cref="ImagingProgram.IsDone"/>).</item>
/// <item>Queries, and what the driver has no method for, go to PHD2 as they are (<see cref="IPhd2"/>).</item>
/// <item>Guider events go through one queue, so every client sees them in PHD2's order.</item>
/// <item>If PHD2 goes away, every client is closed and the proxy reconnects.</item>
/// </list>
/// </summary>
internal sealed class ProxyServer
{
    private static readonly TimeSpan StopCaptureTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LoopTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan GuiderPollInterval = TimeSpan.FromSeconds(1);

    private readonly IGuider _guider;
    private readonly IPhd2 _phd2;
    private readonly ProxyOptions _options;
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;
    private readonly Func<IPEndPoint, IPEndPoint, int?> _findProcess;
    private readonly ConcurrentDictionary<int, ClientConnection> _clients = new();
    private readonly Lock _registration = new();
    private readonly SemaphoreSlim _phd2Turn = new(1, 1);
    private readonly Channel<GuiderNotification> _notifications = Channel.CreateUnbounded<GuiderNotification>(new UnboundedChannelOptions { SingleReader = true });
    private readonly SharedCommand<DitherArgs> _dither;
    private readonly SharedCommand<bool> _stopCapture;
    private readonly SharedCommand<bool> _loop;
    private readonly SharedCommand<bool> _pause;
    private readonly SharedCommand<bool> _disconnectEquipment;
    private readonly ISharedCommand[] _sharedCommands;
    private int _nextClientId;
    private string _appState = "Stopped";
    private double _pixelScale = double.NaN;
    private int _guideFrame;
    private int _ready;
    private int _warnedOfListeners;
    /// <summary>PHD2 took a start or a dither, and has not said yet how that ended.</summary>
    private volatile bool _underWay;
    private CancellationToken _stopping;

    public ProxyServer(IGuider guider, IPhd2 phd2, ProxyOptions options, ILogger logger, TimeProvider timeProvider, Func<IPEndPoint, IPEndPoint, int?>? findProcess = null)
    {
        _guider = guider;
        _phd2 = phd2;
        _options = options;
        _logger = logger;
        _timeProvider = timeProvider;
        _findProcess = findProcess ?? ClientProcess.Find;

        _dither = new("dither", options.SharedCommandTimeout, async (args, ct) =>
        {
            await _guider.DitherAsync(args.Amount, args.Settle.Pixels, args.Settle.Time, args.Settle.Timeout, args.RaOnly, ct).ConfigureAwait(false);
            _underWay = true;
        });
        _stopCapture = new("stop_capture", options.SharedCommandTimeout, (_, ct) => _guider.StopCaptureAsync(StopCaptureTimeout, ct)) { SaysDone = true };
        _loop = new("loop", options.SharedCommandTimeout, async (_, ct) =>
        {
            if (!await _guider.LoopAsync(LoopTimeout, ct).ConfigureAwait(false))
            {
                throw new GuiderException($"PHD2 did not start looping within {LoopTimeout.TotalSeconds:0} s");
            }
        });
        _pause = new("set_paused", options.SharedCommandTimeout, (_, ct) => _guider.PauseAsync(ct));
        _disconnectEquipment = new("set_connected", options.SharedCommandTimeout, (_, ct) => _guider.DisconnectEquipmentAsync(ct)) { SaysDone = true };
        _sharedCommands = [_dither, _stopCapture, _loop, _pause, _disconnectEquipment];

        _guider.GuiderStateChangedEvent += (_, e) =>
        {
            switch (e.Event)
            {
                case "SettleBegin":
                    _underWay = true;
                    break;

                case "SettleDone" or "CalibrationFailed":
                    _underWay = false;
                    break;

                case "GuidingStopped" or "LoopingExposuresStopped":
                    NoteTheEnd(ofCapturing: e.Event is "LoopingExposuresStopped");
                    break;
            }
            _notifications.Writer.TryWrite(e.Event is "Settling" or "SettleDone"
                // Asked for right here, not where the queue is read: a client that takes its writes slowly holds that up for
                // seconds, and the driver knows only the newest settle, and hands out the end of one once.
                ? new GuiderNotification.Settle(_guider.GetSettleProgressAsync(_stopping).AsTask())
                : new GuiderNotification.StateChanged(e.Event, e.AppState));
        };
        _guider.GuideCorrectionEvent += (_, e) =>
        {
            if (e.RaError is { } ra && e.DecError is { } dec)
            {
                _notifications.Writer.TryWrite(new GuiderNotification.GuideStep(ra, dec, e.RaCorrectionMs, e.DecCorrectionMs));
            }
        };
        _guider.GuidingErrorEvent += (_, e) => _logger.LogError(e.Exception, "PHD2 reported an error: {ErrorMessage}", e.Message);
    }

    internal IReadOnlyCollection<ImagingProgram> ConnectedPrograms => [.. _clients.Values.Select(client => client.Program).Distinct()];

    internal ChannelReader<GuiderNotification> Notifications => _notifications.Reader;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        _stopping = cancellationToken;

        using var listener = new TcpListener(_options.ListenAddress, _options.ListenPort);
        listener.Start();
        _logger.LogInformation("Listening on {ListenAddress}:{ListenPort} for PHD2 clients, relaying to PHD2 instance {Phd2Instance} on {Phd2Host}",
            _options.ListenAddress, _options.ListenPort, _options.Phd2Instance, _options.Phd2Host);

        var pump = PumpNotificationsAsync(cancellationToken);
        var accept = AcceptClientsAsync(listener, cancellationToken);
        var sharedTimeouts = ReevaluateSharedCommandsAsync(cancellationToken);
        try
        {
            await SuperviseGuiderAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            listener.Stop();
            CloseAllClients("the proxy is stopping");
            _notifications.Writer.TryComplete();
            await IgnoreCancellation(pump).ConfigureAwait(false);
            await IgnoreCancellation(accept).ConfigureAwait(false);
            await IgnoreCancellation(sharedTimeouts).ConfigureAwait(false);
            if (_guider.Connected)
            {
                await _guider.DisconnectAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Keeps the link to PHD2 up: connect, watch, and on loss drop every client and reconnect.</summary>
    internal async Task SuperviseGuiderAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await _guider.ConnectAsync(cancellationToken).ConfigureAwait(false);
                _underWay = false;
                await WaitForGreetingAsync(cancellationToken).ConfigureAwait(false);
                await ReadPixelScaleAsync(cancellationToken).ConfigureAwait(false);
                Volatile.Write(ref _ready, 1);
                _logger.LogInformation("Connected to {GuiderInfo}, state {AppState}", _guider.DriverInfo, Volatile.Read(ref _appState));
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning("Cannot reach PHD2 instance {Phd2Instance} on {Phd2Host} ({Reason}); retrying in {ReconnectDelay}",
                    _options.Phd2Instance, _options.Phd2Host, ex.Message, _options.ReconnectDelay);
                await Task.Delay(_options.ReconnectDelay, _timeProvider, cancellationToken).ConfigureAwait(false);
                continue;
            }

            while (_guider.Connected && !cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(GuiderPollInterval, _timeProvider, cancellationToken).ConfigureAwait(false);
            }

            Volatile.Write(ref _ready, 0);
            if (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning("Lost the connection to PHD2; closing every client and reconnecting");
                CloseAllClients("PHD2 went away");

                // Otherwise the driver has PHD2 connect its equipment again with the next connection, and does not connect
                // while that fails: with the camera unplugged no program would get in, and PHD2 would be told to try every
                // 5 s. Whether the equipment is to be connected is for the programs to say.
                await _guider.DisconnectAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// PHD2 greets a new connection with its Version and AppState events, which the driver reads
    /// on its own thread: until they arrive it knows neither, and a client greeted in that window
    /// would be told the wrong state. Wait for them, briefly.
    /// </summary>
    private async Task WaitForGreetingAsync(CancellationToken cancellationToken)
    {
        var deadline = _timeProvider.GetUtcNow() + TimeSpan.FromSeconds(5);
        while (true)
        {
            var (appState, _) = await _guider.GetStatusAsync(cancellationToken).ConfigureAwait(false);
            var hasVersion = _guider.DriverInfo?.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 1;
            if (appState is { Length: > 0 } and not "Unknown" && hasVersion)
            {
                Volatile.Write(ref _appState, appState);
                return;
            }
            if (_timeProvider.GetUtcNow() >= deadline)
            {
                _logger.LogWarning("PHD2 did not report its version and state within 5 s; continuing with state {AppState}", Volatile.Read(ref _appState));
                return;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(100), _timeProvider, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The driver tells the errors of a guide step only once it has read PHD2's pixel scale. It does that by itself where it is
    /// the one to start the guiding, but the programs start it (<see cref="GuideAsync"/>), or somebody at PHD2's window.
    /// </summary>
    private async Task ReadPixelScaleAsync(CancellationToken cancellationToken)
    {
        try
        {
            Volatile.Write(ref _pixelScale, await _guider.PixelScaleAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (GuiderException ex)
        {
            _logger.LogWarning("Cannot read PHD2's pixel scale ({Reason}): the programs get no guide steps", ex.Message);
        }
    }

    private async Task AcceptClientsAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            Socket socket;
            try
            {
                socket = await listener.AcceptSocketAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (SocketException ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning("Accepting a client failed: {Reason}", ex.Message);
                continue;
            }

            socket.NoDelay = true;
            var client = new ClientConnection(Interlocked.Increment(ref _nextClientId), socket, _options.ClientWriteTimeout, _logger);

            if (Volatile.Read(ref _ready) == 0 || !_guider.Connected)
            {
                // PHD2 itself would refuse the connection; closing at once lets the client retry.
                _logger.LogWarning("Refusing client {Client}: not connected to PHD2", client);
                await client.DisposeAsync().ConfigureAwait(false);
                continue;
            }

            _ = ServeClientAsync(client, cancellationToken);
        }
    }

    private async Task ServeClientAsync(ClientConnection client, CancellationToken cancellationToken)
    {
        try
        {
            // What PHD2 sends a new client before anything else.
            var version = _guider.DriverInfo?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
            await SendEventAsync(client, new VersionEvent(version.ElementAtOrDefault(1) ?? "Unknown", version.ElementAtOrDefault(2) ?? ""), cancellationToken).ConfigureAwait(false);
            await SendEventAsync(client, new AppStateEvent(Volatile.Read(ref _appState)), cancellationToken).ConfigureAwait(false);

            // Only now does it receive broadcasts, so nothing can arrive before the greeting.
            Register(client);

            using var reader = new LineReader(client.Stream);
            while (!cancellationToken.IsCancellationRequested && !client.IsClosed
                && await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                if (await HandleLineAsync(client, line, cancellationToken).ConfigureAwait(false) is { } reply)
                {
                    await client.SendAsync(reply, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or InvalidDataException)
        {
            if (!client.IsClosed)
            {
                _logger.LogInformation("Client {Client} dropped: {Reason}", client, ex.Message);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Client {Client} failed", client);
        }
        finally
        {
            await client.DisposeAsync().ConfigureAwait(false);
            Unregister(client);
        }
    }

    /// <summary>
    /// Makes a client one that receives broadcasts, and its program one of those a shared command waits for. All connections of
    /// a process are one program: N.I.N.A. up to 3.2 keeps one only to listen, and opens another for every request.
    /// </summary>
    internal void Register(ClientConnection client)
    {
        var processId = client is { RemoteEndPoint: { } remote, LocalEndPoint: { } local } ? _findProcess(remote, local) : null;
        lock (_registration)
        {
            if (processId is { } id)
            {
                client.Program = ConnectedPrograms.FirstOrDefault(program => program.Process?.Id == id)
                    ?? new ImagingProgram(client.Id, new ClientProcess(id, ClientProcess.NameOf(id)));
            }
            _clients[client.Id] = client;
        }
        LogComingOrGoing(client, "connected");
    }

    internal void Unregister(ClientConnection client)
    {
        _clients.TryRemove(client.Id, out _);
        LogComingOrGoing(client, "disconnected");

        // A round may have been waiting only for this program.
        if (!_stopping.IsCancellationRequested)
        {
            ReevaluateSharedCommands();
        }
    }

    /// <summary>Tells of a program's first and last connection. Those between are too many: N.I.N.A. can open one every second.</summary>
    private void LogComingOrGoing(ClientConnection client, string what)
    {
        var hasOthers = _clients.Values.Any(other => other != client
            && (client.Program.Process is null ? IsFromSameComputer(other, client) : other.Program == client.Program));
        _logger.Log(hasOthers ? LogLevel.Debug : LogLevel.Information, "{Program} {What} ({ProgramCount} connected)", client, what, ConnectedPrograms.Count);
    }

    /// <summary>
    /// The program that asks. On another computer its process cannot be told. But one that opens a connection for every request
    /// also has one that it only listens on. So a connection from there belongs to that one, where its very first request is one
    /// for which it matters who asks. A program with a single connection has asked for something else before.
    /// </summary>
    private ImagingProgram ProgramOf(ClientConnection client)
    {
        if (client is { Program.Process: not null } or { Requests: > 1 })
        {
            return client.Program;
        }

        var listeners = _clients.Values.Where(other => other is { Program.Process: null, Requests: 0 } && IsFromSameComputer(other, client)).OrderBy(other => other.Id).ToArray();
        if (listeners.Length > 1 && Interlocked.Exchange(ref _warnedOfListeners, 1) == 0)
        {
            _logger.LogWarning("{Count} programs on the computer of {Client} open a connection for every request, and cannot be told apart from here, "
                + "so what waits for all programs waits for ever. Run openphd2-multiscope on that computer", listeners.Length, client);
        }
        return listeners is [var listener, ..] ? listener.Program : client.Program;
    }

    private static bool IsFromSameComputer(ClientConnection a, ClientConnection b) => a.RemoteEndPoint is { Address: var address } && address.Equals(b.RemoteEndPoint?.Address);

    /// <summary>Handles one request line and returns the reply line, or <see langword="null"/> for a notification.</summary>
    internal async Task<byte[]?> HandleLineAsync(ClientConnection client, string line, CancellationToken cancellationToken)
    {
        if (!RpcRequest.TryParse(line, out var request, out var parseError, out var idForError) || request is null)
        {
            _logger.LogWarning("Client {Client} sent a line that is not a JSON-RPC request ({Error}): {Line}", client, parseError?.Message, Truncate(line));
            return RpcResponse.Error(idForError, parseError ?? RpcError.InvalidRequest);
        }

        client.CountRequest();
        using (request)
        {
            byte[] reply;
            try
            {
                reply = await DispatchAsync(client, request, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning("{Method} from client {Client} failed: {Reason}", request.Method, client, ex.Message);
                reply = RpcResponse.Error(request.Id, RpcError.Failed(ex.Message));
            }

            return request.IsNotification ? null : reply;
        }
    }

    private async Task<byte[]> DispatchAsync(ClientConnection client, RpcRequest request, CancellationToken ct)
    {
        var id = request.Id;
        switch (request.Method)
        {
            case "set_connected":
                if (!request.TryGetParam("connected", 0, out var connectedParam) || connectedParam.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    return RpcResponse.Error(id, RpcError.InvalidParams("set_connected takes one boolean"));
                }
                if (connectedParam.GetBoolean())
                {
                    GoesOn(ProgramOf(client));
                    await InTurnAsync(async () =>
                    {
                        await _guider.ConnectEquipmentAsync(ct).ConfigureAwait(false);
                        return true;
                    }, ct).ConfigureAwait(false);
                    return RpcResponse.Result(id, 0);
                }
                {
                    var standsStill = await AppStateAsync(ct).ConfigureAwait(false) is "Stopped";
                    var reply = await RequestSharedAsync(client, request, _disconnectEquipment, true, ct).ConfigureAwait(false);
                    if (standsStill)
                    {
                        ProgramOf(client).SeesTheEnd();
                    }
                    return reply;
                }

            case "guide":
                return await GuideAsync(client, request, ct).ConfigureAwait(false);

            case "dither":
                {
                    if (!request.TryGetParam("amount", 0, out var amountParam) || !amountParam.TryGetDouble(out var amount) || amount <= 0)
                    {
                        return RpcResponse.Error(id, RpcError.InvalidParams("dither needs a positive amount"));
                    }
                    var raOnly = request.TryGetParam("raOnly", 1, out var raOnlyParam) && raOnlyParam.ValueKind is JsonValueKind.True;
                    if (!TryReadSettle(request, "settle", 2, out var settle, out var settleError))
                    {
                        return RpcResponse.Error(id, settleError);
                    }
                    return await RequestSharedAsync(client, request, _dither, new DitherArgs(amount, raOnly, settle), ct).ConfigureAwait(false);
                }

            case "loop":
                // So nobody is disturbed: after a meridian flip N.I.N.A. has it loop to select a new star.
                if (GuidesForNobody(await AppStateAsync(ct).ConfigureAwait(false)))
                {
                    GoesOn(ProgramOf(client));
                    await _loop.RunAsync(true, ct).ConfigureAwait(false);
                    return RpcResponse.Result(id, 0);
                }
                return await RequestSharedAsync(client, request, _loop, true, ct).ConfigureAwait(false);

            case "stop_capture":
                {
                    var appState = await AppStateAsync(ct).ConfigureAwait(false);
                    if (!GuidesForNobody(appState))
                    {
                        return await RequestSharedAsync(client, request, _stopCapture, true, ct).ConfigureAwait(false);
                    }

                    var program = ProgramOf(client);
                    IsDone(program);
                    if (appState is "Stopped")
                    {
                        program.SeesTheEnd();
                    }
                    else
                    {
                        // So it is after a calibration that failed, too, and PHD2 takes no new start then until it is stopped:
                        // N.I.N.A. stops it, and tries again.
                        await _stopCapture.RunAsync(true, ct).ConfigureAwait(false);
                    }
                    ReevaluateSharedCommands();
                    return RpcResponse.Result(id, 0);
                }

            case "set_paused":
                {
                    if (!request.TryGetParam("paused", 0, out var pausedParam) || pausedParam.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    {
                        return RpcResponse.Error(id, RpcError.InvalidParams("set_paused takes a boolean"));
                    }
                    if (pausedParam.GetBoolean())
                    {
                        return await RequestSharedAsync(client, request, _pause, true, ct).ConfigureAwait(false);
                    }
                    GoesOn(ProgramOf(client));
                    await _guider.UnpauseAsync(ct).ConfigureAwait(false);
                    return RpcResponse.Result(id, 0);
                }

            case "get_app_state":
                {
                    var program = ProgramOf(client);
                    // Read before PHD2 is asked: an answer from before the end is not to count as one from after it.
                    var sawTheEnd = program.SawTheEnd;
                    var answer = await AskPhd2Async(request.Method, request.Params, ct).ConfigureAwait(false);
                    if (sawTheEnd && StateIn(answer) is not (null or "Stopped"))
                    {
                        // It sees PHD2 at work for others, and may go on with that. N.I.N.A. does, and asks for nothing then.
                        GoesOn(program);
                    }
                    return RpcResponse.Of(id, answer);
                }

            // PHD2 itself refuses these two where they would disturb: the one while it calibrates or guides, the other while its
            // equipment is connected.
            case "find_star" or "set_profile":
            // These change nothing.
            case var query when query.StartsWith("get_", StringComparison.Ordinal):
                return RpcResponse.Of(id, await AskPhd2Async(request.Method, request.Params, ct).ConfigureAwait(false));

            default:
                _logger.LogWarning("Client {Client} called {Method}, which the proxy does not support", client, request.Method);
                return RpcResponse.Error(id, RpcError.MethodNotFound(request.Method));
        }
    }

    /// <summary>
    /// Has PHD2 guide, with all that the program asks for. That is done at once, since it disturbs nobody: when PHD2 already
    /// guides, it only settles again.
    /// </summary>
    private async Task<byte[]> GuideAsync(ClientConnection client, RpcRequest request, CancellationToken ct)
    {
        var program = ProgramOf(client);
        GoesOn(program);

        var parameters = request.Params;
        if (request.TryGetParam("recalibrate", 1, out var recalibrate) && recalibrate.ValueKind is JsonValueKind.True
            && OthersThan(program, client).Any(other => !other.IsDone) && await AppStateAsync(ct).ConfigureAwait(false) is "Guiding" or "LostLock" or "Paused")
        {
            // A calibration moves the star about for minutes. N.I.N.A. asks for none either where PHD2 guides already.
            _logger.LogInformation("{Program} wants a new calibration, but PHD2 already guides for others: it only settles", client);
            parameters = Without(request, "recalibrate");
        }

        var answer = await AskPhd2Async(request.Method, parameters, ct).ConfigureAwait(false);
        if (!answer.TryGetProperty("error", out var error))
        {
            _underWay = true;
        }
        else if (_underWay && error.TryGetProperty("message", out var message) && message.GetString()?.Contains("in progress", StringComparison.Ordinal) is true)
        {
            // Two programs that start together: PHD2 takes no second start until the first has settled. The events that tell how
            // that one ends are the ones this program waits for, too. After a calibration that failed PHD2 says the same, until
            // it is stopped, but then nothing is under way.
            _logger.LogInformation("{Program} asked to guide, which PHD2 is starting already", client);
            return RpcResponse.Result(request.Id, 0);
        }
        return RpcResponse.Of(request.Id, answer);
    }

    private static JsonElement Without(RpcRequest request, string left)
    {
        using var document = JsonDocument.Parse(RpcMessage.Write(writer =>
        {
            (string Name, int Position)[] parameters = [("settle", 0), ("recalibrate", 1), ("roi", 2)];
            foreach (var (name, position) in parameters)
            {
                if (name != left && request.TryGetParam(name, position, out var value))
                {
                    writer.WritePropertyName(name);
                    value.WriteTo(writer);
                }
            }
        }));
        return document.RootElement.Clone();
    }

    private async Task<string?> AppStateAsync(CancellationToken ct) => StateIn(await AskPhd2Async("get_app_state", null, ct).ConfigureAwait(false));

    private static string? StateIn(JsonElement answer) => answer.TryGetProperty("result", out var state) && state.ValueKind is JsonValueKind.String ? state.GetString() : null;

    /// <summary>Whether PHD2 neither guides nor calibrates in that state, nor begins to.</summary>
    private bool GuidesForNobody(string? appState) => appState is "Stopped" || (appState is "Looping" or "Selected" && !_underWay);

    private Task<JsonElement> AskPhd2Async(string method, JsonElement? parameters, CancellationToken ct) => InTurnAsync(async () =>
    {
        if (!_guider.Connected)
        {
            throw new GuiderException("PHD2 is not connected");
        }

        try
        {
            return await _phd2.AskAsync(method, parameters, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // It hangs. The driver would find out only with a request of its own, so it is told: the supervision then closes
            // every client, and lets them in again once PHD2 answers.
            await _guider.DisconnectAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }, ct);

    /// <summary>
    /// PHD2 answers one request after another, so it is asked one after another. A query that would wait behind the connecting
    /// of the equipment, which can take a minute, does not take PHD2 for one that hangs then.
    /// </summary>
    private async Task<T> InTurnAsync<T>(Func<Task<T>> ask, CancellationToken ct)
    {
        await _phd2Turn.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await ask().ConfigureAwait(false);
        }
        finally
        {
            _phd2Turn.Release();
        }
    }

    /// <summary>The program uses the guiding, and asks for <paramref name="now"/>, if anything. That replaces all it asked for before.</summary>
    private void GoesOn(ImagingProgram program, ISharedCommand? now = null)
    {
        program.GoesOn();
        foreach (var command in _sharedCommands.Where(command => command != now))
        {
            command.Withdraw(program.Id);
        }
    }

    /// <summary>
    /// The program asks for the end of the guiding. That, too, replaces what it asked for before, only stopping and
    /// disconnecting go together. What waited for this program alone has to be looked at again then.
    /// </summary>
    private void IsDone(ImagingProgram program)
    {
        program.AsksToStop();
        foreach (var command in _sharedCommands.Where(command => !command.SaysDone))
        {
            command.Withdraw(program.Id);
        }
    }

    /// <summary>
    /// PHD2 has stopped guiding, or capturing altogether. What was asked for before that has happened with it, or cannot any
    /// more. Kept, it would count in a round hours later, since a program does not always take it back.
    /// </summary>
    private void NoteTheEnd(bool ofCapturing)
    {
        _dither.Clear();
        _loop.Clear();
        _pause.Clear();
        if (ofCapturing)
        {
            _stopCapture.Clear();
            foreach (var program in ConnectedPrograms)
            {
                program.SeesTheEnd();
            }
        }
    }

    /// <summary>
    /// Those of the programs that a command waits for: the ones that go on, and the ones that asked for it. One that is done
    /// first would otherwise keep the others from dithering, and from stopping for a meridian flip, for the rest of the night.
    /// </summary>
    private static IEnumerable<int> WaitedFor(ISharedCommand command, IEnumerable<ImagingProgram> programs)
        => programs.Where(program => !program.IsDone || command.HasAsked(program.Id)).Select(program => program.Id);

    /// <summary>
    /// The programs besides the one that asks. The connection it asks over can be one it has only for that, and is no other
    /// program then. A second one of that kind, open at the same moment, does count: it looks like a program that has just
    /// begun, and one too many ruins no exposure. A shared command then runs when that one closes, so that a refusal by PHD2
    /// is only in the log. A new calibration is left out, as it is where PHD2 guides for others.
    /// </summary>
    private IEnumerable<ImagingProgram> OthersThan(ImagingProgram program, ClientConnection client)
        => ConnectedPrograms.Where(other => other != program && other != client.Program);

    private async Task<byte[]> RequestSharedAsync<TArgs>(ClientConnection client, RpcRequest request, SharedCommand<TArgs> command, TArgs args, CancellationToken ct)
    {
        var program = ProgramOf(client);
        if (command.SaysDone)
        {
            IsDone(program);
        }
        else
        {
            GoesOn(program, command);
        }

        var decision = command.Barrier.Request(program.Id, args, [program.Id, .. WaitedFor(command, OthersThan(program, client))], _timeProvider.GetUtcNow());
        switch (decision)
        {
            case { Outcome: BarrierOutcome.Fire, Args: { } fireArgs }:
                LogFire(command.Barrier.Command, decision);
                // The reply to the program that completed the round reports what PHD2 said.
                await command.RunAsync(fireArgs, ct).ConfigureAwait(false);
                return RpcResponse.Result(request.Id, 0);

            case { Outcome: BarrierOutcome.Duplicate }:
                _logger.LogInformation("{Program} asked for {Command} again; still waiting for {Waiting} of {Needed} programs",
                    client, command.Barrier.Command, decision.Needed - decision.Requested, decision.Needed);
                return RpcResponse.Result(request.Id, 0);

            default:
                // Acknowledge at once, as PHD2 does: the client then waits for the events (SettleDone
                // after a dither) that arrive when the round fires.
                _logger.LogInformation("{Program} asked for {Command}: {Requested} of {Needed} programs have asked",
                    client, command.Barrier.Command, decision.Requested, decision.Needed);
                // One that is done is one less to wait for.
                ReevaluateSharedCommands();
                return RpcResponse.Result(request.Id, 0);
        }
    }

    private void ReevaluateSharedCommands()
    {
        var now = _timeProvider.GetUtcNow();
        foreach (var command in _sharedCommands)
        {
            command.Reevaluate([.. WaitedFor(command, ConnectedPrograms)], now, this);
        }
    }

    private async Task ReevaluateSharedCommandsAsync(CancellationToken cancellationToken)
    {
        if (_options.SharedCommandTimeout is null)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), _timeProvider);
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            ReevaluateSharedCommands();
        }
    }

    private void LogFire<TArgs>(string command, BarrierDecision<TArgs> decision)
    {
        if (decision.TimedOut)
        {
            _logger.LogWarning("{Command}: only {Requested} of {Needed} programs asked within {Timeout}; acting anyway",
                command, decision.Requested, decision.Needed, _options.SharedCommandTimeout);
        }
        else
        {
            _logger.LogInformation("{Command}: {Requested} of {Needed} programs have asked; acting now", command, decision.Requested, decision.Needed);
        }
    }

    /// <summary>Fires a round that completed without a request in hand (a client left, or the timeout passed).</summary>
    private void FireInBackground<TArgs>(SharedCommand<TArgs> command, BarrierDecision<TArgs> decision, TArgs args)
    {
        LogFire(command.Barrier.Command, decision);
        _ = Task.Run(async () =>
        {
            try
            {
                await command.RunAsync(args, _stopping).ConfigureAwait(false);
            }
            catch (Exception ex) when (!_stopping.IsCancellationRequested)
            {
                _logger.LogError(ex, "{Command} failed", command.Barrier.Command);
            }
        });
    }

    private async Task PumpNotificationsAsync(CancellationToken cancellationToken)
    {
        await foreach (var notification in _notifications.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            try
            {
                if (await ToEventAsync(notification, cancellationToken).ConfigureAwait(false) is { } @event)
                {
                    await BroadcastAsync(@event, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not relay {Notification}", notification);
            }
        }
    }

    internal async ValueTask<PhdEvent?> ToEventAsync(GuiderNotification notification, CancellationToken cancellationToken)
    {
        switch (notification)
        {
            case GuiderNotification.GuideStep step:
                {
                    var scale = Volatile.Read(ref _pixelScale);
                    if (!(scale > 0))
                    {
                        scale = await _guider.PixelScaleAsync(cancellationToken).ConfigureAwait(false);
                        Volatile.Write(ref _pixelScale, scale);
                    }
                    return scale > 0 ? ToGuideStep(step, scale, Interlocked.Increment(ref _guideFrame)) : null;
                }

            case GuiderNotification.Settle(var progress):
                return await progress.ConfigureAwait(false) switch
                {
                    { Done: true } ended => new SettleDoneEvent(ended.Status, ended.Error is { Length: > 0 } error ? error : null),
                    { } settling => new SettlingEvent(settling.Distance, settling.Time, settling.SettleTime, settling.StarLocked),
                    null => null,
                };

            case GuiderNotification.StateChanged(var name, var appState):
                if (appState is { Length: > 0 } and not "Unknown")
                {
                    Volatile.Write(ref _appState, appState);
                }

                if (name is "ConfigurationChange")
                {
                    // The guide camera or focal length may have changed; read the scale again on the next step.
                    Volatile.Write(ref _pixelScale, double.NaN);
                }
                else if (name is "StartGuiding")
                {
                    await ReadPixelScaleAsync(cancellationToken).ConfigureAwait(false);
                }

                switch (name)
                {
                    case "AppState":
                        return new AppStateEvent(Volatile.Read(ref _appState));

                    case "GuideStep" or "Version":
                        // GuideStep comes through GuideCorrectionEvent with its errors; a client got Version on connect.
                        return null;

                    default:
                        if (SimpleEvent.Relayed.Contains(name))
                        {
                            return new SimpleEvent(name);
                        }
                        _logger.LogDebug("Not relaying PHD2 event {EventName}", name);
                        return null;
                }

            default:
                return null;
        }
    }

    /// <summary>
    /// TianWen reports a step's errors in arcseconds; PHD2's GuideStep carries guide-camera pixels,
    /// so divide by the scale PHD2 reports (TianWen multiplied by that same scale).
    /// </summary>
    internal static GuideStepEvent ToGuideStep(GuiderNotification.GuideStep step, double arcsecPerPixel, int frame) => new(frame, step.RaErrorArcsec / arcsecPerPixel, step.DecErrorArcsec / arcsecPerPixel)
    {
        RADuration = step.RaPulseMs is 0 ? null : (int)Math.Round(Math.Abs(step.RaPulseMs)),
        RADirection = step.RaPulseMs switch { > 0 => "West", < 0 => "East", _ => null },
        DECDuration = step.DecPulseMs is 0 ? null : (int)Math.Round(Math.Abs(step.DecPulseMs)),
        DECDirection = step.DecPulseMs switch { > 0 => "North", < 0 => "South", _ => null },
    };

    private async Task BroadcastAsync(PhdEvent @event, CancellationToken cancellationToken)
    {
        var line = Serialize(@event);
        var clients = _clients.Values.ToArray();
        var sends = new Task<bool>[clients.Length];
        for (var i = 0; i < clients.Length; i++)
        {
            sends[i] = clients[i].SendAsync(line, cancellationToken).AsTask();
        }
        // SendAsync never throws for a client's own failure; it closes that client instead, and
        // its read loop then removes it.
        await Task.WhenAll(sends).ConfigureAwait(false);
    }

    private ValueTask<bool> SendEventAsync(ClientConnection client, PhdEvent @event, CancellationToken cancellationToken)
        => client.SendAsync(Serialize(@event), cancellationToken);

    internal static byte[] Serialize(PhdEvent @event)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(@event, PhdEventJsonContext.Default.GetTypeInfo(@event.GetType())
            ?? throw new InvalidOperationException($"{@event.GetType().Name} is not registered in {nameof(PhdEventJsonContext)}"));
        var line = new byte[json.Length + 2];
        json.CopyTo(line, 0);
        line[^2] = (byte)'\r';
        line[^1] = (byte)'\n';
        return line;
    }

    private void CloseAllClients(string reason)
    {
        foreach (var client in _clients.Values)
        {
            _logger.LogInformation("Closing client {Client}: {Reason}", client, reason);
            client.Close();
        }
    }

    private static bool TryReadSettle(RpcRequest request, string name, int position, out SettleArgs settle, out RpcError error)
    {
        settle = default;
        error = RpcError.InvalidParams($"{request.Method} needs a settle object with pixels, time and timeout");
        if (!request.TryGetParam(name, position, out var element) || element.ValueKind is not JsonValueKind.Object
            || !element.TryGetProperty("pixels", out var pixels) || !pixels.TryGetDouble(out var pixelsValue)
            || !element.TryGetProperty("time", out var time) || !time.TryGetDouble(out var timeValue)
            || !element.TryGetProperty("timeout", out var timeout) || !timeout.TryGetDouble(out var timeoutValue)
            || pixelsValue <= 0 || timeValue < 0 || timeoutValue <= 0)
        {
            return false;
        }

        settle = new SettleArgs(pixelsValue, timeValue, timeoutValue);
        return true;
    }

    private static string Truncate(string line) => line.Length <= 200 ? line : string.Concat(line.AsSpan(0, 200), "...");

    private static async Task IgnoreCancellation(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private interface ISharedCommand
    {
        /// <summary>A program that asks for it is done with the guiding.</summary>
        bool SaysDone { get; }

        bool HasAsked(int program);

        void Withdraw(int program);

        void Clear();

        void Reevaluate(IReadOnlyCollection<int> programs, DateTimeOffset now, ProxyServer server);
    }

    private sealed class SharedCommand<TArgs>(string name, TimeSpan? timeout, Func<TArgs, CancellationToken, ValueTask> run) : ISharedCommand
    {
        public SharedCommandBarrier<TArgs> Barrier { get; } = new(name, timeout);

        public bool SaysDone { get; init; }

        public ValueTask RunAsync(TArgs args, CancellationToken ct) => run(args, ct);

        public bool HasAsked(int program) => Barrier.HasAsked(program);

        public void Withdraw(int program) => Barrier.Withdraw(program);

        public void Clear() => Barrier.Clear();

        public void Reevaluate(IReadOnlyCollection<int> programs, DateTimeOffset now, ProxyServer server)
        {
            if (Barrier.Reevaluate(programs, now) is { Outcome: BarrierOutcome.Fire, Args: { } args } decision)
            {
                server.FireInBackground(this, decision, args);
            }
        }
    }

    internal abstract record GuiderNotification
    {
        public sealed record StateChanged(string Name, string AppState) : GuiderNotification;
        /// <summary>How far a settle had come, or how it ended, when PHD2 said so.</summary>
        public sealed record Settle(Task<SettleProgress?> Progress) : GuiderNotification;
        /// <summary>Errors in arcseconds and signed pulses in ms (positive West, North), as TianWen reports them.</summary>
        public sealed record GuideStep(double RaErrorArcsec, double DecErrorArcsec, double RaPulseMs, double DecPulseMs) : GuiderNotification;
    }
}

internal readonly record struct SettleArgs(double Pixels, double Time, double Timeout);

internal sealed record DitherArgs(double Amount, bool RaOnly, SettleArgs Settle);
