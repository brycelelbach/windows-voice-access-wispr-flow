using System;
using System.Globalization;
using System.IO;
using System.Threading;

internal static class ShortcutTraceLogTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static string Read(string path)
    {
        using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new StreamReader(file)) return reader.ReadToEnd();
    }

    private static bool Contains(string path, string text)
    {
        try { return Read(path).Contains(text); }
        catch (IOException) { return false; }
    }

    private static void Persistence(string directory, string current)
    {
        var log = new ShortcutTraceLog(directory);
        using (log)
        {
            log.Record(31, "lookup.begin");
            Check(SpinWait.SpinUntil(delegate { return Contains(current, "pid=31 lookup.begin\n"); }, 5000),
                "The trace must become readable while its writer is running.");
            log.Record(30, "lookup.end");
        }
        log.Record(32, "after-dispose");
        using (var reopened = new ShortcutTraceLog(directory))
        {
            reopened.Record(33, "session");
            foreach (string invalid in new[] { null, "x\ninjected", "x\tbad", "x\u2028bad", new String('x', 1025) })
                reopened.Record(33, invalid);
        }
        string[] lines = File.ReadAllLines(current);
        Check(lines.Length == 8 && lines[0].EndsWith(" pid=31 lookup.begin") &&
            lines[1].EndsWith(" pid=30 lookup.end") && lines[2].EndsWith(" pid=33 session"),
            "Events must survive restart in receipt order.");
        foreach (string line in lines)
        {
            DateTime timestamp;
            Check(DateTime.TryParseExact(line.Substring(0, line.IndexOf(' ')), "O", CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out timestamp) && timestamp.Kind == DateTimeKind.Utc, "UTC timestamp");
        }
        for (int i = 3; i < lines.Length; i++) Check(lines[i].EndsWith(" pid=33 trace.invalid-event"), "Invalid record escaped.");
    }

    private static void NearLimit(string path, byte marker)
    {
        using (var file = new FileStream(path, FileMode.Create, FileAccess.Write))
        {
            file.WriteByte(marker);
            file.SetLength(2 * 1024 * 1024 - 1);
        }
    }

    private static void Rotation(string directory, string current, string previous)
    {
        foreach (byte marker in new byte[] { 65, 66 })
        {
            NearLimit(current, marker);
            using (var log = new ShortcutTraceLog(directory)) log.Record(43, "rotate");
            using (var old = File.OpenRead(previous))
                Check(old.Length == 2 * 1024 * 1024 - 1 && old.ReadByte() == marker, "Incorrect previous generation");
            Check(new FileInfo(current).Length < 1024 && Read(current).EndsWith("pid=43 rotate\n"), "Missing fresh generation");
        }
        Check(Directory.GetFiles(directory).Length == 2, "Rotation left extra generations");
    }

    private static void Backpressure(string directory, string current)
    {
        const int total = 4096;
        using (var log = new ShortcutTraceLog(directory))
        {
            using (var held = new FileStream(current, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                for (int i = 0; i < total; i++) log.Record(42, "event-" + i.ToString(CultureInfo.InvariantCulture));
            }
            Check(SpinWait.SpinUntil(delegate { return Contains(current, "pid=0 trace.dropped count="); }, 10000),
                "Writer did not retry after the file became available.");
            log.Record(10, "after-overload");
        }
        int kept = 0, lost = 0;
        foreach (string line in File.ReadAllLines(current))
        {
            int eventStart = line.IndexOf(" pid=42 event-", StringComparison.Ordinal);
            if (eventStart >= 0)
            {
                int index = Int32.Parse(line.Substring(eventStart + " pid=42 event-".Length), CultureInfo.InvariantCulture);
                Check(index == kept + lost, "Unexpected duplicate or out-of-order event.");
                ++kept;
            }
            int dropStart = line.IndexOf(" pid=0 trace.dropped count=", StringComparison.Ordinal);
            if (dropStart >= 0) lost += Int32.Parse(line.Substring(dropStart + " pid=0 trace.dropped count=".Length),
                CultureInfo.InvariantCulture);
        }
        Check(kept > 0 && lost > 0 && kept + lost == total && Read(current).EndsWith("pid=10 after-overload\n"),
            "Overload accounting or subsequent records were lost.");
    }

    public static void Main()
    {
        string directory = Path.Combine(Path.GetTempPath(), "ShortcutTrace-" + Guid.NewGuid().ToString("N"));
        string current = Path.Combine(directory, "shortcut-trace.log");
        string previous = Path.Combine(directory, "shortcut-trace.previous.log");
        try
        {
            Persistence(directory, current);
            Rotation(directory, current, previous);
            Backpressure(directory, current);
            Console.WriteLine("Passed shortcut trace persistence, controls, rotation, concurrent reading, retry, and overflow checks.");
        }
        finally
        {
            File.Delete(current);
            File.Delete(previous);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }
}
