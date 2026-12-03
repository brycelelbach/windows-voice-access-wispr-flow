using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

internal static class DebugChannelTests
{
    private const int TimeoutMs = 10000;
    private const string Begin = "begin dictation";
    private const string End = "end dictation";
    private const string Ignored = "ResultCode = -1, ResultCategory = 6, CommandResultCode = 0";
    private const string IgnoredText = "USER DISPLAY STRING: Ignored the last utterance.";
    private const string Ready = "InitializeIntentRecognizerAsync: END";
    private static readonly string FixtureName = Process.GetCurrentProcess().ProcessName;
    private static readonly int FixturePid = Process.GetCurrentProcess().Id;
    private static int checks;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string windowClass, string title, uint style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr createParams);
    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr window);

    private static string Name(string suffix) { return FixtureName + "-" + suffix; }
    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception(name);
        ++checks;
    }

    private static string Lookup(string phrase)
    {
        return "OfflineIntentRecognition::GetProbableIntents - intentResponse: "
             + "{\"query\":\"" + phrase + "\",\"topScoringIntent\":{\"intent\":\"None\",\"score\":0.97}}";
    }

    private static void ExistingReader()
    {
        using (var mapping = MemoryMappedFile.CreateNew(Name("DBWIN_BUFFER"), 4096))
        using (var ready = new EventWaitHandle(false, EventResetMode.AutoReset, Name("DBWIN_BUFFER_READY")))
        using (var data = new EventWaitHandle(false, EventResetMode.AutoReset, Name("DBWIN_DATA_READY")))
        {
            int stoppingChecks = 0;
            string wait = null;
            // Permit one acquisition attempt, then stop on its first retry.
            RejectionMonitor.Run((s, p) => { throw new Exception("Unexpected rejection"); },
                p => { throw new Exception("Unexpected attachment"); }, () => ++stoppingChecks > 1,
                null, (p, s) => { wait = s; });
            Check(!ready.WaitOne(0) && !data.WaitOne(0), "Acquisition changed another reader's events");
            Check(wait == "channel.unavailable", "Missing capture-gap record for an occupied channel");
        }
    }

    // The producer follows the native protocol: wait for the consumer, write
    // sender PID and zero-terminated text, then signal the data-ready event.
    private sealed class Producer : IDisposable
    {
        private readonly EventWaitHandle ready;
        private readonly EventWaitHandle data;
        private readonly MemoryMappedFile mapping;
        private readonly MemoryMappedViewAccessor view;

        internal Producer()
        {
            EventWaitHandle opened = null;
            if (!SpinWait.SpinUntil(() => EventWaitHandle.TryOpenExisting(Name("DBWIN_DATA_READY"), out opened), TimeoutMs))
                throw new TimeoutException("Private reader did not start");
            data = opened;
            ready = EventWaitHandle.OpenExisting(Name("DBWIN_BUFFER_READY"));
            mapping = MemoryMappedFile.OpenExisting(Name("DBWIN_BUFFER"));
            view = mapping.CreateViewAccessor();
        }

        internal void Send(int pid, string message)
        {
            if (!ready.WaitOne(TimeoutMs)) throw new TimeoutException("Reader did not release its buffer");
            byte[] bytes = Encoding.UTF8.GetBytes(message + "\0");
            view.Write(0, pid);
            view.WriteArray(4, bytes, 0, bytes.Length);
            data.Set();
        }

        public void Dispose()
        {
            view.Dispose();
            mapping.Dispose();
            data.Dispose();
            ready.Dispose();
        }
    }

    private static void Receive(string name, BlockingCollection<string> events, string expected)
    {
        string value;
        Check(events.TryTake(out value, TimeoutMs), "No event for " + name);
        Check(value == expected, name + " received " + value);
    }

    private static void Protocol()
    {
        var directory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "private-trace");
        using (var log = new ShortcutTraceLog(directory))
        using (var stop = new ManualResetEventSlim())
        using (var attached = new ManualResetEventSlim())
        using (var rejections = new BlockingCollection<string>())
        using (var diagnostics = new BlockingCollection<string>())
        {
            int attachedPid = 0;
            int diagnosticThread = 0;
            Exception failure = null;
            var worker = new Thread(delegate()
            {
                try
                {
                    RejectionMonitor.Run(
                        (direction, pid) => rejections.Add(pid == FixturePid ? direction : "foreign"),
                        pid => { attachedPid = pid; attached.Set(); }, () => stop.IsSet,
                        (status, pid) => {
                            diagnosticThread = Thread.CurrentThread.ManagedThreadId;
                            diagnostics.Add(pid == FixturePid ? status : "foreign");
                        }, log.Record);
                }
                catch (Exception e) { failure = e; }
            });
            worker.IsBackground = true;
            worker.Start();
            try
            {
                using (var pipe = new Producer())
                {
                    // A synthetic foreign sender uses zero, which cannot own a toolbar.
                    pipe.Send(0, Lookup(Begin));
                    pipe.Send(0, Ignored);
                    pipe.Send(0, Ready);
                    pipe.Send(0, "last foreign message");
                    Check(!attached.IsSet && diagnostics.Count == 0 && rejections.Count == 0, "Foreign PID passed filtering");

                    pipe.Send(FixturePid, Ready);
                    Receive("native status", diagnostics, "intent-ready");
                    Check(attached.Wait(TimeoutMs) && attachedPid == FixturePid, "Wrong toolbar attachment");
                    Check(diagnosticThread == worker.ManagedThreadId, "Status callback left the reader thread");

                    pipe.Send(0, "[VA][73][SpeechRecognizer::OfflineIntentRecognition::GetProbableIntents][125] " + Lookup(End));
                    pipe.Send(FixturePid, "[VA][72][SpeechRecognizer::OfflineIntentRecognition::GetProbableIntents][125] " + Lookup(Begin));
                    pipe.Send(FixturePid, Ignored);
                    Receive("begin rejection", rejections, "begin");
                    pipe.Send(FixturePid, IgnoredText);
                    pipe.Send(FixturePid, Lookup(End));
                    pipe.Send(FixturePid, "ResultCode = 0, ResultCategory = 0, CommandResultCode = 0");
                    pipe.Send(FixturePid, IgnoredText);
                    pipe.Send(FixturePid, Lookup(End));
                    pipe.Send(FixturePid, IgnoredText);
                    Receive("end rejection", rejections, "end");
                    pipe.Send(FixturePid, "[VA][72][SpeechRecognizer::OfflineIntentRecognition::GetProbableIntents][125] "
                        + Lookup("private-fixture-text end dictation"));
                    pipe.Send(FixturePid, "Restart Listen execution result: 0 and errorReason:1");
                    Receive("restart result", diagnostics, "restart-result:0:1");
                }
            }
            finally
            {
                stop.Set();
                Check(worker.Join(TimeoutMs), "Reader failed to shut down");
            }
            if (failure != null) throw new Exception("Reader failed", failure);
            Check(rejections.Count == 0 && diagnostics.Count == 0, "Unexpected extra callbacks");
        }
        var records = File.ReadAllText(Path.Combine(directory, "shortcut-trace.log"));
        Check(records.Contains("channel.attached") && records.Contains("channel.first-frame"), "Missing connection or first data");
        Check(records.Contains("matcher.intent-ready") && records.Contains("matcher.rejected-begin"), "Missing per-PID matcher decisions");
        Check(records.Contains("tid=72") && records.Contains("exact-begin") && !records.Contains("tid=73"), "Framed trace lost PID isolation");
        Check(!records.Contains("private-fixture-text"), "Unexpected query content in the on-disk log");
    }

    public static void Main()
    {
        // An invisible, zero-size native window exercises the real PID/class/name
        // checks without opening Voice Access or moving the desktop's input focus.
        IntPtr window = CreateWindowExW(0, "Static", FixtureName, 0x80000000,
            0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        Check(window != IntPtr.Zero, "Unable to create the private hidden toolbar");
        try { ExistingReader(); Protocol(); }
        finally { DestroyWindow(window); }
        Console.WriteLine("Passed {0} checks on the private Windows debug channel.", checks);
    }
}
