namespace TianWen.OpenPHD2MultiScope;

/// <summary>An imaging program that shares PHD2, whatever connections it has.</summary>
internal sealed class ImagingProgram(int id, ClientProcess? process)
{
    private const int GoingOn = 0;
    private const int AskedToStop = 1;
    private const int Stopped = 2;
    private int _state = GoingOn;

    public int Id { get; } = id;

    /// <summary>Where it runs, if that is on this computer and the system tells.</summary>
    public ClientProcess? Process { get; } = process;

    /// <summary>
    /// It asked for the end of the guiding, and for nothing since that says that it goes on. Nothing waits for it then: it has
    /// no exposure running that could be ruined, and it may never ask for anything again.
    /// </summary>
    public bool IsDone => Volatile.Read(ref _state) != GoingOn;

    /// <summary>It is done, and PHD2 has stopped since: what PHD2 does now, it does for others.</summary>
    public bool SawTheEnd => Volatile.Read(ref _state) == Stopped;

    public void GoesOn() => Volatile.Write(ref _state, GoingOn);

    public void AsksToStop() => Volatile.Write(ref _state, AskedToStop);

    /// <summary>PHD2 has stopped.</summary>
    public void SeesTheEnd() => Interlocked.CompareExchange(ref _state, Stopped, AskedToStop);
}
