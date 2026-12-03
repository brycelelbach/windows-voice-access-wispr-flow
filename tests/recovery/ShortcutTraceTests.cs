using System;
using System.Collections.Generic;
using System.Linq;

internal static class ShortcutTraceTests
{
    private const string Lookup = "SpeechRecognizer::OfflineIntentRecognition::GetProbableIntents";
    private const string Parser = "SpeechResponseParser::TryParse";
    private const string Asr = "SpeechRecognizer::OfflineIRSpeechRecognition::ParseRecognitionResponse";
    private const string Final = "OfflineIRSpeechRecognition:: Recognized Text";
    private const string Execute = "winrt::VoiceAccess::implementation::VoiceAccessHandler::ExecuteCommand";
    private const string Recognized = "winrt::VoiceAccess::implementation::VoiceAccessHandler::ExecuteOnRecognized";
    private const string Feedback = "winrt::CommandExecutor::implementation::CommandFeedbackManager::GetFeedbackText";
    private const string Keyboard = "CommandExecutor::KeyboardExecutor::ExecuteKeyboardCommand";
    private const string Ui = "winrt::VoiceAccessUserInterface::implementation::VoiceAccessUserControl::RaiseUIANotificationEvent";
    private const string Dispatch = "VoiceAccessController::Execute";
    private const string End = "Task.Customcommand.EndDictate";
    private const string Begin = "Task.Customcommand.BeginDictate";
    private static int checks;

    private sealed class Fixture
    {
        public readonly ShortcutTrace Trace = new ShortcutTrace();
        public readonly List<string> Lines = new List<string>();
        public long Time;
        public void Add(string site, string body, int tid = 1088)
        {
            Trace.Observe("[VA][" + tid + "][" + site + "][42]" + body + "<\r\n", ++Time, Lines.Add);
        }
        public void Route(string phrase, string intent, bool parser = false, int tid = 1088)
        {
            Add(parser ? Parser : Lookup, (parser ? "Intentrecognition:SpeechResponseParser::TryParse-response:"
                : "OfflineIntentRecognition::GetProbableIntents - intentResponse:") + " {\"query\":\""
                + phrase + "\",\"topScoringIntent\":{\"intent\":\"" + intent + "\",\"score\":1},"
                + "\"Corrections\":\"PRIVATE-CORRECTIONS\"}", tid);
        }
        public bool Has(string text) { return Lines.Any(s => s.Contains(text)); }
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception(name);
        ++checks;
    }

    private static void Incident()
    {
        var f = new Fixture();
        f.Add(Asr, Final);
        f.Route("PRIVATE-WORDS", "None");
        f.Add(Recognized, "Predicted intent : Task.Dictation.Capitalize, Predicted entities : PRIVATE-ENTITY, Confidence_score : 0.868696");
        f.Add(Recognized, "Error in parsing arguments for flexible commanding. Hence, showing suggestions related to PRIVATE-ENTITY");
        f.Add(Asr, Final);
        f.Route("end dictation", End);
        f.Route("end dictation", End, true);
        f.Add(Feedback, "USER DISPLAY STRING: Pressing PRIVATE-KEYS");
        f.Add(Execute, "Recognized");
        f.Add(Feedback, "ResultCode = 0, ResultCategory = 0, CommandResultCode = 0");
        f.Add(Feedback, "USER DISPLAY STRING: ");
        f.Add(Execute, "End ExecuteOnRecognized");
        f.Add(Ui, "Notification event raised with text = Did not catch that! Here are some suggestions for you to try again. with activityId = PRIVATE-ACTIVITY", 9964);
        f.Add(Asr, Final);
        f.Route("PRIVATE-SENTENCE", "Task.Dictation.Type");
        f.Add(Dispatch, "Controller Execute Intent: PRIVATE-OPAQUE");
        f.Add(Dispatch, "Executing Task.Dictation.Type in mode ...");
        Check(f.Has("event=asr-final tid=1088 attempt=0 phrase=unavailable"), "bare native final visible");
        Check(f.Has("event=lookup tid=1088 attempt=0 phrase=other top=none"), "unrelated ASR activity");
        Check(f.Has("event=flex-prediction tid=1088 attempt=0 intent=capitalize score_milli=869"), "earlier flexible prediction");
        Check(f.Has("event=flex-argument-failure tid=1088 attempt=0 suggestions=announced"), "causal trigger recorded independently");
        Check(f.Has("event=lookup tid=1088 attempt=1 phrase=exact-end begin=0 end=1 extra=0 intent=expected top=end"), "exact route");
        Check(f.Has("event=parser tid=1088 attempt=1 phrase=exact-end"), "separate parser frame");
        Check(f.Has("action=0 class=pressing"), "preliminary feedback precedes execution");
        Check(f.Has("event=action-start tid=1088 attempt=1 action=1"), "same-thread first action");
        Check(f.Has("event=result tid=1088 attempt=1 action=1 code=0 category=0 command=0"), "numeric default result");
        Check(f.Has("event=action-end tid=1088 attempt=1 action=1"), "action return");
        Check(f.Has("event=ui tid=9964 attempt=0 nearby=1 class=flex-suggestions"), "asynchronous UI association is temporal");
        Check(f.Has("reason=next-final starts_seen=1 dispatches_seen=0 key_starts_seen=0 results_seen=1"), "observed counts on completion");
        Check(f.Has("event=builtin-dispatch tid=1088 attempt=0 intent=dictation-type suggestion_reset=inferred"), "documented distinction between observed dispatch and inferred reset");
        Check(!f.Has("PRIVATE"), "incident privacy");
    }

