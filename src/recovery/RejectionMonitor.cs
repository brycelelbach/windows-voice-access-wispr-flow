using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

internal sealed class RejectionMonitor
{
    // The installed offline recognizer puts these two fields first. Do not parse its
    // Corrections field, which can include escaped JSON and additional transcript text.
    private static readonly Regex Lookup = new Regex(
        @"^\s*\{\s*""query""\s*:\s*""(begin dictation|end dictation)[.?!]?""\s*,\s*""topScoringIntent""\s*:\s*\{\s*""intent""\s*:\s*""([A-Za-z0-9_.@-]{1,160})""\s*[,}]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex LiteralFinal = new Regex(
        @"^\s*:\s*(begin dictation|end dictation)[.?!]?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private const string LookupMarker = "GetProbableIntents - intentResponse:";
    private const string ParsedResponse = "Intentrecognition:SpeechResponseParser::TryParse-response:";
    private const string FinalMarker = "OfflineIRSpeechRecognition:: Recognized Text";
    private const string FeedbackMarker = "USER DISPLAY STRING:";
    private const string RestartMarker = "Restart Listen execution result:";
    // Native TraceHelper can send a bare message or one prefixed by the standard
    // timestamp/level/VA/thread/site/line fields. Only match complete messages.
    private static readonly Regex LogPrefix = new Regex(
        @"^<[^>\r\n]{1,50}>\[[^\]\r\n]{1,12}\]\[VA\]\[\d+\]\[[^\]\r\n]{1,300}\]\[\d+\]\s*",
        RegexOptions.CultureInvariant);
    private static readonly Regex RestartNumbers = new Regex(
        @"^Restart Listen execution result:\s*(-?[0-9]{1,10}) and errorReason:\s*(-?[0-9]{1,10})$",
        RegexOptions.CultureInvariant);
    private static readonly Regex InitializationError = new Regex(
        @"^Failed to InitializeIntentRecognizerAsync, reason = -?[0-9]{1,10}$",
        RegexOptions.CultureInvariant);
    private string pending;
    private bool expectedCustomIntent;
    private string routedIntent;
    private bool requireNotFound;
    private long deadline;

    internal void Reset()
    {
        pending = null;
        expectedCustomIntent = false;
        routedIntent = null;
        requireNotFound = false;
        deadline = 0;
    }

    private void Remember(Match match, long now)
    {
        Reset();
        if (!match.Success) return;
        pending = match.Groups[1].Value.StartsWith("begin", StringComparison.OrdinalIgnoreCase)
            ? "begin" : "end";
        if (match.Groups.Count > 2 && !String.Equals(match.Groups[2].Value, "None", StringComparison.OrdinalIgnoreCase))
        {
            routedIntent = match.Groups[2].Value;
            expectedCustomIntent = String.Equals(routedIntent, IntentFor(pending), StringComparison.OrdinalIgnoreCase);
            requireNotFound = !expectedCustomIntent;
        }
        deadline = now + 2000;
    }

    private static string IntentFor(string direction)
    {
        return direction == "begin" ? "Task.Customcommand.BeginDictate" : "Task.Customcommand.EndDictate";
    }

    private static bool HasResult(string value, string result)
    {
        return value.StartsWith(result, StringComparison.Ordinal)
            && (value.Length == result.Length || value[result.Length] == '<' || Char.IsWhiteSpace(value[result.Length]));
    }

    private string Rejected()
    {
        string result = pending;
        Reset();
        return result;
    }

    // A None lookup alone can still fall back to native dictation or flexible commands.
    // Consume a pending exact phrase only on the actual ignored-utterance result/UI.
    internal string Observe(string message, long now)
    {
        string unused;
        return Observe(message, now, false, out unused);
    }

    internal string Observe(string message, long now, bool reportStatus, out string diagnostic)
    {
        diagnostic = null;
        if (now > deadline) Reset();
        string lookup = LookupMarker;
        int at = message.IndexOf(lookup, StringComparison.Ordinal);
        if (at < 0)
        {
            lookup = ParsedResponse;
            at = message.IndexOf(lookup, StringComparison.Ordinal);
        }
        if (at >= 0)
        {
            Remember(Lookup.Match(message.Substring(at + lookup.Length)), now);
            if (reportStatus && expectedCustomIntent) diagnostic = pending == "begin" ? "routed-begin" : "routed-end";
            return null;
        }
        at = message.IndexOf(FinalMarker, StringComparison.Ordinal);
        if (at >= 0)
        {
            Remember(LiteralFinal.Match(message.Substring(at + FinalMarker.Length)), now);
            return null;
        }
        if (reportStatus && (message.IndexOf("IntentRecogn", StringComparison.Ordinal) >= 0
            || message.IndexOf("intent recognizer", StringComparison.Ordinal) >= 0
            || message.IndexOf(RestartMarker, StringComparison.Ordinal) >= 0))
        {
            diagnostic = Lifecycle(message);
            if (diagnostic != null)
            {
                Reset();
                return null;
            }
        }
        if (pending == null) return null;
        at = message.IndexOf(FeedbackMarker, StringComparison.Ordinal);
        if (at >= 0)
        {
            string feedback = message.Substring(at + FeedbackMarker.Length).TrimStart();
            if (feedback.StartsWith("Command not found", StringComparison.OrdinalIgnoreCase)
                || feedback.StartsWith("No matching command", StringComparison.OrdinalIgnoreCase)
                || feedback.StartsWith("No command found", StringComparison.OrdinalIgnoreCase)
                || (!requireNotFound && (feedback.StartsWith("Ignored the last utterance", StringComparison.OrdinalIgnoreCase)
                    || feedback.StartsWith("Did not catch that!", StringComparison.OrdinalIgnoreCase)
                    || feedback.StartsWith("Couldn't quite catch that.", StringComparison.OrdinalIgnoreCase))))
                return Rejected();
            if (!feedback.StartsWith("Working on it", StringComparison.OrdinalIgnoreCase)) Reset();
            return null;
        }
        at = message.IndexOf("ResultCode = ", StringComparison.Ordinal);
        if (at >= 0)
        {
            const string ignored = "ResultCode = -1, ResultCategory = 6, CommandResultCode = 0";
            const string notUnderstood = "ResultCode = -1, ResultCategory = 8, CommandResultCode = 0";
            string values = message.Substring(at);
            if (HasResult(values, ignored))
                return expectedCustomIntent || requireNotFound ? null : Rejected();
            // The native trace pairs this result with "Couldn't quite catch that".
            // Wait for that actual feedback before acting.
            if (HasResult(values, notUnderstood)) return null;
            if (values.StartsWith("ResultCode = -", StringComparison.Ordinal))
            {
                requireNotFound = true;
                return null;
            }
            Reset();
            return null;
        }
        // Only the exact top-level intent and None can precede an unexecuted shortcut.
        // Seeing a keypress, mode change or file-open intent disarms it immediately.
        string marker = null;
        foreach (string candidate in ActionMarkers)
        {
            at = message.IndexOf(candidate, StringComparison.Ordinal);
            if (at >= 0) { marker = candidate; break; }
        }
        if (marker != null)
        {
            string value = message.Substring(at + marker.Length).TrimStart();
            string allowed = IntentFor(pending);
            if (!StartsWithIntent(value, "None") && !StartsWithIntent(value, allowed)
                && (routedIntent == null || !StartsWithIntent(value, routedIntent))) Reset();
        }
        else if (message.IndexOf("NOMATCH:", StringComparison.Ordinal) >= 0
            || message.IndexOf("CANCELED:", StringComparison.Ordinal) >= 0
            || message.IndexOf("Intermediate Text received", StringComparison.Ordinal) >= 0
            || message.IndexOf("Recognized text is empty", StringComparison.Ordinal) >= 0
            || message.IndexOf("after uninitialization", StringComparison.Ordinal) >= 0)
            Reset();
        return null;
    }

    private static string Lifecycle(string message)
    {
        string line = message.Trim();
        // Live DBWIN and saved traces format the timestamp/level differently.
        // The native component, source site and line number mark the message boundary.
        var site = Regex.Match(line, @"\[VA\]\[\d+\]\[[^\]\r\n]{1,300}\]\[\d+\]");
        if (site.Success) line = line.Substring(site.Index + site.Length).TrimStart(' ', '\t', ':', '-');
        else if (line.StartsWith("<", StringComparison.Ordinal)) line = LogPrefix.Replace(line, "", 1);
        if (line == "InitializeIntentRecognizerAsync: END") return "intent-ready";
        if (line == "OfflineIntentRecognition::GetOfflineIRResponse: IntentRecognizer is not initialized")
            return "intent-unavailable";
        if (line == "InitializeIntentRecognizerAsync failed" || line == "failed to execute InitializeIntentRecognizer"
            || line == "Failed to initialize intent recognizer" || line == "Failed to create OfflineIntentRecognition instance!"
            || InitializationError.IsMatch(line)) return "intent-failed";
        if (!line.StartsWith(RestartMarker, StringComparison.Ordinal)) return null;
        Match match = RestartNumbers.Match(line);
        int result, reason;
        if (!match.Success
            || !Int32.TryParse(match.Groups[1].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out result)
            || !Int32.TryParse(match.Groups[2].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out reason))
            return null;
        return "restart-result:" + result.ToString(CultureInfo.InvariantCulture) + ":" + reason.ToString(CultureInfo.InvariantCulture);
    }

    private static readonly string[] ActionMarkers = {
        "No Listener registered for this Command:", "Controller Execute Intent:", "Predicted intent :"
    };

    private static bool StartsWithIntent(string value, string intent)
    {
        if (!value.StartsWith(intent, StringComparison.OrdinalIgnoreCase)) return false;
        if (value.Length == intent.Length) return true;
        char next = value[intent.Length];
        return next == ',' || next == '<' || Char.IsWhiteSpace(next);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string className, string name);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);
    private static int ToolbarPid()
    {
        IntPtr window = FindWindow("Voice access", "Voice access");
        int pid;
        return window != IntPtr.Zero && GetWindowThreadProcessId(window, out pid) != 0 ? pid : 0;
    }

