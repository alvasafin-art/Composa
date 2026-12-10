#if CANVAS_PERFORMANCE
using System.Runtime.InteropServices;

namespace Composa.App.Tests;

// Keep requested 1/3/8 ms input and polling intervals meaningful on Windows.
// The same driver and clock setting run against all saved product builds.
internal sealed class CanvasPerformanceClock : IDisposable
{
    private readonly bool requested = OperatingSystem.IsWindows() && timeBeginPeriod(1) == 0;
    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint period);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint period);
    public void Dispose() { if (requested) timeEndPeriod(1); }
}
#endif
