using System;

internal static class MatcherTests
{
    private const string Begin = "Task.Customcommand.BeginDictate";
    private const string End = "Task.Customcommand.EndDictate";
    private const string Ignored = "ResultCode = -1, ResultCategory = 6, CommandResultCode = 0";
    private const string Success = "ResultCode = 0, ResultCategory = 0, CommandResultCode = 0";
    private const string IgnoredText = "USER DISPLAY STRING: Ignored the last utterance. Try saying something else";
    private const string NotFound = "USER DISPLAY STRING: Command not found";
    private const string Final = "OfflineIRSpeechRecognition:: Recognized Text";
    private const string KeyPress = "No Listener registered for this Command: Task.CustomCommand.KeyPress";
    private const string Ready = "InitializeIntentRecognizerAsync: END";
    private const string LookupHeader = "OfflineIntentRecognition::GetProbableIntents - intentResponse:";
    private const string ParserHeader = "Intentrecognition:SpeechResponseParser::TryParse-response:";
    private static int checks;

    private static string Lookup(string phrase, string intent = "None", string header = LookupHeader)
    {
        return header + " {\"query\":\"" + phrase + "\",\"topScoringIntent\":{\"intent\":\""
            + intent + "\",\"score\":0.97},\"entities\":[]}";
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception(name);
        ++checks;
    }

    private static void Sequence(string name, string expected, params string[] messages)
    {
        var matcher = new RejectionMonitor();
        for (int i = 0; i < messages.Length; ++i)
        {
            string actual = matcher.Observe(messages[i], 10 * i);
            string want = i == messages.Length - 1 ? expected : null;
            Check(actual == want, name + " at message " + (i + 1));
        }
    }

    private static void Status(string message, string expected)
    {
        string result;
        new RejectionMonitor().Observe(message, 0, true, out result);
        Check(result == expected, "Status for " + message);
    }

