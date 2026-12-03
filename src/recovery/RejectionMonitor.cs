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
    private enum FirstAction { None, Routed, Started, DefaultResult, Ended }
    private FirstAction firstAction;
    private string actionDirection;
    private string actionThread;
    private long actionDeadline;
    // A secondary parser trace describes the same utterance as its primary lookup.
    private bool ignoreSecondary;
    private static readonly Regex NativeFrame = new Regex(
        @"\G\[VA\]\[([0-9]{1,10})\]\[([^\]\r\n]{1,300})\]\[[0-9]{1,10}\]\s*",
        RegexOptions.CultureInvariant);
    private const string SuggestionNotice = "Notification event raised with text = Did not catch that! "
        + "Here are some suggestions for you to try again. with activityId = ";

    internal void Reset()
    {
        ClearRejection();
        ClearAction();
        ignoreSecondary = false;
    }

    private void ClearAction()
    {
        firstAction = FirstAction.None;
        actionDirection = null;
        actionThread = null;
        actionDeadline = 0;
    }

    private void ClearRejection()
    {
        pending = null;
        expectedCustomIntent = false;
        routedIntent = null;
        requireNotFound = false;
        deadline = 0;
    }

    private void Remember(Match match, long now)
    {
        ClearRejection();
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
        ClearRejection();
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
        if (now > deadline) ClearRejection();
        if (firstAction != FirstAction.None && (!reportStatus || now > actionDeadline)) ClearAction();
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
            if (reportStatus) ObserveRoute(message, lookup, at, now);
            if (reportStatus && expectedCustomIntent) diagnostic = pending == "begin" ? "routed-begin" : "routed-end";
            return null;
        }
        at = message.IndexOf(FinalMarker, StringComparison.Ordinal);
        if (at >= 0)
        {
            ClearAction();
            ignoreSecondary = false;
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
        if (firstAction != FirstAction.None)
        {
            diagnostic = ObserveAction(message);
            if (diagnostic != null) { ClearRejection(); return null; }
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
            if (!feedback.StartsWith("Working on it", StringComparison.OrdinalIgnoreCase)) ClearRejection();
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
            ClearRejection();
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
                && (routedIntent == null || !StartsWithIntent(value, routedIntent))) ClearRejection();
        }
        else if (message.IndexOf("NOMATCH:", StringComparison.Ordinal) >= 0
            || message.IndexOf("CANCELED:", StringComparison.Ordinal) >= 0
            || message.IndexOf("Intermediate Text received", StringComparison.Ordinal) >= 0
            || message.IndexOf("Recognized text is empty", StringComparison.Ordinal) >= 0
            || message.IndexOf("after uninitialization", StringComparison.Ordinal) >= 0)
            ClearRejection();
        return null;
    }

    private static Match Frame(string message)
    {
        int at = message.IndexOf("[VA][", StringComparison.Ordinal);
        return at >= 0 && at < 120 ? NativeFrame.Match(message, at) : Match.Empty;
    }

    private void ObserveRoute(string message, string lookup, int markerAt, long now)
    {
        bool primary = lookup == LookupMarker;
        if (primary) ignoreSecondary = false;
        Match frame = Frame(message);
        string site = primary ? "SpeechRecognizer::OfflineIntentRecognition::GetProbableIntents" : "SpeechResponseParser::TryParse";
        string prefix = primary ? "OfflineIntentRecognition::" : "";
        if (!expectedCustomIntent || !frame.Success || frame.Groups[2].Value != site
            || frame.Index + frame.Length + prefix.Length != markerAt
            || String.CompareOrdinal(message, frame.Index + frame.Length, prefix, 0, prefix.Length) != 0)
        {
            ClearAction();
            ignoreSecondary = true;
            return;
        }
        string thread = frame.Groups[1].Value;
        if (!primary && ignoreSecondary)
        {
            if (actionThread != thread || actionDirection != pending) ClearAction();
            return;
        }
        actionThread = thread;
        actionDirection = pending;
        firstAction = FirstAction.Routed;
        actionDeadline = now + 2000;
        ignoreSecondary = true;
    }

    // When flexible-command suggestions are stuck, the first shortcut action logs its
    // normal "Recognized" and a default result but skips VoiceAccessController::Execute.
    // Its stale suggestions are announced on the UI thread after the action returns.
    private string ObserveAction(string message)
    {
        if (message.IndexOf("Intermediate Text received", StringComparison.Ordinal) >= 0
            || message.IndexOf("NOMATCH:", StringComparison.Ordinal) >= 0
            || message.IndexOf("CANCELED:", StringComparison.Ordinal) >= 0
            || message.IndexOf("Recognized text is empty", StringComparison.Ordinal) >= 0
            || message.IndexOf("after uninitialization", StringComparison.Ordinal) >= 0)
        {
            ClearAction();
            return null;
        }
        Match frame = Frame(message);
        if (!frame.Success) return null;
        string site = frame.Groups[2].Value;
        if (site == "VoiceAccessController::Execute" || site == "CommandExecutor::KeyboardExecutor::ExecuteKeyboardCommand"
            || site.EndsWith("::CommandResultObserverSingleton::NotifyAsync", StringComparison.Ordinal))
        {
            ClearAction();
            return null;
        }
        bool execution = site == "winrt::VoiceAccess::implementation::VoiceAccessHandler::ExecuteCommand";
        bool feedback = site == "winrt::CommandExecutor::implementation::CommandFeedbackManager::GetFeedbackText";
        bool ui = site == "winrt::VoiceAccessUserInterface::implementation::VoiceAccessUserControl::RaiseUIANotificationEvent";
        if (!execution && !feedback && !ui) return null;
        int start = frame.Index + frame.Length;
        int trailer = message.IndexOf("<\r", start, StringComparison.Ordinal);
        string body = message.Substring(start, (trailer < 0 ? message.Length : trailer) - start).TrimEnd();
        if (ui)
        {
            if (!body.StartsWith(SuggestionNotice, StringComparison.Ordinal)) return null;
            string notice = firstAction == FirstAction.Ended ? "stalled-" + actionDirection : null;
            ClearAction();
            return notice;
        }
        if (frame.Groups[1].Value != actionThread) ClearAction();
        else if (execution && body == "Recognized")
        {
            if (firstAction == FirstAction.Routed) firstAction = FirstAction.Started;
            else ClearAction();
        }
        else if (feedback && body.StartsWith("ResultCode = ", StringComparison.Ordinal))
        {
            if (firstAction == FirstAction.Started && body == "ResultCode = 0, ResultCategory = 0, CommandResultCode = 0")
                firstAction = FirstAction.DefaultResult;
            else ClearAction();
        }
        else if (feedback && (body.StartsWith("USER DISPLAY STRING: Pressed", StringComparison.OrdinalIgnoreCase)
            || body.StartsWith("USER DISPLAY STRING: Switched to ", StringComparison.OrdinalIgnoreCase)
            || body.StartsWith("USER DISPLAY STRING: Sleep mode", StringComparison.OrdinalIgnoreCase)
            || body.StartsWith("USER DISPLAY STRING: Microphone off", StringComparison.OrdinalIgnoreCase)))
            ClearAction();
        else if (execution && body == "End ExecuteOnRecognized")
        {
            if (firstAction == FirstAction.DefaultResult) firstAction = FirstAction.Ended;
            else ClearAction();
        }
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

    private static bool Listen(Action<string, int> onRejected, Action<int> onAttached, Func<bool> stopping,
        Action<string, int> onDiagnostic, Action<int, string> onTrace)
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
                var trace = onTrace == null ? null : new ShortcutTrace();
                Action<string> emit = delegate(string safeEvent) { onTrace(pid, safeEvent); };
                long nextHeartbeat = 0, frames = 0;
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
                            if (trace != null && pid != 0) emit("channel.detached");
                            matcher.Reset();
                            attached = false;
                            pid = current > 0 && IsVoiceAccess(current) ? current : 0;
                            if (trace != null && pid != 0)
                            {
                                trace.Reset();
                                frames = 0;
                                nextHeartbeat = now + 60000;
                                emit("channel.attached");
                            }
                        }
                        if (trace != null && pid != 0) trace.Observe(null, now, emit);
                    }
                    if (pid == 0) return true;
                    if (trace != null && now >= nextHeartbeat)
                    {
                        emit("channel.heartbeat frames=" + frames.ToString(CultureInfo.InvariantCulture));
                        frames = 0;
                        nextHeartbeat = now + 60000;
                    }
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
                    if (trace != null)
                    {
                        ++frames;
                        if (!attached) emit("channel.first-frame");
                        try { trace.Observe(message, now, emit); }
                        catch (Exception)
                        {
                            // A new diagnostic format must not interrupt shortcut recovery.
                            emit("trace.classification-error");
                            trace.Reset();
                        }
                        // Matcher outputs are fixed status names and parsed integers.
                        if (diagnostic != null) emit("matcher." + diagnostic);
                        if (direction != null) emit("matcher.rejected-" + direction);
                    }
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

    public static void Run(Action<string, int> onRejected, Action<int> onAttached, Func<bool> stopping,
        Action<string, int> onDiagnostic = null, Action<int, string> onTrace = null)
    {
        int retryMs = 1000;
        string previousWait = null;
        while (!stopping())
        {
            bool available = true;
            int current = ToolbarPid();
            if (current > 0)
            {
                try { available = Listen(onRejected, onAttached, stopping, onDiagnostic, onTrace); }
                catch (IOException) { available = false; }
                catch (UnauthorizedAccessException) { available = false; }
                catch (WaitHandleCannotBeOpenedException) { available = false; }
            }
            string waiting = !available ? "channel.unavailable" : current == 0 ? "channel.waiting-for-voice-access" : null;
            if (onTrace != null && waiting != null && waiting != previousWait) onTrace(current, waiting);
            previousWait = waiting;
            retryMs = available ? 1000 : Math.Min(15000, retryMs * 2);
            for (int ms = 0; ms < retryMs && !stopping(); ms += 250) Thread.Sleep(250);
        }
    }
}
