using NSubstitute;
using Shouldly;
using TianWen.Lib.Devices.Guider;
using TianWen.Lib.Devices.OpenPHD2;
using Xunit;

namespace TianWen.OpenPHD2MultiScope.Tests;

/// <summary>A night of two programs with one PHD2: they start together, one is done before the other, the mount flips.</summary>
public sealed class SharedGuidingTests : ProxyTest
{
    private static readonly string InProgress = FakePhd2.Error(1, "Cannot initiate guide while guide is in progress");

    [Fact]
    public async Task GuidingStartsAtOnceForAnyProgramWithAllThatItAskedFor()
    {
        Phd2.AppState = "Stopped";
        var client = Connect();
        Connect();
        const string parameters = """{"settle":{"pixels":1.5,"time":10,"timeout":60},"recalibrate":true,"roi":[100,100,400,300]}""";

        var reply = await AskAsync(client, $$"""{"method":"guide","params":{{parameters}},"id":5}""");

        reply.GetProperty("result").GetInt32().ShouldBe(0);
        Phd2.Asked.ShouldBe([$"guide {parameters}"]);
    }

    [Theory]
    [InlineData("""{"settle":{"pixels":1.5,"time":10,"timeout":60},"recalibrate":true,"roi":[1,2,3,4]}""")]
    [InlineData("""[{"pixels":1.5,"time":10,"timeout":60},true,[1,2,3,4]]""")]
    public async Task WherePhd2GuidesForOthersItIsNotCalibratedAnew(string parameters)
    {
        var client = Connect();
        var other = Connect();
        var line = $$"""{"method":"guide","params":{{parameters}},"id":5}""";

        (await AskAsync(client, line)).GetProperty("result").GetInt32().ShouldBe(0);
        Phd2.Asked.ShouldBe(["""guide {"settle":{"pixels":1.5,"time":10,"timeout":60},"roi":[1,2,3,4]}"""]);

        Server.Unregister(other);
        await AskAsync(client, line);
        Phd2.Asked[^1].ShouldBe($"guide {parameters}");
    }

    /// <summary>PHD2 takes no second start until the first has settled, and N.I.N.A. gives up a sequence whose start failed.</summary>
    [Fact]
    public async Task AProgramThatStartsWhilePhd2IsStartingForAnotherWaitsWithIt()
    {
        var first = Connect();
        var second = Connect();
        await AskAsync(first, Guide);
        Phd2.Answers["guide"] = InProgress;

        (await AskAsync(second, Guide)).GetProperty("result").GetInt32().ShouldBe(0);
    }

    /// <summary>PHD2 takes no start during a dither either, and that settles for all, too.</summary>
    [Fact]
    public async Task AProgramThatStartsDuringADitherWaitsWithIt()
    {
        var first = Connect();
        await AskAsync(first, Dither);
        var second = Connect();
        Phd2.Answers["guide"] = FakePhd2.Error(1, "Cannot initiate guide while dither is in progress");

        (await AskAsync(second, Guide)).GetProperty("result").GetInt32().ShouldBe(0);
    }

    /// <summary>
    /// After a calibration that failed, PHD2 takes no start until it is stopped. N.I.N.A. does that, and tries again. The other
    /// program does not have to agree, since PHD2 guides for nobody then.
    /// </summary>
    [Theory]
    [InlineData("Looping", "CalibrationFailed", 1)]
    [InlineData("Selected", "SettleDone", 1)]
    [InlineData("Selected", "StarSelected", 0)] // the start is under way
    [InlineData("Calibrating", "StartCalibration", 0)]
    public async Task StoppingWaitsForNobodyWherePhd2GuidesForNobody(string state, string said, int stops)
    {
        var client = Connect();
        await AskAsync(Connect(), Guide);
        Phd2Says(said);
        Phd2.AppState = state;

        (await AskAsync(client, Stop)).GetProperty("result").GetInt32().ShouldBe(0);

        await StoppedAsync(stops);
    }

