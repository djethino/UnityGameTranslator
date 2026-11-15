using System;
using System.Collections.Generic;
using System.Linq;
using UnityGameTranslator.Common;

namespace UnityGameTranslator.Core.Checks
{
    /// <summary>
    /// The two ways a translation server fails to answer, and what each does to the queue — replayed on the real worker, the real queue and
    /// the real hold; only the server and the screen are the check's.
    ///
    ///  · unreachable HOLDS the queue until an event, and the line goes back whole;
    ///  · silent holds nothing: the line is asked again by itself, one request at a time, never in two copies, and the first answer ends it.
    /// </summary>
    internal static class BackendHoldChecks
    {
        public static void Run(Action<bool, string, string> check)
        {
            TwoFactsTwoBehaviours(check);
            ASilentServerIsAskedAgain(check);
            AnUnreachableServerHoldsTheQueue(check);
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

        /// <summary>The worker's loop as TranslatorCore runs it, and the screen that owes a text until it is answered.</summary>
        private sealed class Loop : IWorkerHost
        {
            public readonly TranslationQueue Queue = new TranslationQueue();
            public readonly BackendHold Hold = new BackendHold();
            public readonly Dictionary<string, TranslationEntry> Cache = new Dictionary<string, TranslationEntry>();
            public readonly List<string> Asked = new List<string>();
            public readonly List<string> Stored = new List<string>();
            public bool ServerSilent = true, ServerUnreachable;
            public QueuedText LastTaken;
            public int MostInTheQueue;

            // IWorkerHost: what TranslatorCore.WorkerHost does on the real path
            public string Translate(string normalized, bool ownUi, out bool rateLimited)
            {
                rateLimited = false;
                Asked.Add(normalized);
                if (ServerUnreachable) { Hold.NoteUnreachable(ConnectionProblem.Refused); return null; }
                if (ServerSilent) { Hold.NoteSilent(); return null; }
                Hold.Answered();
                return "Jouer";
            }
            public bool Unreachable => Hold.Unreachable != ConnectionProblem.None;
            public void Store(string key, string value, string tag) => Stored.Add(key + "=" + value);
            public void Notify(string original, string shown, List<object> targets) { }
            public void Refused(string normalized, List<object> targets) { }
            public void Backoff(float seconds) => throw new InvalidOperationException("a worker never waits on a clock of its own");
            public void Debug(string line) { }
            public void Info(string line) { }
            public void Warn(string line) { }

            /// <summary>What the door that queues a text does (TranslatorCore.QueueForTranslation, after its refusals): the queue's own rule.</summary>
            public bool Offer(string text, string component = "a component")
            {
                if (!Hold.Admits(Queue.Count, false)) return false;
                Queue.Submit(text, component, false, out _, out _);
                MostInTheQueue = Math.Max(MostInTheQueue, Queue.Count);
                return true;
            }

            /// <summary>The scanner's round: a component whose text is still owed offers it again (TranslatorCore.StillOwed keeps it unmarked).</summary>
            public void ScreenRound(string text, int components)
            {
                if (Cache.ContainsKey(text)) return;
                for (int i = 0; i < components; i++) Offer(text, "component " + i);
            }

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
                var outcome = TranslationWorker.Process(item, Context(), this);
                if (outcome == WorkerOutcome.Translated) Cache[item.Text] = new TranslationEntry { Value = "Jouer", Tag = "A" };
                return outcome;
            }
        }

        private static void TwoFactsTwoBehaviours(Action<bool, string, string> check)
        {
            var hold = new BackendHold();
            check(!hold.Holds && !hold.Waits && hold.Admits(5, true), "nothing holds a fresh state", "it waits for nothing and lets every text in");
            hold.TryAgain();
            check(!hold.Holds && !hold.Waits, "an event asks for a try only when something holds", "a scene change on a healthy server does nothing here");

            hold.NoteSilent();
            check(hold.Silent && hold.Unreachable == ConnectionProblem.None && hold.Holds && !hold.Waits,
                "a silent server is shown, and it is NOT an unreachable one, and the worker does not wait for it", "the request is the wait");
            check(hold.Admits(0, false) && !hold.Admits(1, false) && !hold.Admits(0, true),
                "…and while it is silent ONE text joins an empty queue, and none while a line is waiting or in flight", "refusing all would be a deadlock; letting all in, a queue of work nobody will get");
            check(hold.NoteSilent() == false, "a silence is news once, not at every line", "said once");

            hold.NoteUnreachable(ConnectionProblem.Refused);
            check(hold.Silent && hold.Unreachable == ConnectionProblem.Refused && hold.Waits, "…the two can be told apart, and an unreachable one makes the worker wait", "each keeps its own");
            hold.TryAgain();
            check(!hold.Waits, "…until an event asks for a try", "one line");
            check(hold.Answered() && !hold.Holds && !hold.Waits && hold.Admits(9, true), "an answer ends both", "the queue resumes, everything is let in");
        }

