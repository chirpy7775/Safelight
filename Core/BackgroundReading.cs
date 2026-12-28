namespace Safelight.Core;

/// <summary>Work with thousands of files that nobody waits for, like reading their dates. It stops while a photo or a video is open:
/// then the disk is only for that.</summary>
public static class BackgroundReading
{
    static readonly ManualResetEventSlim Allowed = new(true);

    public static bool Paused
    {
        set
        {
            if (value)
                Allowed.Reset();
            else
                Allowed.Set();
        }
    }

    /// <summary>To be called before each file.</summary>
    public static void Wait(CancellationToken ct) => Allowed.Wait(ct);
}