    [Theory]
    [InlineData("CalibrationFailed")] // after which PHD2 says so until it is stopped
    [InlineData("SettleDone")]
    public async Task NobodyWaitsForAStartThatHasEnded(string end)
    {
        var client = Connect();
        await AskAsync(client, Guide);
        Phd2Says(end);
        Phd2.Answers["guide"] = InProgress;

        (await AskAsync(client, Guide)).GetProperty("error").GetProperty("message").GetString().ShouldNotBeNull().ShouldContain("in progress");
    }

    [Fact]
    public async Task AStartPhd2RefusesFailsWithPhd2sWords()
    {
        Phd2.Answers["guide"] = FakePhd2.Error(1, "all equipment must be connected first");
        var client = Connect();

        (await AskAsync(client, Guide)).GetProperty("error").GetProperty("message").GetString().ShouldBe("all equipment must be connected first");
    }

    /// <summary>
    /// Its night is over, so no dither can ruin an exposure of its. Waited for, it kept the other from dithering till dawn, and
    /// from the stop before a meridian flip.
    /// </summary>
    [Fact]
    public async Task AProgramThatAskedToStopIsNotWaitedForAnyMore()
    {
        var done = ConnectAsMany(NewProcess());
        var goesOn = ConnectAsMany(NewProcess());

        await done.AskAsync(Stop);
        await StoppedAsync(0);
        await goesOn.AskAsync(Dither);
        await DitheredAsync(1);

        await goesOn.AskAsync(Stop);
        await StoppedAsync(1);
        Phd2Stops();

        Phd2.AppState = "Guiding";
        await goesOn.AskAsync(Guide);
        await goesOn.AskAsync(Dither);
        await DitheredAsync(2);
        await goesOn.AskAsync(Stop);
        await StoppedAsync(2);
    }

    /// <summary>After a flip the one that comes second finds PHD2 guiding, and N.I.N.A. asks for nothing then: it only looks.</summary>
    [Fact]
    public async Task AProgramThatFindsPhd2GuidingAfterTheStopIsWaitedForAgain()
    {
        var first = ConnectAsMany(NewProcess());
        var second = ConnectAsMany(NewProcess());
        await first.AskAsync(Stop);
        await second.AskAsync(Stop);
        Phd2Stops();
        await second.AskAsync(AppState);
        await first.AskAsync(Guide);
        Phd2.AppState = "Guiding";

        await second.AskAsync(AppState);

        await first.AskAsync(Dither);
        await DitheredAsync(0);
        await first.AskAsync(Stop);
        await StoppedAsync(1);
    }

    /// <summary>N.I.N.A. asks every second whether PHD2 has stopped, for as long as the other program guides.</summary>
    [Fact]
    public async Task WaitingForTheStopIsNotGoingOn()
    {
        var done = ConnectAsMany(NewProcess());
        var goesOn = ConnectAsMany(NewProcess());

        await done.AskAsync(Stop);
        await done.AskAsync(AppState);
        await goesOn.AskAsync(Dither);
        await DitheredAsync(1);

        await goesOn.AskAsync(Stop);
        await done.AskAsync(AppState); // PHD2 ends its exposure first, and says "Guiding" until then
        Phd2Stops();
        await done.AskAsync(AppState);

        Phd2.AppState = "Guiding";
        await goesOn.AskAsync(Guide);
        await goesOn.AskAsync(Dither);
        await DitheredAsync(2);
    }

    /// <summary>N.I.N.A. has PHD2 loop to select a star, and then images on with the guiding it finds. That is not the end of anything.</summary>
    [Theory]
    [InlineData(Loop)]
    [InlineData(Pause)]
    public async Task AProgramThatAskedForLessThanAStopIsStillWaitedFor(string line)
    {
        var client = Connect();
        var other = Connect();

        await AskAsync(client, line);
        await AskAsync(other, Dither);

        await DitheredAsync(0);
    }

