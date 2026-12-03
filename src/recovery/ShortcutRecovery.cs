using System;
using System.Diagnostics;
using System.IO;
using System.Media;
using System.Runtime.InteropServices;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32;

internal static class ShortcutRecovery
{
    private const string VoiceKey = @"Software\Microsoft\VoiceAccess";
    private const string Device = "VoiceAccessMicrophoneId";
    private static readonly string State = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Voice Access Shortcut Recovery");
    private static readonly string Journal = Path.Combine(State, "pending-device.txt");
    private static readonly string Profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"VoiceAccess\CustomCommands\en-US\CustomCommands.json");
    private static readonly object LogLock = new object();
    private static readonly object SignalLock = new object();
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static readonly ManualResetEventSlim PhaseDone = new ManualResetEventSlim();
    private static readonly ManualResetEventSlim TestDone = new ManualResetEventSlim();
    private static int phasePid, busy, testStarted;
    private static int unavailablePid;
    private static long lastUnavailable = -60000;
    private static volatile bool testing, stopping, testPassed;
    private static long lastAttempt = -60000;
    private static string result;
    private static bool intentReady;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string cls, string title);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);

    private static bool SameSession(int pid)
    {
        int current;
        var toolbar = FindWindow("Voice access", "Voice access");
        return toolbar != IntPtr.Zero && GetWindowThreadProcessId(toolbar, out current) != 0 && current == pid;
    }

    private static void Note(string message)
    {
        lock (LogLock)
        {
            try
            {
                string path = Path.Combine(State, "recovery.log");
                if (File.Exists(path) && new FileInfo(path).Length > 65536)
                    File.WriteAllText(path, "");
                File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + message + Environment.NewLine);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public sealed class Commands { public Command[] CommandList { get; set; } }
    public sealed class Command { public string CustomIntent { get; set; } public bool IsEnabled { get; set; } public Details Details { get; set; } }
    public sealed class Details { public string Utterance { get; set; } public string ApplicationName { get; set; } }

    private static bool Enabled(RegistryKey key, string direction)
    {
        if (!String.Equals(key.GetValue("CurrentLanguage") as string, "en-US", StringComparison.OrdinalIgnoreCase)) return false;
        var data = new JavaScriptSerializer().Deserialize<Commands>(File.ReadAllText(Profile));
        if (data == null || data.CommandList == null) return false;
        string id = direction == "begin" ? "Task.Customcommand.BeginDictate" : "Task.Customcommand.EndDictate";
        foreach (var entry in data.CommandList)
            if (entry != null && entry.IsEnabled && entry.CustomIntent == id && entry.Details != null
                && String.IsNullOrEmpty(entry.Details.ApplicationName)
                && String.Equals(entry.Details.Utterance, direction + " dictation", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static void RestoreInterrupted()
    {
        if (!File.Exists(Journal)) return;
        string[] values = File.ReadAllLines(Journal);
        if (values.Length != 2 || String.IsNullOrEmpty(values[0]) || values[0] == values[1] ||
            !String.Equals(values[0], values[1], StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(VoiceKey, true))
            if (key != null && String.Equals(key.GetValue(Device) as string, values[1], StringComparison.Ordinal))
                key.SetValue(Device, values[0], RegistryValueKind.String);
        File.Delete(Journal);
    }

    private static void SaveOriginal(string original, string variant)
    {
        string temp = Journal + ".new";
        File.WriteAllLines(temp, new[] { original, variant });
        File.Move(temp, Journal);
    }

    private static void NativeEvent(string label, int pid)
    {
        lock (SignalLock)
        {
            // If intent lookup itself is down there may be no parsed phrase to match.
            // Require separate failed lookups and ignore startup and reload transitions.
            if (label == "intent-ready" || label.StartsWith("routed-", StringComparison.Ordinal))
                unavailablePid = 0;
            if (label == "intent-unavailable" && phasePid == 0 && !testing)
            {
                long now = Clock.ElapsedMilliseconds;
                long interval = now - lastUnavailable;
                if (unavailablePid != pid || interval > 30000)
                {
                    unavailablePid = pid;
                    lastUnavailable = now;
                }
                else if (interval >= 600)
                {
                    unavailablePid = 0;
                    ThreadPool.QueueUserWorkItem(delegate { Repair("engine", pid); });
                }
                return;
            }
            if (phasePid != pid) return;
            if (label == "intent-ready") intentReady = true;
            if (label == "intent-failed" || label.StartsWith("restart-result:", StringComparison.Ordinal))
            {
                result = label;
                PhaseDone.Set();
            }
        }
    }

    private static bool Reload(RegistryKey key, string expected, string next, int pid, string phase)
    {
        lock (SignalLock)
        {
            PhaseDone.Reset();
            phasePid = pid; result = null; intentReady = false;
            if (key.GetValue(Device) as string != expected || !SameSession(pid)) return false;
            key.SetValue(Device, next, RegistryValueKind.String);
        }
        PhaseDone.Wait(6500);
        lock (SignalLock)
        {
            Note(phase + " " + (result ?? "timeout") + " intent-ready=" + intentReady);
            return intentReady && result == "restart-result:0:0";
        }
    }

    private static bool Repair(string direction, int pid)
    {
        if (Interlocked.CompareExchange(ref busy, 1, 0) != 0) return false;
        try
        {
            if (!SameSession(pid) || Clock.ElapsedMilliseconds - lastAttempt < 20000) return false;
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(VoiceKey, true))
            {
                if (key == null) return false;
                bool inUse = direction == "engine" ? Enabled(key, "begin") || Enabled(key, "end") : Enabled(key, direction);
                if (!inUse) return false;
                RestoreInterrupted();
                string original = key.GetValue(Device) as string;
                string variant = MicrophoneIdentity.TryCaseVariant(original);
                if (variant == null || key.GetValueKind(Device) != RegistryValueKind.String) return false;
                lastAttempt = Clock.ElapsedMilliseconds;
                string reason = direction == "engine" ? "Native command lookup unavailable" : "Rejected " + direction + " dictation";
                Note((testing ? "Self-test" : reason) + " on Voice Access PID " + pid);
                SaveOriginal(original, variant);
                bool restored = false;
                try
                {
                    Reload(key, original, variant, pid, "Refreshing");
                    if (String.Equals(key.GetValue(Device) as string, variant, StringComparison.Ordinal) && SameSession(pid))
                        restored = Reload(key, variant, original, pid, "Restoring");
                }
                finally { RestoreInterrupted(); }
                if (!restored || !SameSession(pid) || key.GetValue(Device) as string != original) return false;
                Note("Recognizer ready on original microphone, same Voice Access PID " + pid);
                if (!testing) SystemSounds.Asterisk.Play();
                return true;
            }
        }
        catch (Exception ex) { Note("Refresh could not finish: " + ex.GetType().Name); return false; }
        finally
        {
            lock (SignalLock) { phasePid = 0; }
            Interlocked.Exchange(ref busy, 0);
        }
    }

    private static void OnAttached(int pid)
    {
        Note("Connected to Voice Access PID " + pid);
        if (!testing || Interlocked.CompareExchange(ref testStarted, 1, 0) != 0) return;
        try
        {
            var matcher = new RejectionMonitor();
            matcher.Observe("GetProbableIntents - intentResponse: {\"query\":\"begin dictation\",\"topScoringIntent\":{\"intent\":\"None\",\"score\":0}}", 100);
            string direction = matcher.Observe("USER DISPLAY STRING: Ignored the last utterance.", 150);
            testPassed = direction == "begin" && Repair(direction, pid);
        }
        catch (Exception ex) { Note("Self-test error: " + ex.GetType().Name); }
        finally { stopping = true; TestDone.Set(); }
    }

    private static int Main(string[] args)
    {
        testing = args.Length == 1 && args[0] == "--verify-once";
        if (args.Length != 0 && !testing) return 2;
        bool first;
        using (var single = new Mutex(true, @"Local\Bryce.VoiceAccess.ShortcutRecovery.v1", out first))
        {
            if (!first) return testing ? 3 : 0;
            Directory.CreateDirectory(State);
            try
            {
                RestoreInterrupted();
                var listener = new Thread(delegate() {
                    try { RejectionMonitor.Run(delegate(string direction, int pid) { if (!testing) Repair(direction, pid); }, OnAttached, delegate { return stopping; }, NativeEvent); }
                    catch (Exception e) { Note("Listener stopped: " + e.GetType().Name); }
                });
                listener.IsBackground = testing;
                listener.Start();
                if (!testing) { listener.Join(); return 1; }
                TestDone.Wait(45000);
                stopping = true;
                listener.Join(2500);
                return testPassed ? 0 : 1;
            }
            catch (Exception e) { Note("Startup could not finish: " + e.GetType().Name); return 1; }
            finally { single.ReleaseMutex(); }
        }
    }
}