    private static void RoutesAndPrivacy()
    {
        var f = new Fixture();
        f.Add(Asr, Final + ": Begin dictation.");
        f.Route("Begin dictation.", "None");
        f.Route("Begin dictation.", "Task.PRIVATE-INTENT", true);
        Check(f.Has("event=asr-final tid=1088 attempt=1 phrase=exact-begin"), "ASR final provided phrase");
        Check(f.Has("event=lookup tid=1088 attempt=1 phrase=exact-begin begin=1 end=0 extra=0 intent=none"), "same utterance ASR and lookup");
        Check(f.Has("event=parser tid=1088 attempt=1 phrase=exact-begin begin=1 end=0 extra=0 intent=other top=other-task"), "other top intent redacted");
        f.Route("end dictation PRIVATE end dictation", End);
        Check(f.Has("phrase=repeated-end begin=0 end=2 extra=1 intent=expected"), "joined multiple target counts");
        f.Route("end dictation PRIVATE \\\"quoted\\\" begin dictation", Begin);
        Check(f.Has("phrase=mixed begin=1 end=1 extra=2 intent=other top=begin"), "mixed target directions");
        f.Route("PRIVATE enddictation", "None");
        Check(f.Has("phrase=joined-end begin=0 end=1 extra=1"), "fused target words");
        f.Route("begin\\u0020dictation PRIVATE", End);
        Check(f.Has("phrase=joined-begin begin=1 end=0 extra=1 intent=other top=end"), "escaped JSON words and wrong target");
        f.Route("PRIVATE dictation", "None");
        Check(f.Has("phrase=mentions-dictation"), "mentions without attributing intended direction");
        f.Route("PRIVATE", Begin);
        Check(f.Has("phrase=other intent=other top=begin"), "unexpected target intent with other transcript");
        f.Route("begin dictation", Begin);
        f.Add(Parser, "Intentrecognition:SpeechResponseParser::TryParse-response: {\"query\":\"truncated");
        Check(f.Has("phrase=unavailable intent=unavailable"), "malformed parser retained as incomplete");
        f.Add(Feedback, "USER DISPLAY STRING: PRIVATE-PATH");
        f.Add(Feedback, "ResultCode = 0, ResultCategory = 0, CommandResultCode = 9 PRIVATE");
        f.Add(Ui, "Notification event raised with text = PRIVATE with activityId = PRIVATE", 9000);
        f.Add(Keyboard, "Sending keystroke PRIVATE-KEYS");
        f.Add(Dispatch, "Executing FAILED kFail ??? PRIVATE-DIAGNOSTIC");
        f.Add("PRIVATE-SITE", "Failed PRIVATE");
        Check(f.Lines.Count(s => s.Contains("event=native-failure")) == 1
            && f.Has("site=controller line=42 action=0"), "unclassified failure reported with static alias and validated source line");
        Check(f.Has("key=other") && f.Has("class=other") && !f.Has("command=9"), "unknown inputs and invalid numbers");
        Check(!f.Has("PRIVATE") && !f.Has("quoted") && !f.Has("Corrections") && !f.Has("begin dictation"), "no text leaks");
    }

