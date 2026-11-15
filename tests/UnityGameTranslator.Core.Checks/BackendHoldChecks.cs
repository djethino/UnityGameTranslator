using System;
using System.Collections.Generic;
using System.Linq;
using UnityGameTranslator.Common;

namespace UnityGameTranslator.Core.Checks
{
    /// <summary>
    /// A server that says nothing in time: the queue is held, the line is kept, an EVENT lifts it, and the same line goes once. Replayed on the
    /// real worker, the real queue and the real hold — only the server and the clock of the game are the check's.
    /// </summary>
    internal static class BackendHoldChecks
    {
        public static void Run(Action<bool, string, string> check)
        {
            TwoFactsOneState(check);
            TheSequence(check);
            NoSecondCopy(check);
            TheWordsAreTheSocles(check);
        }

        private static void TheWordsAreTheSocles(Action<bool, string, string> check)
        {
            string path = FormatTwoIndexChecks.Find(System.IO.Path.Combine("common", "spec", "wording.json"));
            if (path == null)
            {
                check(true, "the socle's wording file is not beside this repository: the corner's two titles were not compared", "common/spec/wording.json");
                return;
            }
            var entries = (Newtonsoft.Json.Linq.JObject)Newtonsoft.Json.Linq.JObject.Parse(System.IO.File.ReadAllText(path))["entries"];
            check((string)entries["connection.unreachable_title"]["text"] == ConnectionWords.UnreachableTitle
                  && (string)entries["connection.silent_title"]["text"] == ConnectionWords.SilentTitle,
                "the corner says the two facts in the socle's words", "connection.unreachable_title / connection.silent_title");
            check(ConnectionWords.SilentNotice("5 min") == "No answer from the translation server after 5 min."
                  && ConnectionWords.SilentNotice("5 min").StartsWith(ConnectionWords.SilentTitle, StringComparison.Ordinal),
                "…and the notice is the same title with the wait", ConnectionWords.SilentNotice("5 min"));
        }

        /// <summary>The worker's loop as TranslatorCore runs it: nothing taken while the hold waits; one line taken and processed otherwise.</summary>
        private sealed class Loop : IWorkerHost
        {
            public readonly TranslationQueue Queue = new TranslationQueue();
            public readonly BackendHold Hold = new BackendHold();
            public readonly Dictionary<string, TranslationEntry> Cache = new Dictionary<string, TranslationEntry>();
            public readonly List<string> Asked = new List<string>();
            public readonly List<string> Stored = new List<string>();
            public bool ServerSilent = true, ServerUnreachable;
            public QueuedText LastTaken;
            private bool _silentThisTime;

            // IWorkerHost: what TranslatorCore.WorkerHost does on the real path
            public string Translate(string normalized, bool ownUi, out bool rateLimited)
            {
                rateLimited = false;
                _silentThisTime = false;
                Asked.Add(normalized);
                if (ServerUnreachable) { Hold.NoteUnreachable(ConnectionProblem.Refused); return null; }
                if (ServerSilent) { _silentThisTime = true; Hold.NoteSilent(); return null; }
                Hold.Answered();
                return "Jouer";
            }
            public bool Unreachable => Hold.Unreachable != ConnectionProblem.None;
            public bool Silent => _silentThisTime;
            public void Store(string key, string value, string tag) => Stored.Add(key + "=" + value);
            public void Notify(string original, string shown, List<object> targets) { }
            public void Refused(string normalized, List<object> targets) { }
            public void Backoff(float seconds) => throw new InvalidOperationException("a held queue never waits on a clock");
            public void Debug(string line) { }
            public void Info(string line) { }
            public void Warn(string line) { }

            public void Submit(string text, string component = "a component") => Queue.Submit(text, component, false, out _, out _);

            public WorkerContext Context() => new WorkerContext
            {
                Backend = "llm", RateLimitRetryDelay = 2.5f, NormalizeNumbers = true, Cache = Cache, Queue = Queue,
            };

            /// <summary>One turn of the worker's loop; null when it took nothing.</summary>
            public WorkerOutcome? Step()
            {
                if (Hold.Waits) return null;
                var item = Queue.Take();
                if (item == null) return null;
                Hold.LineTaken();
                LastTaken = item;
                return TranslationWorker.Process(item, Context(), this);
            }
        }