    private static void TestRejections()
    {
        string begin = Lookup("begin dictation");
        string end = Lookup("end dictation");
        string routedBegin = Lookup("begin dictation", Begin);
        string routedEnd = Lookup("end dictation", End);
        string otherRoute = Lookup("begin dictation", "Task.Other");
        string failedDispatch = "ResultCode = -9, ResultCategory = 16, CommandResultCode = 0";
        Sequence("successful native shortcut", null, Final, routedBegin, Success, IgnoredText);
        Sequence("phrase inside text", null, Lookup("say begin dictation"), Ignored, IgnoredText);
        Sequence("escaped intent in speech", null, Lookup("other \\\"intent\\\":\\\"None\\\""), Ignored);
        Sequence("nonterminal feedback", null, begin, "USER DISPLAY STRING: Working on it");
        Sequence("new utterance disarms", null, begin, Final, Ignored);
        Sequence("successful route disarms generic result", null, begin, routedBegin, Ignored);
        Sequence("actual keypress disarms", null, end, KeyPress, Ignored);
        Sequence("text inserted natively", null, end, Success, IgnoredText);
        Sequence("sleep", null, begin, "USER DISPLAY STRING: Sleep mode", IgnoredText);
        Sequence("microphone off", null, end, "USER DISPLAY STRING: Microphone off", NotFound);
        Sequence("new partial", null, begin, "OfflineIRSpeechRecognition:: Intermediate Text received", Ignored);
        Sequence("other utterance disarms", null, end, Lookup("unrelated words"), Ignored);
        Sequence("unrelated error category", null, begin, failedDispatch, IgnoredText);
        Sequence("bare final has no phrase", null, Final, IgnoredText);
        Sequence("long final", null, Final + ": please begin dictation", IgnoredText);
        Sequence("other route with explicit terminal rejection", "begin", otherRoute, failedDispatch, NotFound);
        Sequence("secondary parser", "end", Lookup("end dictation", "None", ParserHeader), IgnoredText);
        Sequence("other route with generic ignore", null, otherRoute, Ignored, IgnoredText);
        Sequence("other route already acted", null, otherRoute, KeyPress, NotFound);
        Sequence("successful custom action", null, routedBegin, Success, NotFound);
        Sequence("mismatched custom intent", null, Lookup("begin dictation", End), IgnoredText);
        Sequence("predicted mode change", null, routedBegin, "Predicted intent : Task.Command.Mode, Predicted entities : []", IgnoredText);
        Sequence("native hotkey", null, routedBegin, "Controller Execute Intent: Task.CustomCommand.KeyPress", NotFound);
        Sequence("end file gate", null, routedEnd, "No Listener registered for this Command: Task.OpenFilePath",
            "ResultCode = -1, ResultCategory = 3, CommandResultCode = 0", NotFound);
        Sequence("do not match numeric prefixes", null, begin, Ignored + "1", IgnoredText);
        Sequence("native rejection after mode-independent stop-listening event", "begin", routedBegin,
            "StoppedListening", "Controller Execute Intent: " + Begin, "Predicted intent : " + Begin + ", Predicted entities : []",
            "No Listener registered for this Command: " + Begin, Ignored, "USER DISPLAY STRING: Did not catch that! Try again.");
        Sequence("category 8 and actual feedback", "end", end, "No Listener registered for this Command: None",
            "ResultCode = -1, ResultCategory = 8, CommandResultCode = 0", "USER DISPLAY STRING: Couldn't quite catch that. Please try again.");
        Sequence("normalized exact phrase", "begin", Lookup("Begin dictation."), "No Listener registered for this Command: None", Ignored);
        Sequence("literal final rejection", "end", Final + ": End dictation", NotFound);

        var matcher = new RejectionMonitor();
        matcher.Observe(begin, 10);
        Check(matcher.Observe(Ignored, 20) == "begin", "first terminal event");
        Check(matcher.Observe(IgnoredText, 21) == null, "only one callback per rejection");
        matcher.Observe(end, 350);
        Check(matcher.Observe(IgnoredText, 2351) == null, "expired correlation");
        matcher.Observe(begin, 2500);
        matcher.Reset();
        Check(matcher.Observe(IgnoredText, 2510) == null, "toolbar PID reset");
        string unused;
        matcher.Observe(routedEnd, 3000);
        matcher.Observe(Ready, 3001, true, out unused);
        Check(matcher.Observe(IgnoredText, 3002) == null, "reinitialized recognizer");
    }

    private static void TestStatus()
    {
        const string unavailable = "OfflineIntentRecognition::GetOfflineIRResponse: IntentRecognizer is not initialized";
        Status("[VA][100][OfflineIntentRecognition::GetOfflineIRResponse][332] " + unavailable, "intent-unavailable");
        Status("almost " + unavailable, null);
        Status(Ready, "intent-ready");
        Status("[VA][100][winrt::VoiceAccess::implementation::VoiceAccessHandler::InitializeIntentRecognizerAsync][410]" + Ready, "intent-ready");
        Status("[VA][100][VoiceAccessControllerClient::RestartSpeechRecognizer][461]Restart Listen execution result: 0 and errorReason:0", "restart-result:0:0");
        Status("<12-03-2026-16:00:00>[INFO][VA][100][VoiceAccessHandler::Function][20] " + Ready + "\r\n", "intent-ready");
        Status("USER DISPLAY STRING: " + Ready, null);
        Status(Ready + "ING", null);
        Status("Restart Listen execution result: -1 and errorReason:14", "restart-result:-1:14");
        Status("Restart Listen execution result: 00 and errorReason:0", "restart-result:0:0");
        Status("Restart Listen execution result: 0 and errorReason:9999999999", null);
        Status("Restart Listen execution result: 0 and errorReason:0 extra text", null);
        Status("Failed to InitializeIntentRecognizerAsync, reason = -2", "intent-failed");
        Status("Failed to initialize intent recognizer", "intent-failed");
        Status("InitializeIntentRecognizerAsync failed", "intent-failed");
        Status(Lookup("begin dictation", Begin), "routed-begin");
        Status(Lookup("End dictation.", End), "routed-end");
        Status(Lookup("end dictation", Begin), null);
        Status(Lookup("say end dictation", End), null);
        Status(Lookup("begin dictation"), null);
        string diagnostic;
        new RejectionMonitor().Observe(Lookup("begin dictation", Begin), 0, false, out diagnostic);
        Check(diagnostic == null, "diagnostics disabled");
    }

