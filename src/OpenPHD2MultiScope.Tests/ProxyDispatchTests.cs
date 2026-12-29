using NSubstitute;
using Shouldly;
using TianWen.Lib.Devices.Guider;
using TianWen.Lib.Devices.OpenPHD2;
using Xunit;

namespace TianWen.OpenPHD2MultiScope.Tests;

public sealed class ProxyDispatchTests : ProxyTest
{
    [Fact]
    public async Task EveryRequestGetsAReplyWithItsId()
    {
        var client = Connect();

        var reply = await AskAsync(client, """{"method":"get_app_state","id":42}""");

        reply.GetProperty("id").GetInt32().ShouldBe(42);
        reply.GetProperty("result").GetString().ShouldBe("Guiding");
    }

    /// <summary>
    /// The proxy used to answer from what the driver knows: equipment that is always connected, and profiles with numbers of its
    /// own, where N.I.N.A. remembers PHD2's.
    /// </summary>
    [Theory]
    [InlineData("get_connected", "\"result\":false")]
    [InlineData("get_profiles", """
        "result":[{"id":1,"name":"Main"},{"id":4,"name":"Off axis","selected":true}]
        """)]
    [InlineData("get_lock_position", "\"result\":[320.55,240.125]")]
    [InlineData("get_pixel_scale", "\"result\":null")]
    [InlineData("get_camera_frame_size", """
        "error":{"code":1,"message":"camera not connected"}
        """)]
    [InlineData("get_something_of_a_later_phd2", """
        "error":{"code":-32601,"message":"method not found"}
        """)]
    public async Task AQueryGetsPhd2sOwnAnswer(string method, string answer)
    {
        Phd2.Answers[method] = answer;
        var client = Connect();

        var reply = await AskAsync(client, $$"""{"method":"{{method}}","id":"a"}""");

        reply.GetRawText().ShouldBe($$"""{"jsonrpc":"2.0",{{answer.Trim()}},"id":"a"}""");
    }

    [Fact]
    public async Task AQueryKeepsItsParameters()
    {
        var client = Connect();

        await AskAsync(client, """{"method":"get_algo_param","params":["ra","minMove"],"id":4}""");

        Phd2.Asked.ShouldBe(["""get_algo_param ["ra","minMove"]"""]);
    }

    /// <summary>N.I.N.A. uses both, and PHD2 refuses them itself where they would disturb the others.</summary>
    [Theory]
    [InlineData("""{"method":"find_star","params":{"roi":[10,20,30,40]},"id":1}""", """find_star {"roi":[10,20,30,40]}""")]
    [InlineData("""{"method":"set_profile","params":[4],"id":1}""", "set_profile [4]")]
    public async Task WhatPhd2RefusesItselfWhereItWouldDisturbIsPassedOn(string line, string asked)
    {
        var client = Connect();
        Connect();

        (await AskAsync(client, line)).GetProperty("result").GetInt32().ShouldBe(0);

        Phd2.Asked.ShouldBe([asked]);
    }

    [Fact]
    public async Task AnUnsupportedMethodIsAnErrorNotSilence()
    {
        var client = Connect();

        var reply = await AskAsync(client, """{"method":"set_lock_position","params":[1,2],"id":3}""");

        reply.GetProperty("error").GetProperty("code").GetInt32().ShouldBe(-32601);
        reply.GetProperty("id").GetInt32().ShouldBe(3);
        Phd2.Asked.ShouldBeEmpty();
    }

    [Fact]
    public async Task AMalformedLineIsAnErrorAndTheClientStaysUsable()
    {
        var client = Connect();

        (await AskAsync(client, "{not json")).GetProperty("error").GetProperty("code").GetInt32().ShouldBe(-32700);
        (await AskAsync(client, """{"method":"get_exposure","id":2}""")).GetProperty("result").GetInt32().ShouldBe(0);
    }

    [Fact]
    public async Task ANotificationGetsNoReply()
    {
        var client = Connect();

        (await Server.HandleLineAsync(client, """{"method":"stop_capture"}""", TestContext.Current.CancellationToken)).ShouldBeNull();
    }