        private static void TwoFactsOneState(Action<bool, string, string> check)
        {
            var hold = new BackendHold();
            check(!hold.Holds && !hold.Waits, "nothing holds a fresh state", "it waits for nothing");
            hold.TryAgain();
            check(!hold.Holds && !hold.Waits, "an event asks for a try only when something holds", "a scene change on a healthy server does nothing here");

            check(hold.NoteSilent() && !hold.NoteSilent(), "a silence is news once, not at every line", "said once");
            check(hold.Silent && hold.Unreachable == ConnectionProblem.None && hold.Holds && hold.Waits,
                "a silent server is held, and it is NOT an unreachable one", "two facts: the corner words them differently");

            hold.NoteUnreachable(ConnectionProblem.Refused);
            check(hold.Silent && hold.Unreachable == ConnectionProblem.Refused, "…and the two can be told apart when both are known", "each keeps its own");

            check(hold.Answered() && !hold.Holds && !hold.Waits, "an answer ends both", "the queue resumes");
        }

        private static void TheSequence(Action<bool, string, string> check)
        {
            var w = new Loop();
            w.Submit("Play");

            var first = w.Step();
            var queued = w.Queue.Count;
            check(first == WorkerOutcome.Silent && queued == 1 && w.Hold.Silent && w.Stored.Count == 0 && w.Asked.Count == 1,
                "a silence puts the SAME line back and holds the queue", first + " / queue " + queued);
            var kept = w.LastTaken;

            int turns = 0;
            for (int i = 0; i < 5000; i++) if (w.Step() != null) turns++;
            check(turns == 0 && w.Asked.Count == 1 && w.Queue.Count == 1,
                "…and nothing is asked while nothing happens: no clock, no retry", turns + " line(s) taken in 5000 turns");

            w.Hold.TryAgain();
            var second = w.Step();
            check(second == WorkerOutcome.Silent && ReferenceEquals(w.LastTaken, kept) && w.Asked.Count == 2 && w.Queue.Count == 1,
                "an event lets ONE try through, with the same line, and a silence again holds the queue again", second + " / asked " + w.Asked.Count);
            turns = 0;
            for (int i = 0; i < 1000; i++) if (w.Step() != null) turns++;
            check(turns == 0, "…until the next event", "the try asked for was one");

            w.ServerSilent = false;
            w.Hold.TryAgain();
            var third = w.Step();
            check(third == WorkerOutcome.Translated && w.Stored.Count == 1 && w.Stored[0] == "Play=Jouer" && !w.Hold.Silent && w.Queue.Count == 0 && w.Asked.Count == 3,
                "when the server answers, the kept line is translated, once, and everything resumes", third + " / " + string.Join(",", w.Stored));
            check(w.Step() == null && w.Asked.Count == 3, "…and the line is not asked a fourth time", "nothing left");

            // the player's own test answered: the held queue resumes at once, without an event of the game
            var tested = new Loop();
            tested.Submit("Play");
            tested.Step();
            tested.ServerSilent = false;
            tested.Hold.Answered();
            check(tested.Step() == WorkerOutcome.Translated, "a connection test that worked lifts it too", "the player's own request answered");
        }

        private static void NoSecondCopy(Action<bool, string, string> check)
        {
            // the line in flight is asked for AGAIN by the screen while it waits (the scanner leaves its component unmarked): when the silence
            // puts the first one back, there must be one line in the queue, not two
            var w = new Loop();
            w.Submit("Play", "component one");
            var taken = w.Queue.Take();                   // in the worker's hand
            w.Submit("Play", "component two");            // the screen asks again
            var outcome = TranslationWorker.Process(taken, w.Context(), w);
            check(outcome == WorkerOutcome.Silent && w.Queue.Count == 1, "a line the screen asked for again meanwhile is not put back twice", "queue " + w.Queue.Count);

            w.ServerSilent = false;
            w.Hold.TryAgain();
            w.Step();
            check(w.Stored.Count == 1 && w.Queue.Count == 0 && w.Asked.Count == 2, "…and goes to the server once, for both components", "asked " + w.Asked.Count);

            // an unreachable server holds the same way and is NOT mistaken for a silence
            var cut = new Loop { ServerSilent = false, ServerUnreachable = true };
            cut.Submit("Play");
            var o = cut.Step();
            check(o == WorkerOutcome.Unreachable && !cut.Hold.Silent && cut.Hold.Unreachable == ConnectionProblem.Refused && cut.Hold.Waits && cut.Queue.Count == 1,
                "an unreachable server holds the queue too, as its own fact", o.ToString());
        }
    }
}
