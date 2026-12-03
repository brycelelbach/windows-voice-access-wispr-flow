using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security;
using System.Text;
using System.Threading;

internal sealed class ShortcutTraceLog : IDisposable
{
    private const int QueueLimit = 1024;
    private const int BatchLimit = 64;
    private const int FileLimit = 2 * 1024 * 1024;
    private readonly string directory, current, previous;
    private readonly Queue<string> pending = new Queue<string>();
    private readonly Thread writer;
    private bool stopping;
    private long dropped;
    private DateTime firstDrop;

    internal ShortcutTraceLog(string directory)
    {
        this.directory = directory;
        current = Path.Combine(directory, "shortcut-trace.log");
        previous = Path.Combine(directory, "shortcut-trace.previous.log");
        writer = new Thread(WriteLoop) { IsBackground = true, Name = "Voice shortcut trace writer" };
        writer.Start();
    }

    private static string Line(DateTime time, int pid, string value)
    {
        return time.ToString("O", CultureInfo.InvariantCulture) + " pid=" +
            pid.ToString(CultureInfo.InvariantCulture) + " " + value + "\n";
    }

    // Callers supply classified event labels only. Keep each record bounded and on a single line.
    internal void Record(int pid, string safeEvent)
    {
        lock (pending)
        {
            if (stopping) return;
            DateTime now = DateTime.UtcNow;
            if (pending.Count == QueueLimit)
            {
                if (dropped == 0) firstDrop = now;
                ++dropped;
                return;
            }
            if (String.IsNullOrWhiteSpace(safeEvent) || safeEvent.Length > 1024)
                safeEvent = "trace.invalid-event";
            else
                foreach (char c in safeEvent)
                    if (Char.IsControl(c) || c == '\u2028' || c == '\u2029')
                    {
                        safeEvent = "trace.invalid-event";
                        break;
                    }
            pending.Enqueue(Line(now, pid, safeEvent));
            if (pending.Count == 1) Monitor.Pulse(pending);
        }
    }

    private byte[] TakeBatch()
    {
        var batch = new StringBuilder();
        lock (pending)
        {
            while (pending.Count == 0 && !stopping) Monitor.Wait(pending);
            if (pending.Count == 0) return null;
            int count = Math.Min(pending.Count, BatchLimit);
            for (int i = 0; i < count; ++i) batch.Append(pending.Dequeue());
            // Place this marker after accepted records and before producers can enqueue again.
            if (dropped != 0)
            {
                pending.Enqueue(Line(firstDrop, 0, "trace.dropped count=" + dropped.ToString(CultureInfo.InvariantCulture)));
                dropped = 0;
            }
        }
        return Encoding.UTF8.GetBytes(batch.ToString());
    }

    private void Append(byte[] batch)
    {
        Directory.CreateDirectory(directory);
        var file = new FileInfo(current);
        if (file.Exists && file.Length + batch.Length > FileLimit)
        {
            if (File.Exists(previous)) File.Replace(current, previous, null);
            else File.Move(current, previous);
        }
        using (var output = new FileStream(current, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read | FileShare.Delete))
        {
            long start = output.Seek(0, SeekOrigin.End);
            try
            {
                output.Write(batch, 0, batch.Length);
                output.Flush(true);
            }
            catch (IOException)
            {
                // The retry owns the same batch. Discard a partial write before retrying it.
                output.SetLength(start);
                throw;
            }
        }
    }

    private void WriteLoop()
    {
        byte[] batch;
        while ((batch = TakeBatch()) != null)
        {
            for (;;)
            {
                try { Append(batch); break; }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                catch (SecurityException) { }
                // A locked or temporarily unavailable directory must not block the DBWIN consumer.
                lock (pending) { if (stopping) return; }
                Thread.Sleep(250);
            }
        }
    }

    public void Dispose()
    {
        lock (pending)
        {
            stopping = true;
            Monitor.Pulse(pending);
        }
        writer.Join();
    }
}
