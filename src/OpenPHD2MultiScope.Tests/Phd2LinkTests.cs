using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TianWen.Lib.Devices.Guider;
using Xunit;

namespace TianWen.OpenPHD2MultiScope.Tests;

public sealed class Phd2LinkTests
{
    private const string Greeting = """
        {"Event":"Version","PHDVersion":"2.6.14"}
        {"Event":"AppState","State":"Guiding"}
        """;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheAnswerIsWhatIsNoEvent()
    {
        using var phd2 = new Connection("""
            {"Event":"GuideStep","Frame":7}

            {"jsonrpc":"2.0","result":["algorithmName"],"id":1}
            {"jsonrpc":"2.0","result":["another"],"id":2}
            """);
        using var parameters = JsonDocument.Parse("""["ra"]""");

        var answer = await Ask(phd2, "get_algo_param_names", parameters.RootElement);

        answer.GetProperty("result")[0].GetString().ShouldBe("algorithmName");
        phd2.WasAsked.ShouldBe("""{"method":"get_algo_param_names","params":["ra"],"id":1}""" + "\r\n");
        phd2.IsClosed.ShouldBeTrue();
    }

    [Fact]
    public async Task AnErrorIsAnAnswerToo()
    {
        using var phd2 = new Connection("""{"jsonrpc":"2.0","error":{"code":1,"message":"could not find star"},"id":1}""");

        var answer = await Ask(phd2, "find_star");

        answer.GetProperty("error").GetProperty("message").GetString().ShouldBe("could not find star");
        phd2.WasAsked.ShouldBe("""{"method":"find_star","id":1}""" + "\r\n");
    }

    [Theory]
    [InlineData("")]
    [InlineData("what is this")]
    public async Task APhd2ThatLeavesOrTalksNonsenseIsAnError(string says)
    {
        using var phd2 = new Connection(says);

        (await Should.ThrowAsync<GuiderException>(Ask(phd2, "get_exposure"))).Message.ShouldContain("get_exposure");
        phd2.IsClosed.ShouldBeTrue();
    }

    [Fact]
    public async Task NoPhd2IsAnError()
    {
        var link = new Phd2Link(_ => throw new SocketException((int)SocketError.ConnectionRefused), new FakeTimeProvider());

        await Should.ThrowAsync<GuiderException>(link.AskAsync("get_exposure", null, Token));
    }

    [Fact]
    public async Task APhd2ThatSaysNothingIsNotWaitedForForEver()
    {
        var clock = new FakeTimeProvider();
        using var phd2 = new Connection("", hangs: true);

        var asked = Ask(phd2, "get_exposure", clock: clock);
        clock.Advance(Phd2Link.ReplyTimeout - TimeSpan.FromSeconds(1));
        asked.IsCompleted.ShouldBeFalse();
        clock.Advance(TimeSpan.FromSeconds(1));

        await Should.ThrowAsync<TimeoutException>(asked);
        phd2.IsClosed.ShouldBeTrue();
    }

    private static Task<JsonElement> Ask(Connection phd2, string method, JsonElement? parameters = null, TimeProvider? clock = null)
        => new Phd2Link(_ => ValueTask.FromResult<Stream>(phd2), clock ?? new FakeTimeProvider()).AskAsync(method, parameters, Token);

    /// <summary>A connection to a PHD2 that greets, says those lines, and then closes it, or says nothing more.</summary>
    private sealed class Connection(string says, bool hangs = false) : MemoryStream(Encoding.UTF8.GetBytes($"{Greeting}\r\n{says}\r\n"))
    {
        private readonly MemoryStream _asked = new();

        public string WasAsked => Encoding.UTF8.GetString(_asked.ToArray());

        public bool IsClosed { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await base.ReadAsync(buffer, cancellationToken);
            if (read == 0 && hangs)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            return read;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => _asked.WriteAsync(buffer, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            IsClosed = true;
            base.Dispose(disposing);
        }
    }
}