    private const string LookupSite = "SpeechRecognizer::OfflineIntentRecognition::GetProbableIntents";
    private const string ParserSite = "SpeechResponseParser::TryParse";
    private const string ExecuteSite = "winrt::VoiceAccess::implementation::VoiceAccessHandler::ExecuteCommand";
    private const string FeedbackSite = "winrt::CommandExecutor::implementation::CommandFeedbackManager::GetFeedbackText";
    private const string UiSite = "winrt::VoiceAccessUserInterface::implementation::VoiceAccessUserControl::RaiseUIANotificationEvent";
    private const string Suggestions = "Notification event raised with text = Did not catch that! "
        + "Here are some suggestions for you to try again. with activityId = Feedback";

    private static string Frame(string site, int line, string body, int thread = 1088)
    {
        return "[VA][" + thread + "][" + site + "][" + line + "]" + body + "<\r\n";
    }

    private static void Stall(string name, string expected, params string[] messages)
    {
        var matcher = new RejectionMonitor();
        string actual = "";
        long time = 0;
        foreach (string message in messages)
        {
            time += 10;
            if (message == "change PID") { matcher.Reset(); continue; }
            if (message == "expire") { time += 2001; continue; }
            string diagnostic;
            string rejection = matcher.Observe(message, time, true, out diagnostic);
            Check(rejection == null, name + " triggered unrelated recognizer recovery");
            if (diagnostic != null && diagnostic.StartsWith("stalled-")) actual += diagnostic + " ";
        }
        Check(actual.TrimEnd() == expected, name + ": " + actual);
    }