        private static void ASilentServerIsAskedAgain(Action<bool, string, string> check)
        {
            var w = new Loop();
            w.Offer("Play", "component one");

            var first = w.Step();
            check(first == WorkerOutcome.NoAnswer && w.Asked.Count == 1 && w.Hold.Silent && w.Queue.Count == 0 && w.Stored.Count == 0,
                "a silence ends the request: nothing stored, the line leaves the queue, the server is marked silent", first + " / asked " + w.Asked.Count);

            // the screen owes the text: two components show it, the scanner offers it at every round — one goes in, never two
            int rounds = 0, asked = w.Asked.Count;
            bool oneAtATime = true, everyTurnAsks = true, neverWaits = true;
            for (int i = 0; i < 40; i++)
            {
                w.ScreenRound("Play", 2);
                if (w.Queue.Count != 1) oneAtATime = false;
                if (w.Hold.Waits) neverWaits = false;
                var o = w.Step();
                if (o != WorkerOutcome.NoAnswer || w.Asked.Count != asked + 1) everyTurnAsks = false;
                asked = w.Asked.Count;
                rounds++;
            }
            check(oneAtATime && w.MostInTheQueue == 1, "the same line comes back as the next request, never in two copies", $"largest queue {w.MostInTheQueue}");
            check(everyTurnAsks && neverWaits && w.Asked.All(t => t == "Play"),
                "…one request per turn of the wait, nothing held, nothing needing an event", $"{rounds} requests, all for Play");

            w.ServerSilent = false;
            w.ScreenRound("Play", 2);
            var answered = w.Step();
            check(answered == WorkerOutcome.Translated && w.Stored.Count == 1 && w.Stored[0] == "Play=Jouer" && !w.Hold.Silent && !w.Hold.Holds && w.Queue.Count == 0,
                "when the server answers, the line is translated ONCE and the corner's notice goes", answered + " / " + string.Join(",", w.Stored));
            w.ScreenRound("Play", 2);
            check(w.Step() == null && w.Stored.Count == 1, "…and nothing is asked a time more", "the screen no longer owes it");
        }

        private static void AnUnreachableServerHoldsTheQueue(Action<bool, string, string> check)
        {
            var w = new Loop { ServerSilent = false, ServerUnreachable = true };
            w.Offer("Play");
            var first = w.Step();
            var kept = w.LastTaken;
            check(first == WorkerOutcome.Unreachable && !w.Hold.Silent && w.Hold.Unreachable == ConnectionProblem.Refused && w.Hold.Waits && w.Queue.Count == 1,
                "an unreachable server puts the SAME line back and holds the queue, as its own fact", first.ToString());

            int turns = 0;
            for (int i = 0; i < 5000; i++) if (w.Step() != null) turns++;
            check(turns == 0 && w.Asked.Count == 1, "…and nothing is asked while nothing happens: no clock, no retry", turns + " line(s) taken in 5000 turns");

            w.Hold.TryAgain();
            var second = w.Step();
            check(second == WorkerOutcome.Unreachable && ReferenceEquals(w.LastTaken, kept) && w.Asked.Count == 2 && w.Hold.Waits,
                "an event lets ONE try through, with the same line, and a failure holds the queue again", second + " / asked " + w.Asked.Count);

            w.ServerUnreachable = false;
            w.Hold.TryAgain();
            var third = w.Step();
            check(third == WorkerOutcome.Translated && w.Stored.Count == 1 && !w.Hold.Holds && w.Queue.Count == 0,
                "and when it answers, the kept line is translated once and everything resumes", third + " / " + string.Join(",", w.Stored));

            var tested = new Loop { ServerSilent = false, ServerUnreachable = true };
            tested.Offer("Play");
            tested.Step();
            tested.ServerUnreachable = false;
            tested.Hold.Answered();
            check(tested.Step() == WorkerOutcome.Translated, "a connection test that worked lifts it too", "the player's own request answered");
        }
    }
}