    private static void Boundaries()
    {
        var f = new Fixture();
        f.Route("end dictation", End);
        f.Add(Dispatch, "Controller Execute Intent: Task.CustomCommand.KeyPress", 9000);
        f.Add(Keyboard, "Sending keystroke {{ctrl}}{{Windows}}{space}", 9000);
        Check(!f.Has("event=controller") && !f.Has("event=keyboard-start"), "no cross-thread execution attribution");
        f.Add(Execute, "Recognized");
        f.Add(Dispatch, "Controller Execute Intent: PRIVATE-OPAQUE");
        f.Add(Dispatch, "Executing Task.CustomCommand.KeyPress in mode ...");
        f.Add(Keyboard, "Sending keystroke {{ctrl}}{{Windows}}{space}");
        f.Add(Keyboard, "End ExecuteKeyboardCommand");
        f.Add(Execute, "End ExecuteOnRecognized");
        f.Add(Execute, "Recognized");
        f.Add(Dispatch, "Controller Execute Intent: Task.Command.Mode");
        f.Add(Dispatch, "Executing Task.Command.Mode in mode ...");
        f.Add(Execute, "End ExecuteOnRecognized");
        f.Add(Execute, "Recognized");
        f.Add(Keyboard, "Sending keystroke {{ctrl}}{{alt}}{{shift}}{f10}");
        Check(f.Has("action=1 key=flow-toggle") && f.Has("action=2 intent=command-mode") && f.Has("action=3 key=mode-restore"), "successive native actions");
        Check(f.Has("event=controller-detail tid=1088 attempt=1 action=1 intent=keypress"), "typed dispatch even if entry opaque");
        f.Add(Keyboard, "Sending keystroke {{ctrl}}{{alt}}{{shift}}{f9}");
        Check(f.Has("key=mode-save") && !f.Has("{{"), "fixed key classes only");
        f.Add(Asr, "NOMATCH: PRIVATE");
        int size = f.Lines.Count;
        f.Add(Keyboard, "Sending keystroke PRIVATE");
        Check(f.Lines.Count == size && f.Has("event=asr-nomatch tid=1088 attempt=0"), "no-match boundary disarms old attempt");
        Check(f.Has("starts_seen=3 dispatches_seen=2"), "entry and details counted once per dispatch");
        f.Add(Asr, "CANCELED: PRIVATE");
        Check(f.Has("event=asr-canceled"), "cancellation outside attempt still visible");
        f.Route("begin dictation", Begin);
        f.Time += 10001;
        f.Trace.Observe(null, f.Time, f.Lines.Add);
        Check(f.Has("attempt=2 reason=window-ended"), "silence closes bounded correlation window");
        f.Route("begin dictation", Begin, true, 9010);
        f.Trace.Reset();
        size = f.Lines.Count;
        f.Add(Execute, "Recognized", 9010);
        Check(f.Lines.Count == size, "PID reset");
        f.Trace.Observe("PRIVATE [VA][88][" + Asr + "][42]" + Final, ++f.Time, f.Lines.Add);
        f.Trace.Observe("[VA][9999999999][" + Asr + "][42]" + Final, ++f.Time, f.Lines.Add);
        Check(f.Lines.Count == size, "untrusted prefix and out-of-range thread are ignored");
        f.Trace.Observe("<12-03-2026-16:00:00>[INFO][VA][73][" + Asr + "][42]" + Final, ++f.Time, f.Lines.Add);
        Check(f.Has("event=asr-final tid=73"), "full native stamp");
        f.Route("end dictation", End);
        size = f.Lines.Count;
        for (int i = 0; i < 200; ++i) f.Add(Feedback, "USER DISPLAY STRING: PRIVATE");
        Check(f.Lines.Count - size <= 81 && f.Has("event=detail-limit"), "bounded per-attempt detail");
        f.Route("other words", "None", false, 9000);
        Check(f.Has("reason=next-route"), "competing utterance closes old context");
    }

    public static void Main()
    {
        Incident();
        RoutesAndPrivacy();
        Boundaries();
        Console.WriteLine("Passed {0} redacted shortcut trace checks.", checks);
    }
}
