using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using TianWen.Lib.Devices.Guider;
using Xunit;

namespace TianWen.OpenPHD2MultiScope.Tests;

/// <summary>A server with a substitute for the driver and a scripted PHD2, and imaging programs that connect to it.</summary>
public abstract class ProxyTest
{
    internal const string Dither = """{"method":"dither","params":{"amount":5,"raOnly":false,"settle":{"pixels":1.5,"time":10,"timeout":60}},"id":1}""";
    internal const string Stop = """{"method":"stop_capture","id":1}""";
    internal const string Loop = """{"method":"loop","id":1}""";
    internal const string Pause = """{"method":"set_paused","params":[true],"id":1}""";
    internal const string DisconnectEquipment = """{"method":"set_connected","params":[false],"id":1}""";
    internal const string ConnectEquipment = """{"method":"set_connected","params":[true],"id":1}""";
    internal const string AppState = """{"method":"get_app_state","id":1}""";
    internal const string Guide = """{"method":"guide","params":{"settle":{"pixels":1.5,"time":10,"timeout":60},"recalibrate":false},"id":1}""";

    private readonly Dictionary<IPEndPoint, int?> _processes = [];
    private int _nextId;

    protected ProxyTest()
    {
        Guider.Connected.Returns(true);
        var options = new ProxyOptions("localhost", 1, IPAddress.Loopback, 0, null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1));
        Server = new ProxyServer(Guider, Phd2, options, NullLogger.Instance, TimeProvider.System, (client, _) => _processes[client]);
    }

    internal IGuider Guider { get; } = Substitute.For<IGuider>();

    internal FakePhd2 Phd2 { get; } = new();

    internal ProxyServer Server { get; }

    /// <summary>Connects an imaging program that has one connection, and asks over it.</summary>
    internal ClientConnection Connect() => Connect(NewProcess());

    /// <param name="process">None where it is on another computer.</param>
    internal ClientConnection Connect(int? process)
    {
        var port = Interlocked.Increment(ref _nextId);
        var client = new ClientConnection(port, Stream.Null, new IPEndPoint(process is null ? IPAddress.Parse("192.0.2.7") : IPAddress.Loopback, port),
            new IPEndPoint(IPAddress.Loopback, 4410), TimeSpan.FromSeconds(5), NullLogger.Instance);
        _processes[client.RemoteEndPoint.ShouldNotBeNull()] = process;
        Server.Register(client);
        return client;
    }

    /// <summary>Connects an imaging program that listens on one connection, and asks on others.</summary>
    internal ManyConnections ConnectAsMany(int? process) => new(this, process);

    internal int NewProcess() => 1_000_000_000 + Interlocked.Increment(ref _nextId);

    internal async Task<JsonElement> AskAsync(ClientConnection client, string line)
    {
        var reply = (await Server.HandleLineAsync(client, line, TestContext.Current.CancellationToken)).ShouldNotBeNull();
        var text = Encoding.UTF8.GetString(reply);
        text.ShouldEndWith("\r\n");
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }

    internal async Task DitheredAsync(int times) => await Guider.Received(times).DitherAsync(5, 1.5, 10, 60, false, Arg.Any<CancellationToken>());

    internal async Task StoppedAsync(int times) => await Guider.Received(times).StopCaptureAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());

    /// <summary>A program as N.I.N.A. is up to 3.2: every request goes over a connection of its own, which it then closes.</summary>
    internal sealed class ManyConnections(ProxyTest test, int? process)
    {
        private readonly ClientConnection _listener = test.Connect(process);

        public async Task<JsonElement> AskAsync(string line)
        {
            var connection = test.Connect(process);
            var reply = await test.AskAsync(connection, line);
            test.Server.Unregister(connection);
            return reply;
        }

        public void Leave() => test.Server.Unregister(_listener);
    }
}

/// <summary>Answers from <see cref="Answers"/>, and remembers what it was asked.</summary>
internal sealed class FakePhd2 : IPhd2
{
    /// <summary>What it says to a method: the result or the error, as JSON properties.</summary>
    public Dictionary<string, string> Answers { get; } = new() { ["get_app_state"] = Result("\"Guiding\"") };

    public List<string> Asked { get; } = [];

    public Exception? Fails { get; set; }

    public string AppState
    {
        set => Answers["get_app_state"] = Result($"\"{value}\"");
    }

    public static string Result(string json) => $"\"result\":{json}";

    public static string Error(int code, string message) => $$"""
        "error":{"code":{{code}},"message":"{{message}}"}
        """;

    public Task<JsonElement> AskAsync(string method, JsonElement? parameters, CancellationToken cancellationToken)
    {
        if (method is not "get_app_state")
        {
            Asked.Add($"{method} {parameters?.GetRawText()}".TrimEnd());
        }
        if (Fails is { } failure)
        {
            return Task.FromException<JsonElement>(failure);
        }
        using var answer = JsonDocument.Parse($$"""{"jsonrpc":"2.0",{{Answers.GetValueOrDefault(method, Result("0"))}},"id":1}""");
        return Task.FromResult(answer.RootElement.Clone());
    }
}
