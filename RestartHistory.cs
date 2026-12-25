using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Sparx.GpuMonitor;

/// <summary>
/// The most recent automatic restarts, read from the existing app logs
/// (app-001.log + app.log) and the restart marker. No extra storage, so
/// restarts made by earlier versions are listed too.
/// </summary>
public static class RestartHistory
{
    public const int MaxEntries = 10;

    // Not anchored: a forced restart can leave NUL bytes in front of a log line.
    private static readonly Regex Entry = new(
        @"\[(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3})\] AUTO-RESTART(: restarting Windows now| failed:)",
        RegexOptions.CultureInvariant);

    /// <summary>Newest first. Never throws; unreadable files are skipped.</summary>
    public static IReadOnlyList<DateTimeOffset> Load(string logDirectory, DateTimeOffset? marker)
    {
        var lines = new List<string>();
        foreach (string name in new[] { "app-001.log", "app.log" }) // oldest first
        {
            try
            {
                using var stream = new FileStream(Path.Combine(logDirectory, name),
                    FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                while (reader.ReadLine() is string line) lines.Add(line);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // missing or unreadable: use what the other file has
            }
        }

        return Parse(lines, marker);
    }

    /// <param name="lines">Log lines, oldest first.</param>
    /// <param name="marker">Persisted last restart; covers a log line lost in the forced restart.</param>
    public static IReadOnlyList<DateTimeOffset> Parse(IEnumerable<string> lines, DateTimeOffset? marker)
    {
        var restarts = new List<DateTimeOffset>();
        bool markerLogged = false;
        foreach (string line in lines)
        {
            Match m = Entry.Match(line);
            if (!m.Success || !DateTime.TryParseExact(m.Groups[1].Value, "yyyy-MM-dd HH:mm:ss.fff",
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out DateTime local))
                continue;

            if (m.Groups[2].Value.StartsWith(':'))
            {
                var time = new DateTimeOffset(local);
                restarts.Add(time);
                if (marker is DateTimeOffset t && (time - t).Duration() < TimeSpan.FromSeconds(10)) markerLogged = true;
            }
            else if (restarts.Count > 0)
            {
                restarts.RemoveAt(restarts.Count - 1); // Windows refused it: no restart happened
            }
        }

        if (marker is DateTimeOffset last && !markerLogged) restarts.Add(last);
        return restarts.OrderByDescending(t => t).Take(MaxEntries).ToList();
    }
}
