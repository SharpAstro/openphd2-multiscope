using NSubstitute;
using Shouldly;
using TianWen.Lib.Devices.Guider;
using Xunit;

namespace TianWen.OpenPHD2MultiScope.Tests;

/// <summary>
/// It is programs that share PHD2, whatever connections they have. N.I.N.A. up to 3.2 listens on one and opens another for
/// every request: counted by connection, its dither waited for its own listener, and was forgotten with the request's end.
/// </summary>
public sealed class ProgramTests : ProxyTest
{
    [Fact]
    public async Task AProgramAloneDithersAtOnceHoweverManyConnectionsItHas()
    {
        var nina = ConnectAsMany(NewProcess());

        (await nina.AskAsync(Dither)).GetProperty("result").GetInt32().ShouldBe(0);

        await DitheredAsync(1);
    }

    [Fact]
    public async Task ADitherWaitsForTheOtherProgramNotForTheOtherConnections()
    {
        var one = ConnectAsMany(NewProcess());
        var other = ConnectAsMany(NewProcess());

        await one.AskAsync(Dither);
        await DitheredAsync(0);

        await other.AskAsync(Dither);
        await DitheredAsync(1);
    }

    /// <summary>N.I.N.A. does that when its own patience with the first dither has ended, one exposure later.</summary>
    [Fact]
    public async Task AProgramThatAsksAgainIsStillOne()
    {
        var one = ConnectAsMany(NewProcess());
        var other = ConnectAsMany(NewProcess());

        await one.AskAsync(Dither);
        await one.AskAsync(Dither);
        await DitheredAsync(0);

        await other.AskAsync(Dither);
        await DitheredAsync(1);
    }

    [Fact]
    public async Task AProgramWithOneConnectionAndOneWithManyShare()
    {
        var one = Connect();
        var other = ConnectAsMany(NewProcess());

        await other.AskAsync(Dither);
        await DitheredAsync(0);

        await AskAsync(one, Dither);
        await DitheredAsync(1);
    }

    [Fact]
    public async Task AProgramIsWaitedForUntilItsLastConnectionEnds()
    {
        var dithered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Guider.DitherAsync(default, default, default, default, default, Arg.Any<CancellationToken>()).ReturnsForAnyArgs(_ =>
        {
            dithered.SetResult();
            return ValueTask.CompletedTask;
        });
        var one = ConnectAsMany(NewProcess());
        var other = ConnectAsMany(NewProcess());
        await other.AskAsync("""{"method":"get_exposure","id":1}""");

        await one.AskAsync(Dither);
        dithered.Task.IsCompleted.ShouldBeFalse();
        other.Leave();

        await dithered.Task.WaitAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>There the process cannot be told, but one connection from there only listens.</summary>
    [Fact]
    public async Task AProgramOnAnotherComputerIsKnownByTheConnectionItListensOn()
    {
        var there = ConnectAsMany(process: null);
        var here = ConnectAsMany(NewProcess());

        await here.AskAsync(Dither);
        await here.AskAsync(Dither);
        await DitheredAsync(0);

        await there.AskAsync(Dither);
        await DitheredAsync(1);
    }

    /// <summary>The connection it asks over is not one more program to wait for: then PHD2's answer would come too late for it.</summary>
    [Fact]
    public async Task AProgramOnAnotherComputerHearsThatPhd2RefusedItsDither()
    {
        Guider.DitherAsync(default, default, default, default, default, Arg.Any<CancellationToken>())
            .ReturnsForAnyArgs(ValueTask.FromException(new GuiderException("not guiding")));
        var there = ConnectAsMany(process: null);

        (await there.AskAsync(Dither)).GetProperty("error").GetProperty("message").GetString().ShouldBe("not guiding");
    }

    [Fact]
    public async Task AProgramAloneOnAnotherComputerGetsItsCalibration()
    {
        Phd2.AppState = "Paused";
        const string parameters = """{"settle":{"pixels":1.5,"time":10,"timeout":60},"recalibrate":true}""";

        await ConnectAsMany(process: null).AskAsync($$"""{"method":"guide","params":{{parameters}},"id":5}""");

        Phd2.Asked.ShouldBe([$"guide {parameters}"]);
    }

    [Fact]
    public async Task ProgramsWithOneConnectionEachOnAnotherComputerAreTwo()
    {
        var one = await OpenRemoteAsync();
        var other = await OpenRemoteAsync();

        await AskAsync(one, Dither);
        await AskAsync(one, Dither);
        await DitheredAsync(0);

        await AskAsync(other, Dither);
        await DitheredAsync(1);

        // Each has asked for something before it dithers, as every program does that has a single connection.
        async Task<ClientConnection> OpenRemoteAsync()
        {
            var client = Connect(process: null);
            await AskAsync(client, """{"method":"get_exposure","id":1}""");
            return client;
        }
    }

    /// <summary>They look the same from here. Better no dither, and a warning that says what to do, than one in an exposure.</summary>
    [Fact]
    public async Task ProgramsThatCannotBeToldApartNeverDitherForEachOther()
    {
        var one = ConnectAsMany(process: null);
        ConnectAsMany(process: null);

        await one.AskAsync(Dither);
        await one.AskAsync(Dither);

        await DitheredAsync(0);
    }
}