    private static void TestStalledActions()
    {
        string end = Frame(LookupSite, 125, Lookup("end dictation", End));
        string endParser = Frame(ParserSite, 42, Lookup("end dictation", End, ParserHeader));
        string begin = Frame(LookupSite, 125, Lookup("begin dictation", Begin));
        string pressing = Frame(FeedbackSite, 231, "USER DISPLAY STRING: Pressing");
        string start = Frame(ExecuteSite, 1124, "Recognized");
        string result = Frame(FeedbackSite, 246, Success);
        string endAction = Frame(ExecuteSite, 1274, "End ExecuteOnRecognized");
        string notice = Frame(UiSite, 3902, Suggestions, 9964);
        string dispatch = Frame("VoiceAccessController::Execute", 80, "Controller Execute Intent: Task.CustomCommand.KeyPress");
        string newFinal = Frame("SpeechRecognizer::OfflineIRSpeechRecognition::ParseRecognitionResponse", 2045, Final);
        string ordinary = Frame(LookupSite, 125, Lookup("other words", "Task.Dictation.Type"));

        Stall("incident sequence with asynchronous UI feedback", "stalled-end",
            end, endParser, Frame(UiSite, 3902, "Notification event raised with text = Listening with activityId = Mic", 9964),
            pressing, start, result, Frame(FeedbackSite, 334, "USER DISPLAY STRING: "),
            endAction, notice, notice);
        Stall("begin shortcut", "stalled-begin", "<12-03-2026-16:00:00>[INFO]" + begin,
            start, result, endAction, notice);
        Stall("parser without primary", "stalled-end", endParser, start, result, endAction, notice);
        Stall("success followed by stale unrelated UI", "", begin, pressing, start, dispatch, result, endAction, notice);
        Stall("actual child execution precedes late duplicate parser", "",
            end, start, dispatch, endParser, start, result, endAction, notice);
        Stall("true child execution even if controller event missing", "", end, pressing, start,
            Frame("CommandExecutor::KeyboardExecutor::ExecuteKeyboardCommand", 86, "End ExecuteKeyboardCommand"),
            result, endAction, notice);
        Stall("observed completed keypress", "", end, start, result,
            Frame(FeedbackSite, 334, "USER DISPLAY STRING: Pressed shortcut"), endAction, notice);
        Stall("microphone turned off", "", end, start, result, endAction,
            Frame(FeedbackSite, 334, "USER DISPLAY STRING: Microphone off"), notice);
        Stall("ordinary shortcut normalized result without stale suggestions", "", end, start, result, endAction);
        Stall("UI alone after route", "", end, notice);
        Stall("new ordinary utterance supersedes", "", end, start, result, endAction, ordinary, notice);
        Stall("new final supersedes", "", end, start, result, endAction, newFinal, notice);
        Stall("new partial supersedes", "", begin, start, result, endAction,
            "OfflineIRSpeechRecognition:: Intermediate Text received", notice);
        Stall("next target gets its own first action", "stalled-begin", end, start, result, endAction,
            newFinal, begin, notice, begin, start, result, endAction, notice);
        Stall("missing start", "", end, result, endAction, notice);
        Stall("missing default result", "", end, start, endAction, notice);
        Stall("missing end of action", "", end, start, result, notice);
        Stall("different failure result", "", end, start, Frame(FeedbackSite, 246, Ignored), endAction, notice);
        Stall("second action started", "", end, start, result, endAction, start, notice);
        Stall("competing execution thread", "", end, Frame(ExecuteSite, 1124, "Recognized", 1000),
            start, result, endAction, notice);
        Stall("competing parser thread", "", end, Frame(ParserSite, 42, Lookup("end dictation", End, ParserHeader), 1000),
            start, result, endAction, notice);
        Stall("result on a different recognition thread", "", end, start, Frame(FeedbackSite, 246, Success, 1000), endAction, notice);
        Stall("same words from different UI source", "", end, start, result, endAction, Frame(FeedbackSite, 334, Suggestions));
        Stall("different catch-that resource", "", end, start, result, endAction,
            Frame(UiSite, 3902, "Notification event raised with text = Did not catch that! Say \"what can I say\""
                + " or if dictating, ensure focus is on a text box. with activityId = Feedback", 9964));
        Stall("wrong top intent", "", Frame(LookupSite, 125, Lookup("begin dictation", End)), start, result, endAction, notice);
        Stall("nested words in unrelated report", "", Frame(UiSite, 3902, Lookup("begin dictation", Begin)),
            start, result, endAction, notice);
        Stall("unframed lookup for stall", "", Lookup("end dictation", End), start, result, endAction, notice);
        Stall("changed process", "", end, start, result, endAction, "change PID", notice);
        Stall("recognizer reinitialized", "", end, start, result, endAction, Ready, notice);
        Stall("late UI", "", end, start, result, endAction, "expire", notice);
        Stall("consecutive attempts", "stalled-end stalled-end", end, start, result, endAction, notice,
            newFinal, end, endParser, start, result, endAction, notice);
    }

    public static void Main()
    {
        TestRejections();
        TestStatus();
        TestStalledActions();
        Check(MicrophoneIdentity.TryCaseVariant(null) == null, "no selected ID");
        Check(!MicrophoneIdentity.SameActiveCapture("fiction", "different"), "different IDs are ineligible");
        Check(!MicrophoneIdentity.SameActiveCapture("fiction\0", "FICTION\0"), "NUL in both IDs");
        Check(MicrophoneIdentity.TryCaseVariant("NonexistentFixtureInterface") == null, "unregistered interface");
        Console.WriteLine("Passed {0} matcher and microphone identity checks.", checks);
    }
}