    /// <summary>Kept, it counted hours later, when only the other asked.</summary>
    [Theory]
    [InlineData(Dither, "GuidingStopped")]
    [InlineData(Loop, "GuidingStopped")]
    [InlineData(Pause, "GuidingStopped")]
    [InlineData(Stop, "LoopingExposuresStopped")]
    public async Task WhatWasAskedForBeforePhd2StoppedIsForgotten(string line, string end)
    {
        Guider.LoopAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(true);
        var client = Connect();
        var other = Connect();
        await AskAsync(client, line);

        Phd2Says(end); // somebody stopped it at its window
        await AskAsync(client, AppState); // and started it again
        await AskAsync(other, line);

        await DitheredAsync(0);
        await StoppedAsync(0);
        await Guider.DidNotReceiveWithAnyArgs().LoopAsync(default, Arg.Any<CancellationToken>());
        await Guider.DidNotReceiveWithAnyArgs().PauseAsync(Arg.Any<CancellationToken>());
    }

    /// <summary>N.I.N.A. does that to change PHD2's profile, and finds the equipment connected afterwards, since the other uses it.</summary>
    [Fact]
    public async Task AProgramThatAskedToDisconnectAndFindsPhd2GuidingIsWaitedForAgain()
    {
        Phd2.AppState = "Stopped";
        var changesProfile = Connect();
        var other = Connect();
        await AskAsync(changesProfile, DisconnectEquipment);
        await AskAsync(other, Guide);
        Phd2.AppState = "Guiding";

        await AskAsync(changesProfile, AppState);
        await AskAsync(other, Dither);

        await DitheredAsync(0);
        await Guider.DidNotReceiveWithAnyArgs().DisconnectEquipmentAsync(Arg.Any<CancellationToken>());
    }

