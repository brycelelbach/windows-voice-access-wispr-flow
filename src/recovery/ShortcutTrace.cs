using System;
using System.Globalization;
using System.Text.RegularExpressions;

// A passive projection of the Voice Access debug stream. Only fixed vocabulary,
// validated numbers and shortcut counts may cross the emit boundary.
internal sealed class ShortcutTrace
{
    private const string Handler = "winrt::VoiceAccess::implementation::VoiceAccessHandler::";
    private const string Asr = "SpeechRecognizer::OfflineIRSpeechRecognition::ParseRecognitionResponse";
    private const string Final = "OfflineIRSpeechRecognition:: Recognized Text";
    private const string Primary = "OfflineIntentRecognition::GetProbableIntents - intentResponse:";
    private const string Parsed = "Intentrecognition:SpeechResponseParser::TryParse-response:";
    private const string Feedback = "winrt::CommandExecutor::implementation::CommandFeedbackManager::GetFeedbackText";
    private const string Ui = "winrt::VoiceAccessUserInterface::implementation::VoiceAccessUserControl::RaiseUIANotificationEvent";
    private const string Notification = "Notification event raised with text = ";
    private const string Controller = "Controller Execute Intent: ";
    private const int WindowMs = 10000;
    private const int AttemptLimit = 80;
    private static readonly Regex Frame = new Regex(
        @"^\s*(?:<[^<>\[\]\r\n]{1,60}>\s*)?(?:\[(?i:INFO|DEBUG|ERROR|WARNING|WARN|TRACE|VERBOSE|CRITICAL)\]\s*)?\[VA\]\[([0-9]{1,10})\]\[([^\]\r\n]{1,240})\]\[([0-9]{1,7})\][ \t]*");
    private static readonly Regex Query = new Regex(@"^\s*\{\s*""query""\s*:\s*""((?:[^""\\\x00-\x1f]|\\.)*)""");
    private static readonly Regex Intent = new Regex(@"\G\s*,\s*""topScoringIntent""\s*:\s*\{\s*""intent""\s*:\s*""([A-Za-z0-9_.@-]{1,160})""");
    private static readonly Regex Words = new Regex(@"[\p{L}\p{M}\p{Nd}_]+");
    private static readonly Regex Exact = new Regex(@"^\s*(begin|end)\s+dictation[.?!]?\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Result = new Regex(@"^ResultCode = (-?[0-9]{1,10}), ResultCategory = (-?[0-9]{1,10}), CommandResultCode = (-?[0-9]{1,10})$");
    private static readonly Regex Score = new Regex(@", Confidence_score : (0(?:\.[0-9]{1,15})?|1(?:\.0{1,15})?)$");
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private struct Phrase
    {
        public string Kind;
        public int Begins, Ends, Extra;
        public bool Relevant { get { return Kind != "other" && Kind != "unavailable"; } }
        public string Fields()
        {
            return " phrase=" + Kind + (Relevant ? " begin=" + N(Begins) + " end=" + N(Ends) + " extra=" + N(Extra) : "");
        }
    }

    private int serial, active, starts, dispatches, keys, results, entries;
    private uint worker, ordinaryThread, predictionThread, suggestionThread;
    private long opened, ordinaryTime, predictionTime, suggestionTime;
    private bool sawLookup, sawParser, awaitingControllerDetail, actionOpen;
    private Phrase latest;
    private string ordinary, prediction;
    private string ActionField { get { return " action=" + N(actionOpen ? starts : 0); } }

    private static string N(long n) { return n.ToString(Inv); }
    private static bool Starts(string text, string prefix) { return text.StartsWith(prefix, StringComparison.Ordinal); }
    private static string Line(string name, uint tid, int attempt)
    {
        return "event=" + name + " tid=" + N(tid) + " attempt=" + N(attempt);
    }

    internal void Reset()
    {
        active = 0;
        ordinary = prediction = null;
        suggestionThread = 0;
    }

    private void Close(string why, Action<string> emit)
    {
        if (active == 0) return;
        emit(Line("attempt-close", worker, active) + " reason=" + why + " starts_seen=" + N(starts)
            + " dispatches_seen=" + N(dispatches) + " key_starts_seen=" + N(keys) + " results_seen=" + N(results));
        active = 0;
    }

    private void Open(uint tid, long now, Phrase phrase)
    {
        serial = serial == Int32.MaxValue ? 1 : serial + 1;
        active = serial;
        worker = tid;
        opened = now;
        starts = dispatches = keys = results = entries = 0;
        sawLookup = sawParser = awaitingControllerDetail = actionOpen = false;
        latest = phrase;
    }

    private void Detail(string name, uint tid, string fields, Action<string> emit)
    {
        if (entries < AttemptLimit) emit(Line(name, tid, active) + fields);
        else if (entries == AttemptLimit) emit(Line("detail-limit", tid, active));
        if (entries <= AttemptLimit) ++entries;
    }

    private static Phrase Classify(string text)
    {
        var phrase = new Phrase { Kind = "other" };
        if (String.IsNullOrWhiteSpace(text)) { phrase.Kind = "unavailable"; return phrase; }
        int count = 0, matchedWords = 0;
        string previous = "";
        bool mentions = false;
        foreach (Match word in Words.Matches(text))
        {
            ++count;
            string token = word.Value.ToLowerInvariant();
            if (token == "dictation")
            {
                mentions = true;
                if (previous == "begin") { ++phrase.Begins; matchedWords += 2; }
                if (previous == "end") { ++phrase.Ends; matchedWords += 2; }
            }
            else if (token == "begindictation") { ++phrase.Begins; ++matchedWords; }
            else if (token == "enddictation") { ++phrase.Ends; ++matchedWords; }
            previous = token;
        }
        phrase.Extra = count - matchedWords;
        if (phrase.Begins + phrase.Ends == 0) phrase.Kind = mentions ? "mentions-dictation" : "other";
        else if (phrase.Begins != 0 && phrase.Ends != 0) phrase.Kind = "mixed";
        else
        {
            string direction = phrase.Begins != 0 ? "begin" : "end";
            phrase.Kind = (Exact.IsMatch(text) ? "exact-" : phrase.Begins + phrase.Ends > 1 ? "repeated-" : "joined-") + direction;
        }
        return phrase;
    }

    private static string IntentClass(string id)
    {
        switch (id.ToLowerInvariant())
        {
            case "": return "unavailable";
            case "none": return "none";
            case "task.customcommand.begindictate": return "begin";
            case "task.customcommand.enddictate": return "end";
            case "task.customcommand.keypress": return "keypress";
            case "task.openfilepath": return "open-file";
            case "task.command.mode": return "command-mode";
            case "task.default.mode": return "default-mode";
            case "task.dictation.mode": return "dictation-mode";
            case "task.dictation.type": return "dictation-type";
            case "task.dictation.capitalize": return "capitalize";
            case "task.overlay.hidenumbers": return "hide-numbers";
        }
        if (id.StartsWith("Task.CustomCommand.", StringComparison.OrdinalIgnoreCase)) return "other-custom";
        return id.StartsWith("Task.", StringComparison.OrdinalIgnoreCase) ? "other-task" : "other";
    }

    private static string Relation(Phrase p, string top)
    {
        if (top == "none" || top == "unavailable") return top;
        return ((top == "begin" && p.Begins > 0 && p.Ends == 0) || (top == "end" && p.Ends > 0 && p.Begins == 0))
            ? "expected" : "other";
    }

    private void Route(bool primary, string json, uint tid, long now, Action<string> emit)
    {
        Match q = Query.Match(json);
        Phrase phrase = Classify(q.Success ? DecodeQuery(q.Groups[1].Value) : "");
        Match intent = q.Success ? Intent.Match(json, q.Length) : Match.Empty;
        string top = IntentClass(intent.Success ? intent.Groups[1].Value : "");
        if (active != 0 && (worker != tid || (primary && (sawLookup || sawParser))
            || (!primary && (sawParser || (sawLookup && phrase.Kind != "unavailable" && latest.Kind != phrase.Kind)))))
            Close("next-route", emit);
        if (active == 0 && (phrase.Relevant || top == "begin" || top == "end")) Open(tid, now, phrase);
        if (active != 0)
        {
            Detail(primary ? "lookup" : "parser", tid, phrase.Fields() + " intent=" + Relation(phrase, top) + " top=" + top, emit);
            if (primary) sawLookup = true; else sawParser = true;
            latest = phrase;
            ordinary = null;
        }
        else
        {
            // Content-free activity remains visible when there is no target phrase.
            if (primary) emit(Line("lookup", tid, 0) + " phrase=" + phrase.Kind + " top=" + top);
            ordinary = top;
            ordinaryThread = tid;
            ordinaryTime = now;
        }
        prediction = null;
    }

    private static string DecodeQuery(string value)
    {
        if (value.IndexOf('\\') < 0) return value;
        // Decode only for word counting; neither the query nor its words are emitted.
        return Regex.Replace(value, @"\\(?:u([0-9a-fA-F]{4})|.)", delegate(Match m) {
            if (m.Groups[1].Success) return ((char)Int32.Parse(m.Groups[1].Value, NumberStyles.HexNumber, Inv)).ToString();
            switch (m.Value[1])
            {
                case '"': return "\"";
                case '\\': return "\\";
                case '/': return "/";
                case 'r': case 'n': case 't': case 'f': return " ";
                default: return "\uFFFD";
            }
        });
    }

    private static string KeyClass(string value)
    {
        switch (value.ToLowerInvariant())
        {
            case "{{ctrl}}{{windows}}{space}": return "flow-toggle";
            case "ctrl+win+space": return "flow-toggle";
            case "{{ctrl}}{{alt}}{{shift}}{f9}": return "mode-save";
            case "ctrl+alt+shift+f9": return "mode-save";
            case "{{ctrl}}{{alt}}{{shift}}{f10}": return "mode-restore";
            case "ctrl+alt+shift+f10": return "mode-restore";
            default: return "other";
        }
    }

    private static string FeedbackClass(string text)
    {
        if (text == "") return "empty";
        if (text == "Did not catch that! Here are some suggestions for you to try again.") return "flex-suggestions";
        if (Starts(text, "Did not catch that!") || Starts(text, "Couldn't quite catch that.")) return "catch-that";
        if (Starts(text, "Command not found") || Starts(text, "No matching command") || Starts(text, "No command found")) return "not-found";
        if (Starts(text, "Ignored the last utterance")) return "ignored";
        if (Starts(text, "Pressing")) return "pressing";
        if (Starts(text, "Pressed")) return "pressed";
        if (Starts(text, "Switched to command mode")) return "command-mode";
        if (Starts(text, "Switched to default mode")) return "default-mode";
        if (Starts(text, "Cannot open")) return "cannot-open";
        if (Starts(text, "Working on it")) return "working";
        if (Starts(text, "Listening")) return "listening";
        if (Starts(text, "Sleep mode")) return "sleep";
        if (Starts(text, "Microphone off")) return "mic-off";
        return "other";
    }

    private static string FailureSite(string site, string body)
    {
        if (!(Starts(body, "Failed ") || Starts(body, "Error ") || Starts(body, "Exception ")
            || Starts(body, "Unable to ") || Starts(body, "Executing FAILED "))
            || Starts(body, "Error in parsing arguments for flexible commanding.")) return null;
        switch (site)
        {
            case Asr: return "asr";
            case "SpeechRecognizer::OfflineIntentRecognition::GetProbableIntents": return "lookup";
            case "SpeechResponseParser::TryParse": return "parser";
            case Handler + "ExecuteOnRecognized": return "recognition";
            case Handler + "ExecuteCustomCommand": return "custom-command";
            case Handler + "ExecuteCommand": return "command";
            case "VoiceAccessController::Execute": return "controller";
            case "CommandExecutor::CommandExecutorManager::Execute": return "executor";
            case "CommandExecutor::KeyboardExecutor::ExecuteKeyboardCommand": return "keyboard";
            case Feedback: return "feedback";
            default: return null;
        }
    }

    internal void Observe(string message, long nowMs, Action<string> emit)
    {
        if (emit == null) return;
        if (active != 0 && (nowMs < opened || nowMs - opened > WindowMs)) Close("window-ended", emit);
        if (String.IsNullOrEmpty(message) || message.Length > 4092) return;
        int at = message.IndexOf("[VA][", StringComparison.Ordinal);
        if (at < 0 || at > 100) return;
        Match frame = Frame.Match(message);
        uint tid;
        if (!frame.Success || !UInt32.TryParse(frame.Groups[1].Value, NumberStyles.None, Inv, out tid) || tid == 0) return;
        string site = frame.Groups[2].Value;
        int start = frame.Index + frame.Length;
        int trailer = message.IndexOf("<\r", start, StringComparison.Ordinal);
        string body = message.Substring(start, (trailer < 0 ? message.Length : trailer) - start).TrimEnd();
        bool same = active != 0 && worker == tid;
        if (same)
        {
            string failureSite = FailureSite(site, body);
            if (failureSite != null) Detail("native-failure", tid, " site=" + failureSite
                + " line=" + N(Int32.Parse(frame.Groups[3].Value, Inv)) + ActionField, emit);
        }
        if (site == Asr)
        {
            if (body == Final || Starts(body, Final + ":") || Starts(body, Final + " :"))
            {
                Close("next-final", emit);
                ordinary = prediction = null;
                int colon = body.IndexOf(':', Final.Length);
                Phrase phrase = Classify(colon < 0 ? "" : body.Substring(colon + 1));
                if (phrase.Relevant) Open(tid, nowMs, phrase);
                emit(Line("asr-final", tid, active) + phrase.Fields());
            }
            else if (Starts(body, "NOMATCH:") || Starts(body, "CANCELED:") || body == "OfflineIRSpeechRecognition:: Intermediate Text received")
            {
                bool partial = Starts(body, "Offline");
                if (!partial || active != 0) emit(Line(partial ? "asr-partial" : Starts(body, "NOMATCH:") ? "asr-nomatch" : "asr-canceled", tid, 0));
                Close("asr-boundary", emit);
                ordinary = prediction = null;
            }
            return;
        }
        if (site == "SpeechRecognizer::OfflineIntentRecognition::GetProbableIntents" && Starts(body, Primary))
        { Route(true, body.Substring(Primary.Length), tid, nowMs, emit); return; }
        if (site == "SpeechResponseParser::TryParse" && Starts(body, Parsed))
        { Route(false, body.Substring(Parsed.Length), tid, nowMs, emit); return; }

        if (site == Handler + "ExecuteOnRecognized")
        {
            const string predicted = "Predicted intent : ";
            const string failure = "Error in parsing arguments for flexible commanding. Hence, showing suggestions related to ";
            if (Starts(body, predicted))
            {
                int comma = body.IndexOf(", Predicted entities :", predicted.Length, StringComparison.Ordinal);
                if (comma < 0) return;
                Match score = Score.Match(body);
                double number;
                prediction = " intent=" + IntentClass(body.Substring(predicted.Length, comma - predicted.Length))
                    + (score.Success && Double.TryParse(score.Groups[1].Value, NumberStyles.AllowDecimalPoint, Inv, out number)
                        ? " score_milli=" + N((long)Math.Round(1000 * number)) : "");
                predictionThread = tid;
                predictionTime = nowMs;
                if (same) Detail("flex-prediction", tid, prediction, emit);
            }
            else if (Starts(body, failure))
            {
                if (!same && prediction != null && predictionThread == tid && nowMs >= predictionTime && nowMs - predictionTime <= WindowMs)
                    emit(Line("flex-prediction", tid, 0) + prediction + " lag_ms=" + N(nowMs - predictionTime));
                emit(Line("flex-argument-failure", tid, same ? active : 0) + " suggestions=announced");
                prediction = null;
                suggestionThread = tid;
                suggestionTime = nowMs;
            }
            return;
        }
        if (site == Ui && Starts(body, Notification))
        {
            int id = body.LastIndexOf(" with activityId = ", StringComparison.Ordinal);
            if (id < Notification.Length) return;
            string kind = FeedbackClass(body.Substring(Notification.Length, id - Notification.Length));
            // The UI posts independently, often on a different thread. Temporal proximity
            // is observable; ownership by a particular utterance is not.
            if (active != 0 && entries < AttemptLimit) { ++entries; emit(Line("ui", tid, 0) + " nearby=" + N(active) + " class=" + kind); }
            else if (active == 0 && kind == "flex-suggestions") emit(Line("ui", tid, 0) + " class=flex-suggestions");
            return;
        }
        if (site == "VoiceAccessController::Execute")
        {
            // The entry message can be opaque. The later "Executing ..." frame
            // names the same dispatch and supplies its command identifier.
            const string executing = "Executing ";
            int mode = body.IndexOf(" in mode ", StringComparison.Ordinal);
            bool detail = Starts(body, executing) && mode > executing.Length;
            if (!detail && !Starts(body, Controller)) return;
            string intent = IntentClass(detail ? body.Substring(executing.Length, mode - executing.Length) : body.Substring(Controller.Length));
            if (same)
            {
                if (!detail || !awaitingControllerDetail) ++dispatches;
                awaitingControllerDetail = !detail;
                Detail(detail ? "controller-detail" : "controller", tid, ActionField + " intent=" + intent, emit);
            }
            else if (active == 0 && tid == suggestionThread && tid == ordinaryThread && ordinary == intent
                && (intent == "dictation-type" || intent == "capitalize" || intent == "hide-numbers")
                && nowMs >= ordinaryTime && nowMs - ordinaryTime <= WindowMs && nowMs >= suggestionTime && nowMs - suggestionTime <= 300000)
            {
                emit(Line("builtin-dispatch", tid, 0) + " intent=" + intent + " suggestion_reset=inferred");
                suggestionThread = 0;
            }
            return;
        }
        if (!same) return;
        if (site == Handler + "ExecuteCommand")
        {
            if (body == "Recognized") { awaitingControllerDetail = false; actionOpen = true; ++starts; Detail("action-start", tid, ActionField, emit); }
            else if (body == "End ExecuteOnRecognized") { Detail("action-end", tid, ActionField, emit); actionOpen = false; }
        }
        else if (site == "CommandExecutor::KeyboardExecutor::ExecuteKeyboardCommand")
        {
            const string sending = "Sending keystroke ";
            if (Starts(body, sending))
            {
                ++keys;
                Detail("keyboard-start", tid, ActionField + " key=" + KeyClass(body.Substring(sending.Length)), emit);
            }
            else if (body == "End ExecuteKeyboardCommand") Detail("keyboard-end", tid, ActionField, emit);
        }
        else if (site == Feedback)
        {
            if (Starts(body, "USER DISPLAY STRING:"))
                Detail("feedback", tid, ActionField + " class=" + FeedbackClass(body.Substring("USER DISPLAY STRING:".Length).TrimStart()), emit);
            else if (Starts(body, "ResultCode = "))
            {
                Match r = Result.Match(body);
                int code, category, command;
                if (!r.Success || !Int32.TryParse(r.Groups[1].Value, NumberStyles.AllowLeadingSign, Inv, out code)
                    || !Int32.TryParse(r.Groups[2].Value, NumberStyles.AllowLeadingSign, Inv, out category)
                    || !Int32.TryParse(r.Groups[3].Value, NumberStyles.AllowLeadingSign, Inv, out command)) return;
                ++results;
                Detail("result", tid, ActionField + " code=" + N(code) + " category=" + N(category) + " command=" + N(command), emit);
            }
        }
    }
}