    [Fact]
    public async Task DitherWaitsForEveryConnectedClientThenDithersOnce()
    {
        var first = Connect();
        var second = Connect();

        (await AskAsync(first, Dither)).GetProperty("result").GetInt32().ShouldBe(0);
        await Guider.DidNotReceiveWithAnyArgs().DitherAsync(default, default, default, default, default, Arg.Any<CancellationToken>());

        (await AskAsync(second, Dither)).GetProperty("result").GetInt32().ShouldBe(0);
        await Guider.Received(1).DitherAsync(5, 1.5, 10, 60, false, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ADitherPhd2RefusesIsReportedToTheClientThatCompletedTheRound()
    {
        Guider.DitherAsync(default, default, default, default, default, Arg.Any<CancellationToken>())
            .ReturnsForAnyArgs(ValueTask.FromException(new GuiderException("not guiding")));
        var client = Connect();

        var reply = await AskAsync(client, Dither);

        reply.GetProperty("error").GetProperty("message").GetString().ShouldBe("not guiding");
    }

    [Fact]
    public async Task OneClientStoppingDoesNotStopGuidingForTheOthers()
    {
        var first = Connect();
        var second = Connect();

        await AskAsync(first, """{"method":"stop_capture","id":1}""");

        await Guider.DidNotReceiveWithAnyArgs().StopCaptureAsync(default, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EverySettleIsReportedWithItsOwnEndHoweverLateItIsRelayed()
    {
        // As the driver does: it knows only the newest settle, and hands out the end of one once.
        SettleProgress? newest = null;
        var phd2 = new OpenPHD2GuiderDevice(new Uri("Guider://OpenPHD2GuiderDevice/localhost/1"));
        Guider.GetSettleProgressAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            var progress = newest;
            newest = progress is { Done: true } ? null : progress;
            return new ValueTask<SettleProgress?>(progress);
        });
        void Phd2Says(string name, SettleProgress progress)
        {
            newest = progress;
            Guider.GuiderStateChangedEvent += Raise.EventWith(Guider, new GuiderStateChangedEventArgs(phd2, name, "Unknown"));
        }

        Phd2Says("Settling", Step(distance: 4));
        Phd2Says("SettleDone", End(status: 1, "timed out"));
        Phd2Says("Settling", Step(distance: 2));
        Phd2Says("SettleDone", End(status: 0, null));

        // Only now does the queue move on.
        (await RelayNextAsync()).ShouldBeOfType<SettlingEvent>().Distance.ShouldBe(4);
        var first = (await RelayNextAsync()).ShouldBeOfType<SettleDoneEvent>();
        (first.Status, first.Error).ShouldBe((1, "timed out"));
        (await RelayNextAsync()).ShouldBeOfType<SettlingEvent>().Distance.ShouldBe(2);
        var second = (await RelayNextAsync()).ShouldBeOfType<SettleDoneEvent>();
        (second.Status, second.Error).ShouldBe((0, null));

        static SettleProgress Step(double distance) => SettleProgress.Of(done: false, distance, 1.5, 1, 10, status: 0, error: null, starLocked: true);
        static SettleProgress End(int status, string? error) => SettleProgress.Of(done: true, 0, 0, 0, 0, status, error, starLocked: false);
    }

    [Theory]
    [InlineData("""{"method":"dither","params":{"amount":5},"id":1}""")]
    [InlineData("""{"method":"dither","params":{"amount":-1,"settle":{"pixels":1.5,"time":10,"timeout":60}},"id":1}""")]
    [InlineData("""{"method":"set_paused","params":["yes"],"id":1}""")]
    [InlineData("""{"method":"set_connected","id":1}""")]
    public async Task BadParamsAreAnInvalidParamsError(string line)
    {
        var client = Connect();

        (await AskAsync(client, line)).GetProperty("error").GetProperty("code").GetInt32().ShouldBe(-32602);
    }

    /// <summary>Takes the next thing the driver said off the queue, as the server does, and gives what the clients get of it.</summary>
    private async Task<PhdEvent?> RelayNextAsync()
    {
        Server.Notifications.TryRead(out var notification).ShouldBeTrue();
        return await Server.ToEventAsync(notification.ShouldNotBeNull(), TestContext.Current.CancellationToken);
    }
}