    /// <summary>One that is done where PHD2 stands still, or loops, is not waited for either, and there may be nobody else to ask again.</summary>
    [Theory]
    [InlineData("Stopped")]
    [InlineData("Looping")]
    public async Task WhatWaitedOnlyForAProgramThatIsDoneHappens(string state)
    {
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Guider.DisconnectEquipmentAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            disconnected.SetResult();
            return ValueTask.CompletedTask;
        });
        Phd2.AppState = "Stopped";
        var one = Connect();
        var other = Connect();
        await AskAsync(one, DisconnectEquipment);
        disconnected.Task.IsCompleted.ShouldBeFalse();

        Phd2.AppState = state;
        await AskAsync(other, Stop);

        await disconnected.Task.WaitAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task AProgramThatStopsAndDisconnectsAsksForBoth()
    {
        var one = Connect();
        var other = Connect();
        await AskAsync(one, Stop);
        await AskAsync(one, DisconnectEquipment);

        await AskAsync(other, Stop);
        await StoppedAsync(1);
        await Guider.DidNotReceiveWithAnyArgs().DisconnectEquipmentAsync(Arg.Any<CancellationToken>());

        await AskAsync(other, DisconnectEquipment);
        await Guider.Received(1).DisconnectEquipmentAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ADitherThatWaitsOnlyForAProgramThatIsDoneHappens()
    {
        var dithered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Guider.DitherAsync(default, default, default, default, default, Arg.Any<CancellationToken>()).ReturnsForAnyArgs(_ =>
        {
            dithered.SetResult();
            return ValueTask.CompletedTask;
        });
        var done = Connect();
        var goesOn = Connect();

        await AskAsync(goesOn, Dither);
        dithered.Task.IsCompleted.ShouldBeFalse();
        await AskAsync(done, Stop);

        await dithered.Task.WaitAsync(TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(Guide)]
    [InlineData(Dither)]
    [InlineData(Loop)]
    [InlineData(ConnectEquipment)]
    [InlineData("""{"method":"set_paused","params":[false],"id":1}""")]
    public async Task AProgramThatGoesOnAfterAllNoLongerAsksToStop(string goesOn)
    {
        var changesItsMind = Connect();
        var other = Connect();

        await AskAsync(changesItsMind, Stop);
        await AskAsync(changesItsMind, goesOn);
        await AskAsync(other, Stop);

        await StoppedAsync(0);
    }

    [Fact]
    public async Task AProgramThatStartsAnewNoLongerWaitsForItsDither()
    {
        var one = Connect();
        var other = Connect();

        await AskAsync(one, Dither);
        await AskAsync(one, Guide);
        await AskAsync(other, Dither);

        await DitheredAsync(0);
    }

    /// <summary>
    /// N.I.N.A. has PHD2 loop after a meridian flip, to select a star, when both programs have stopped the guiding. The second
    /// one can find a star selected by the first.
    /// </summary>
    [Theory]
    [InlineData("Stopped", "LoopingExposuresStopped", 1)]
    [InlineData("Looping", "LoopingExposures", 1)]
    [InlineData("Selected", "StarSelected", 1)]
    [InlineData("Selected", "SettleBegin", 0)] // a start is under way
    [InlineData("Guiding", "GuideStep", 0)]
    public async Task LoopingWaitsForNobodyWherePhd2GuidesForNobody(string state, string said, int loops)
    {
        Phd2Says(said);
        Phd2.AppState = state;
        Guider.LoopAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(true);
        var client = Connect();
        Connect();

        (await AskAsync(client, Loop)).GetProperty("result").GetInt32().ShouldBe(0);

        await Guider.Received(loops).LoopAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    /// <summary>Remembered, it would end the guiding of the next program that stops hours later, or of this one.</summary>
    [Fact]
    public async Task AStopWherePhd2StandsStillIsDoneAndNotRemembered()
    {
        Phd2.AppState = "Stopped";
        var one = Connect();
        var other = Connect();
        (await AskAsync(one, Stop)).GetProperty("result").GetInt32().ShouldBe(0);

        Phd2.AppState = "Guiding";
        await AskAsync(one, AppState);
        await AskAsync(other, Stop);

        await StoppedAsync(0);
    }

    /// <summary>The driver notices that only with a request of its own, and the queries go past it.</summary>
    [Fact]
    public async Task APhd2ThatHangsIsGivenUp()
    {
        Phd2.Fails = new TimeoutException("PHD2 did not answer 'get_exposure' within 30 s");
        var client = Connect();

        var reply = await AskAsync(client, """{"method":"get_exposure","id":1}""");

        reply.GetProperty("error").GetProperty("message").GetString().ShouldBe(Phd2.Fails.Message);
        await Guider.Received(1).DisconnectAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task APhd2ThatIsGoneIsNotAsked()
    {
        var client = Connect();
        Guider.Connected.Returns(false);

        (await AskAsync(client, """{"method":"get_exposure","id":1}""")).TryGetProperty("error", out _).ShouldBeTrue();

        Phd2.Asked.ShouldBeEmpty();
    }

    /// <summary>Somebody can start the guiding at PHD2's window. The driver has no scale to tell a step's errors with then.</summary>
    [Fact]
    public async Task PixelScaleIsReadWhenGuidingStarts()
    {
        Phd2Says("StartGuiding");

        Server.Notifications.TryRead(out var notification).ShouldBeTrue();
        (await Server.ToEventAsync(notification.ShouldNotBeNull(), TestContext.Current.CancellationToken)).ShouldBeOfType<SimpleEvent>();

        await Guider.Received(1).PixelScaleAsync(Arg.Any<CancellationToken>());
    }

    /// <summary>As PHD2 does at the end of its guiding, whoever asked for that.</summary>
    private void Phd2Stops()
    {
        Phd2.AppState = "Stopped";
        Phd2Says("GuidingStopped");
        Phd2Says("LoopingExposuresStopped");
    }

    private void Phd2Says(string name) => Guider.GuiderStateChangedEvent += Raise.EventWith(Guider,
        new GuiderStateChangedEventArgs(new OpenPHD2GuiderDevice(new Uri("Guider://OpenPHD2GuiderDevice/localhost/1")), name, "Unknown"));
}
