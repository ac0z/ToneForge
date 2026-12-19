namespace ToneForge.Audio;

internal readonly record struct CaptureStopFailure(int HResult, string Description);

/// <summary>Never lets an IAudioClient.Stop cleanup failure replace the original capture exception.</summary>
internal static class CaptureStopGuard
{
    internal static CaptureStopFailure? TryStop(Func<int> stop)
    {
        try
        {
            int hr = stop();
            return hr < 0 ? new CaptureStopFailure(hr, $"IAudioClient.Stop returned 0x{hr:X8}") : null;
        }
        catch (Exception exception)
        {
            return new CaptureStopFailure(exception.HResult,
                $"IAudioClient.Stop threw {exception.GetType().Name}: {exception.Message}");
        }
    }
}