    private static bool IsVoiceAccess(int pid)
    {
        try
        {
            using (Process p = Process.GetProcessById(pid))
                return String.Equals(p.ProcessName, "VoiceAccess", StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    private static bool Listen(Action<string, int> onRejected, Action<int> onAttached, Func<bool> stopping, Action<string, int> onDiagnostic)
    {
        // DBWIN has just one consumer per desktop session. Never signal or read objects
        // owned by an existing diagnostic tool. CreateNew fails when the section exists.
        using (var memory = MemoryMappedFile.CreateNew("DBWIN_BUFFER", 4096))
        using (var view = memory.CreateViewAccessor(0, 4096, MemoryMappedFileAccess.Read))
        {
            bool createdReady, createdData;
            using (var ready = new EventWaitHandle(false, EventResetMode.AutoReset, "DBWIN_BUFFER_READY", out createdReady))
            using (var data = new EventWaitHandle(false, EventResetMode.AutoReset, "DBWIN_DATA_READY", out createdData))
            {
                if (!createdReady || !createdData) return false;
                var matcher = new RejectionMonitor();
                var elapsed = Stopwatch.StartNew();
                byte[] bytes = new byte[4092];
                int pid = 0;
                bool attached = false;
                long nextPidCheck = 0;
                ready.Set();
                while (!stopping())
                {
                    bool received = data.WaitOne(250);
                    long now = elapsed.ElapsedMilliseconds;
                    if (now >= nextPidCheck)
                    {
                        nextPidCheck = now + 250;
                        int current = ToolbarPid();
                        if (current != pid)
                        {
                            matcher.Reset();
                            attached = false;
                            pid = current > 0 && IsVoiceAccess(current) ? current : 0;
                        }
                    }
                    if (pid == 0) return true;
                    if (!received) continue;
                    int source = view.ReadInt32(0);
                    if (source != pid) { ready.Set(); continue; }
                    view.ReadArray(4, bytes, 0, bytes.Length);
                    ready.Set();
                    int length = Array.IndexOf(bytes, (byte)0);
                    string message = Encoding.UTF8.GetString(bytes, 0, length < 0 ? bytes.Length : length);
                    Array.Clear(bytes, 0, bytes.Length);
                    string diagnostic;
                    string direction = matcher.Observe(message, now, onDiagnostic != null, out diagnostic);
                    // This callback is reserved for short status updates, after the
                    // writer's buffer has been released. Recovery runs separately.
                    if (diagnostic != null && ToolbarPid() == pid) onDiagnostic(diagnostic, pid);
                    if (!attached)
                    {
                        attached = true;
                        int verified = pid;
                        ThreadPool.QueueUserWorkItem(delegate { if (!stopping() && ToolbarPid() == verified) onAttached(verified); });
                    }
                    if (direction != null)
                    {
                        int rejectedPid = pid;
                        ThreadPool.QueueUserWorkItem(delegate { if (!stopping() && ToolbarPid() == rejectedPid) onRejected(direction, rejectedPid); });
                    }
                }
                return true;
            }
        }
    }

    public static void Run(Action<string, int> onRejected, Action<int> onAttached, Func<bool> stopping, Action<string, int> onDiagnostic = null)
    {
        int retryMs = 1000;
        while (!stopping())
        {
            bool available = true;
            if (ToolbarPid() > 0)
            {
                try { available = Listen(onRejected, onAttached, stopping, onDiagnostic); }
                catch (IOException) { available = false; }
                catch (UnauthorizedAccessException) { available = false; }
                catch (WaitHandleCannotBeOpenedException) { available = false; }
            }
            retryMs = available ? 1000 : Math.Min(15000, retryMs * 2);
            for (int ms = 0; ms < retryMs && !stopping(); ms += 250) Thread.Sleep(250);
        }
    }
}
