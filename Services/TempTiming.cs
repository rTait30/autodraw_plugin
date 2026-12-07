using System.Diagnostics;
using System.Text;

namespace autodraw_plugin.Services;

/// <summary>
/// Where a command's time goes: laps since the last, written out at the end.
/// Kept for measuring - the ADSTEP commands always write theirs; a loaded
/// job's lay-in writes its own when ADOPTIONS Timing is on. A lap costs
/// nothing much, so they stay in whether or not anything is written.
/// </summary>
public static class TempTiming
{
    private static readonly Stopwatch Clock = new Stopwatch();
    private static readonly StringBuilder Laps = new StringBuilder();
    private static long _last;
    private static int _muted;

    public static void Start()
    {
        Laps.Clear();
        Clock.Restart();
        _last = 0;
        _muted = 0;
    }

    public static void Lap(string what)
    {
        if (_muted > 0) return;
        long now = Clock.ElapsedMilliseconds;
        Laps.Append($"\n  {what,-34} {now - _last,6} ms");
        _last = now;
    }

    /// <summary>
    /// Laps inside something done many times are dropped until Unmute; the
    /// next lap after it takes the whole stretch.
    /// </summary>
    public static void Mute() => _muted++;

    public static void Unmute() => _muted = System.Math.Max(0, _muted - 1);

    /// <summary>Drop the time since the last lap - a prompt the user sat on.</summary>
    public static void Skip() => _last = Clock.ElapsedMilliseconds;

    public static string Report() => "\n[timing]" + Laps + $"\n  {"(wall clock incl. prompts)",-34} {Clock.ElapsedMilliseconds,6} ms";
}
